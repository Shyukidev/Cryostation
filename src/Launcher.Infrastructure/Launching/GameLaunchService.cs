using System.Data.Common;
using Launcher.Core;
using Launcher.Core.Launching;
using Launcher.Infrastructure.GameLibrary;
using Launcher.Infrastructure.Logging;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Launching;

/// <summary>
/// Launches registered games directly and tracks the processes it started. One launch per game
/// runs at a time. Every launch re-reads the installation and profile, refuses to run elevated,
/// revalidates paths through open handles, and, unless the profile allows several instances,
/// refuses while an instance of the executable is already running. After the process is created
/// the launcher only observes it: cancellation no longer applies, and disposing the service stops
/// observation without affecting the game. Logs contain game IDs, error categories, and exit
/// codes only; never paths, arguments, or command lines.
/// <para>
/// A profile can ask for a launch through Steam (ADR 0012). Then the registered installation must
/// be the one Steam discovery found, the arguments must pass the Steam allow-list, the game's
/// executable is planned and checked for a running instance as usual, and the validated
/// <c>steam.exe</c> is started with <c>-applaunch</c> and the launcher's own app ID. Steam owns the
/// game's process: the launcher watches for it for a bounded time and then only observes it.
/// </para>
/// <para>
/// A PS2 game is started in PCSX2 (ADR 0014), the only method its <see cref="EmulatedGames"/> entry
/// allows. The registration's disc image and the profile's <c>pcsx2-qt.exe</c> are validated by
/// handle, the launcher-owned argument vector is built, and the start is refused while the chosen
/// PCSX2 program already runs, whatever game it runs and whoever started it. PCSX2 is then the
/// started process and is observed like a game. A session-wide lock makes plan, running check and
/// start one step across launcher instances, and the disc image stays held read-only after the start
/// until PCSX2 exits or <see cref="DiscImageHoldTime"/> passes. The PCSX2 path, the image path and
/// the arguments are never logged.
/// </para>
/// </summary>
public sealed class GameLaunchService : IGameLaunchService, IDisposable
{
    private readonly IGameInstallationService _installations;
    private readonly ILaunchProfileRepository _profiles;
    private readonly IGameLaunchPlanner _planner;
    private readonly IGameProcessLauncher _processLauncher;
    private readonly IRunningProcessProbe _runningProcessProbe;
    private readonly IProcessElevation _elevation;
    private readonly ISteamClientPlanner _steamPlanner;
    private readonly IGameProcessWatcher _processWatcher;
    private readonly IPcsx2LaunchPlanner _pcsx2Planner;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<GameLaunchService> _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, GameEntry> _games = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _disposal = new();
    private bool _disposed;

    public GameLaunchService(
        IGameInstallationService installations,
        ILaunchProfileRepository profiles,
        ILogger<GameLaunchService> logger)
        : this(
            installations,
            profiles,
            new WindowsGameLaunchPlanner(),
            new WindowsGameProcessLauncher(),
            new WindowsRunningProcessProbe(),
            new WindowsProcessElevation(),
            TimeProvider.System,
            logger,
            new WindowsSteamClientPlanner(new WindowsSteamRootLocator(), new WindowsSteamClientPublisherVerifier()),
            new WindowsGameProcessWatcher(),
            new WindowsPcsx2LaunchPlanner())
    {
    }

    internal GameLaunchService(
        IGameInstallationService installations,
        ILaunchProfileRepository profiles,
        IGameLaunchPlanner planner,
        IGameProcessLauncher processLauncher,
        IRunningProcessProbe runningProcessProbe,
        IProcessElevation elevation,
        TimeProvider timeProvider,
        ILogger<GameLaunchService> logger,
        ISteamClientPlanner steamPlanner,
        IGameProcessWatcher processWatcher,
        IPcsx2LaunchPlanner? pcsx2Planner = null)
    {
        ArgumentNullException.ThrowIfNull(installations);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(planner);
        ArgumentNullException.ThrowIfNull(processLauncher);
        ArgumentNullException.ThrowIfNull(runningProcessProbe);
        ArgumentNullException.ThrowIfNull(elevation);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(steamPlanner);
        ArgumentNullException.ThrowIfNull(processWatcher);
        _steamPlanner = steamPlanner;
        _processWatcher = processWatcher;
        _pcsx2Planner = pcsx2Planner ?? new WindowsPcsx2LaunchPlanner();
        _installations = installations;
        _profiles = profiles;
        _planner = planner;
        _processLauncher = processLauncher;
        _runningProcessProbe = runningProcessProbe;
        _elevation = elevation;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public event EventHandler<GameRunStatusChangedEventArgs>? StatusChanged;

    /// <summary>How often the game's process is looked for after a launch through Steam.</summary>
    internal TimeSpan SteamWatchInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>How many times it is looked for before the launch counts as handed off (120 s by default).</summary>
    internal int SteamWatchAttempts { get; init; } = 240;

    /// <summary>
    /// The name of the lock every launcher instance in this Windows session takes from before the
    /// PCSX2 plan until the process has started, so the "one PCSX2 at a time" check and the start are
    /// one step across launcher windows and processes (q58 L2).
    /// </summary>
    internal const string Pcsx2LaunchLockName = @"Local\Cryostation.Pcsx2Launch";

    /// <summary>The lock's name; tests use their own so parallel tests do not wait for each other.</summary>
    internal string Pcsx2LaunchLock { get; init; } = Pcsx2LaunchLockName;

    /// <summary>How long a PCSX2 launch waits for another instance's start before it gives up.</summary>
    internal TimeSpan Pcsx2LaunchLockTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long the disc image stays held (read access, read sharing) after PCSX2 has started, unless
    /// PCSX2 exits first (q58 L1). PCSX2 opens the image itself during its start; while held, nobody
    /// can replace, rename or delete it.
    /// </summary>
    internal TimeSpan DiscImageHoldTime { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Takes the plan's retained hold right after PCSX2 has started. Always
    /// <see cref="GameLaunchPlan.TakeRetainedHold"/>; tests replace it with a step that throws to show
    /// that a failure there still releases the hold and the process handle (q69 L-B).
    /// </summary>
    internal Func<GameLaunchPlan, IDisposable?> TakeRetainedHold { get; init; } = static plan => plan.TakeRetainedHold();

    public bool IsLaunchSupported(string gameId) => GameLaunchPolicy.IsLaunchSupported(gameId);

    public GameRunStatus GetStatus(string gameId)
    {
        ArgumentNullException.ThrowIfNull(gameId);
        lock (_gate)
        {
            return _games.TryGetValue(gameId, out var entry) ? entry.Status : GameRunStatus.Stopped;
        }
    }

    public Task<GameLaunchResult> LaunchAsync(string gameId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(gameId);
        if (!IsLaunchSupported(gameId))
        {
            return Task.FromResult(new GameLaunchResult(GameLaunchError.LaunchNotSupported));
        }

        GameRunStatus statusBeforeLaunch;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var entry = GetEntry(gameId);
            if (entry.Launching)
            {
                return Task.FromResult(new GameLaunchResult(GameLaunchError.LaunchInProgress));
            }

            entry.Launching = true;
            statusBeforeLaunch = entry.Status;
            Publish(gameId, entry, statusBeforeLaunch.BeginLaunch());
        }

        _logger.LogInformation("Launching {GameId}", gameId);
        return Task.Run(() => LaunchCore(gameId, statusBeforeLaunch, cancellationToken), CancellationToken.None);
    }

    public LaunchProfileLookup GetProfile(string gameId)
    {
        ArgumentNullException.ThrowIfNull(gameId);
        var fallback = GameLaunchProfile.CreateDefault(gameId);
        if (!GameLaunchProfileRules.IsValidGameId(gameId))
        {
            return new LaunchProfileLookup(fallback, GameLaunchError.UnknownGame, IsStored: false);
        }

        if (!IsLaunchSupported(gameId))
        {
            return new LaunchProfileLookup(fallback, GameLaunchError.LaunchNotSupported, IsStored: false);
        }

        try
        {
            var stored = _profiles.Get(gameId);
            if (stored is null)
            {
                return new LaunchProfileLookup(fallback, GameLaunchError.None, IsStored: false);
            }

            if (IsUsableProfile(stored, gameId))
            {
                return new LaunchProfileLookup(stored, GameLaunchError.None, IsStored: true);
            }
        }
        catch (InvalidDataException)
        {
        }
        catch (Exception exception) when (IsPersistenceFailure(exception))
        {
            _logger.LogError("Could not read the launch options for {GameId}: {Exception}", gameId, ExceptionSummary.Describe(exception));
            return new LaunchProfileLookup(fallback, GameLaunchError.ProfileUnavailable, IsStored: false);
        }

        _logger.LogWarning("The stored launch options for {GameId} are invalid", gameId);
        return new LaunchProfileLookup(fallback, GameLaunchError.InvalidProfile, IsStored: true);
    }

    public GameLaunchError SaveProfile(GameLaunchProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var error = GameLaunchProfileRules.Validate(profile);
        if (error != GameLaunchError.None)
        {
            return error;
        }

        if (!IsLaunchSupported(profile.GameId))
        {
            return GameLaunchError.LaunchNotSupported;
        }

        try
        {
            if (profile.WorkingDirectory is not null &&
                FindInstallation(profile.GameId) is { } installation &&
                !LaunchPathRules.IsSameOrWithin(installation.RootPath, profile.WorkingDirectory))
            {
                return GameLaunchError.WorkingDirectoryOutsideGameRoot;
            }

            _profiles.Save(profile);
            _logger.LogInformation("Saved the launch options for {GameId}", profile.GameId);
            return GameLaunchError.None;
        }
        catch (Exception exception) when (exception is InvalidDataException || IsPersistenceFailure(exception))
        {
            _logger.LogError("Could not save the launch options for {GameId}: {Exception}", profile.GameId, ExceptionSummary.Describe(exception));
            return GameLaunchError.ProfileUnavailable;
        }
    }

    public GameLaunchError ResetProfile(string gameId)
    {
        ArgumentNullException.ThrowIfNull(gameId);
        if (!GameLaunchProfileRules.IsValidGameId(gameId))
        {
            return GameLaunchError.UnknownGame;
        }

        try
        {
            _profiles.Remove(gameId);
            _logger.LogInformation("Reset the launch options for {GameId}", gameId);
            return GameLaunchError.None;
        }
        catch (Exception exception) when (IsPersistenceFailure(exception))
        {
            _logger.LogError("Could not reset the launch options for {GameId}: {Exception}", gameId, ExceptionSummary.Describe(exception));
            return GameLaunchError.ProfileUnavailable;
        }
    }

    /// <summary>Stops observing started games. It never terminates them.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        // Monitors may still be registering with this token, so it is cancelled but not disposed.
        _disposal.Cancel();
    }

    private GameLaunchResult LaunchCore(string gameId, GameRunStatus statusBeforeLaunch, CancellationToken cancellationToken)
    {
        IGameProcess process;
        long startedAt;
        SteamWatch? steamWatch;
        IDisposable? retainedHold;
        try
        {
            process = StartProcess(gameId, cancellationToken, out startedAt, out steamWatch, out retainedHold);
        }
        catch (GameLaunchException exception)
        {
            return EndUnstartedLaunch(gameId, statusBeforeLaunch, exception.Error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return EndUnstartedLaunch(gameId, statusBeforeLaunch, GameLaunchError.Cancelled);
        }
        catch (Exception exception)
        {
            _logger.LogError("Launching {GameId} failed unexpectedly: {Exception}", gameId, ExceptionSummary.Describe(exception));
            return EndUnstartedLaunch(gameId, statusBeforeLaunch, GameLaunchError.StartFailed);
        }

        if (steamWatch is not null)
        {
            // Steam's client hands the request on and exits; it is neither waited for nor controlled.
            process.Dispose();
            _logger.LogInformation("Handed {GameId} to Steam", gameId);
            _ = WatchSteamLaunchAsync(gameId, steamWatch);
            return GameLaunchResult.Success;
        }

        // From here on the game is running independently; nothing below may cancel or stop it.
        lock (_gate)
        {
            var entry = GetEntry(gameId);
            entry.Launching = false;
            if (_disposed)
            {
                process.Dispose();
                retainedHold?.Dispose();
                return GameLaunchResult.Success;
            }

            var running = entry.Status.ProcessStarted();
            if (HasExited(process))
            {
                // The monitor reports the exit at once; do not announce a process that is already gone.
                entry.Status = running;
            }
            else
            {
                Publish(gameId, entry, running);
            }
        }

        _logger.LogInformation("Started {GameId}", gameId);
        _ = MonitorAsync(gameId, process, startedAt, retainedHold);
        return GameLaunchResult.Success;
    }

    private IGameProcess StartProcess(
        string gameId,
        CancellationToken cancellationToken,
        out long startedAt,
        out SteamWatch? steamWatch,
        out IDisposable? retainedHold)
    {
        steamWatch = null;
        retainedHold = null;
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNotElevated();
        var installation = FindInstallation(gameId);
        if (installation is null || !installation.IsAvailable)
        {
            throw new GameLaunchException(GameLaunchError.GameNotAvailable);
        }

        if (EmulatedGames.UsesDiscImage(gameId))
        {
            return StartInPcsx2(installation, cancellationToken, out startedAt, out retainedHold);
        }

        if (installation.ExecutablePath is null)
        {
            throw new GameLaunchException(GameLaunchError.ExecutableNotConfigured);
        }

        var profile = LoadLaunchProfile(gameId);
        if (!EmulatedGames.IsMethodAllowed(gameId, profile.Method))
        {
            throw new GameLaunchException(GameLaunchError.LaunchMethodNotSupported);
        }

        lock (_gate)
        {
            if (!profile.AllowMultipleInstances && GetEntry(gameId).Status.RunningInstances > 0)
            {
                throw new GameLaunchException(GameLaunchError.AlreadyRunning);
            }
        }

        if (profile.Method == LaunchMethod.Steam)
        {
            return StartThroughSteam(installation, profile, cancellationToken, out startedAt, out steamWatch);
        }

        // q69: as for PCSX2 (q64 L-B), a failure after the start (releasing the plan's handles) must
        // not leak the process handle. The game is not stopped; the launch reports a failed start.
        IGameProcess? process = null;
        try
        {
            using var plan = _planner.Plan(installation, profile);
            if (!profile.AllowMultipleInstances && _runningProcessProbe.IsRunning(plan))
            {
                throw new GameLaunchException(GameLaunchError.AlreadyRunning);
            }

            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            startedAt = _timeProvider.GetTimestamp();
            process = _processLauncher.Start(plan);
        }
        catch (Exception exception) when (process is not null)
        {
            process.Dispose();
            _logger.LogError(
                "{GameId} started, but the launch could not be completed and the game is not observed: {Exception}",
                installation.GameId,
                ExceptionSummary.Describe(exception));
            throw new GameLaunchException(GameLaunchError.StartFailed);
        }

        return process;
    }

    /// <summary>
    /// ADR 0012: only for the installation Steam manages, only with the launcher's own app ID and
    /// arguments from the allow-list. The game's executable is planned (validated) and checked for a
    /// running instance exactly as for a direct launch; then <c>steam.exe</c> is started, never a URL
    /// or a shell. The working directory setting does not apply. Returns the started Steam client
    /// and, in <paramref name="steamWatch"/>, what to look for: the game's validated executable.
    /// </summary>
    private IGameProcess StartThroughSteam(
        GameInstallation installation,
        GameLaunchProfile profile,
        CancellationToken cancellationToken,
        out long startedAt,
        out SteamWatch? steamWatch)
    {
        if (installation.Origin != GameInstallationOrigin.Steam)
        {
            throw new GameLaunchException(GameLaunchError.SteamLaunchNeedsSteamInstallation);
        }

        var appId = SteamApps.GetAppId(installation.GameId);
        if (appId is null || !SteamApps.IsValidAppId(appId))
        {
            throw new GameLaunchException(GameLaunchError.SteamLaunchNotSupported);
        }

        if (!SteamLaunchArgumentRules.AreValid(profile.Arguments))
        {
            throw new GameLaunchException(GameLaunchError.InvalidSteamArguments);
        }

        var gameProfile = new GameLaunchProfile(profile.GameId, profile.Arguments, null, profile.AllowMultipleInstances, LaunchMethod.Steam);
        string executablePath;
        string resolvedExecutablePath;
        using (var gamePlan = _planner.Plan(installation, gameProfile))
        {
            if (!profile.AllowMultipleInstances && _runningProcessProbe.IsRunning(gamePlan))
            {
                throw new GameLaunchException(GameLaunchError.AlreadyRunning);
            }

            executablePath = gamePlan.ExecutablePath;
            resolvedExecutablePath = gamePlan.ResolvedExecutablePath;
        }

        var watchPlan = new GameLaunchPlan(
            executablePath,
            resolvedExecutablePath,
            [],
            Path.GetDirectoryName(resolvedExecutablePath) ?? resolvedExecutablePath);

        // q69: a failure before the start releases the snapshot; a failure after it (releasing the
        // Steam client plan's handles) also releases the started client's handle, and the launch
        // reports a failed start. Steam itself is not stopped.
        IDisposable? before = null;
        IGameProcess? client = null;
        try
        {
            using var steamPlan = _steamPlanner.Plan(appId, profile.Arguments);
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();

            // Instances that run already (when several are allowed) are noted, with their handles
            // kept, before Steam is asked: the watch must not take one of them for the new game.
            before = _processWatcher.SnapshotRunning(watchPlan);
            startedAt = _timeProvider.GetTimestamp();
            client = _processLauncher.Start(steamPlan);
        }
        catch (Exception exception)
        {
            if (client is null)
            {
                before?.Dispose();
                throw;
            }

            // The client's handle first, so a failing snapshot release cannot keep it.
            client.Dispose();
            before?.Dispose();
            _logger.LogError(
                "Steam was asked to start {GameId}, but the launch could not be completed and the game is not watched: {Exception}",
                installation.GameId,
                ExceptionSummary.Describe(exception));
            throw new GameLaunchException(GameLaunchError.StartFailed);
        }

        steamWatch = new SteamWatch(watchPlan, before);
        return client;
    }

    /// <summary>
    /// ADR 0014: a PS2 game starts only in PCSX2. The profile must be a PCSX2 profile (the rules allow
    /// nothing else for the game), the image must be registered and PCSX2 chosen; the planner then
    /// validates both by handle and builds the arguments. One PCSX2 at a time: the game must not be
    /// running from this launcher, and the chosen PCSX2 program must not be running at all, since
    /// every PS2 game shares the owner's PCSX2 profile. ADR 0007's start rules apply unchanged.
    /// <para>
    /// The plan, the running check and the start happen under a session-wide lock, so two launcher
    /// windows or processes cannot both find no PCSX2 and both start one (q58 L2). The disc image's
    /// hold is handed out in <paramref name="retainedHold"/> once PCSX2 has started (q58 L1).
    /// </para>
    /// </summary>
    private IGameProcess StartInPcsx2(
        GameInstallation installation,
        CancellationToken cancellationToken,
        out long startedAt,
        out IDisposable? retainedHold)
    {
        var gameId = installation.GameId;
        var profile = LoadLaunchProfile(gameId);
        if (profile.Method != LaunchMethod.Pcsx2 || !EmulatedGames.IsMethodAllowed(gameId, LaunchMethod.Pcsx2))
        {
            throw new GameLaunchException(GameLaunchError.LaunchMethodNotSupported);
        }

        if (installation.DiscImagePath is null)
        {
            throw new GameLaunchException(GameLaunchError.DiscImageNotConfigured);
        }

        if (profile.EmulatorExecutablePath is null)
        {
            throw new GameLaunchException(GameLaunchError.EmulatorNotConfigured);
        }

        lock (_gate)
        {
            if (GetEntry(gameId).Status.RunningInstances > 0)
            {
                throw new GameLaunchException(GameLaunchError.AlreadyRunning);
            }
        }

        _logger.LogInformation("Starting {GameId} through {LaunchMethod}", gameId, LaunchMethod.Pcsx2);

        // q64 L-B: once PCSX2 has started, a failure in the remaining steps (taking the image hold,
        // releasing the start-time handles or the lock) must not leak the image hold or the process
        // handle. Both are released at once and the launch reports a failed start; PCSX2 itself is
        // left running (the launcher never stops a started program) and the running check refuses
        // a second one.
        IGameProcess? process = null;
        IDisposable? hold = null;
        try
        {
            // Disposed in reverse order: the plan's start-time handles first, then the lock.
            using var launchLock = AcquirePcsx2LaunchLock(gameId, cancellationToken);
            using var plan = _pcsx2Planner.Plan(installation, profile);
            if (_runningProcessProbe.IsRunning(plan))
            {
                throw new GameLaunchException(GameLaunchError.EmulatorAlreadyRunning);
            }

            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            startedAt = _timeProvider.GetTimestamp();
            process = _processLauncher.Start(plan);
            hold = TakeRetainedHold(plan);
        }
        catch (Exception exception) when (process is not null)
        {
            hold?.Dispose();
            process.Dispose();
            _logger.LogError(
                "PCSX2 started for {GameId}, but the launch could not be completed and PCSX2 is not observed: {Exception}",
                gameId,
                ExceptionSummary.Describe(exception));
            throw new GameLaunchException(GameLaunchError.StartFailed);
        }

        retainedHold = hold;
        return process;
    }

    /// <summary>
    /// Takes the session-wide PCSX2 launch lock. A lock whose holder ended without releasing it
    /// (abandoned) is taken over: it guards only the short plan-check-start step, and the running
    /// check that follows still sees a PCSX2 that holder may have started. Waiting ends with
    /// <see cref="GameLaunchError.EmulatorLaunchInProgress"/> after <see cref="Pcsx2LaunchLockTimeout"/>,
    /// or on cancellation or disposal; it never hangs.
    /// </summary>
    private LaunchLock AcquirePcsx2LaunchLock(string gameId, CancellationToken cancellationToken)
    {
        Mutex mutex;
        try
        {
            mutex = new Mutex(initiallyOwned: false, Pcsx2LaunchLock);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            _logger.LogError("Could not open the PCSX2 launch lock for {GameId}: {Exception}", gameId, ExceptionSummary.Describe(exception));
            throw new GameLaunchException(GameLaunchError.StartFailed);
        }

        try
        {
            int signalled;
            try
            {
                signalled = WaitHandle.WaitAny(
                    [mutex, cancellationToken.WaitHandle, _disposal.Token.WaitHandle],
                    Pcsx2LaunchLockTimeout);
            }
            catch (AbandonedMutexException exception) when (exception.MutexIndex == 0)
            {
                _logger.LogWarning("The PCSX2 launch lock was abandoned by another launcher instance and is taken over for {GameId}", gameId);
                signalled = 0;
            }

            switch (signalled)
            {
                case 0:
                    return new LaunchLock(mutex);
                case 1:
                    throw new OperationCanceledException(cancellationToken);
                case 2:
                    throw new GameLaunchException(GameLaunchError.Cancelled);
                default:
                    _logger.LogWarning("Another launcher instance is still starting PCSX2; the launch of {GameId} was not started", gameId);
                    throw new GameLaunchException(GameLaunchError.EmulatorLaunchInProgress);
            }
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    /// <summary>The taken PCSX2 launch lock; released on the thread that took it.</summary>
    private sealed class LaunchLock(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                mutex.ReleaseMutex();
            }
            finally
            {
                mutex.Dispose();
            }
        }
    }

    /// <summary>
    /// A hold that is released after <paramref name="duration"/> or when disposed, whichever comes
    /// first (q58 L1: the disc image after the start of PCSX2).
    /// </summary>
    private sealed class TimedRelease : IDisposable
    {
        private readonly ITimer _timer;
        private IDisposable? _hold;

        public TimedRelease(IDisposable hold, TimeSpan duration, TimeProvider timeProvider)
        {
            _hold = hold;
            _timer = timeProvider.CreateTimer(_ => Release(), null, duration, Timeout.InfiniteTimeSpan);
        }

        public void Dispose()
        {
            _timer.Dispose();
            Release();
        }

        private void Release() => Interlocked.Exchange(ref _hold, null)?.Dispose();
    }

    /// <summary>What a launch through Steam watches for, and what ran before it.</summary>
    private sealed record SteamWatch(GameLaunchPlan Plan, IDisposable Before);

    private void ThrowIfDisposed()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                throw new GameLaunchException(GameLaunchError.Cancelled);
            }
        }
    }

    /// <summary>
    /// Looks for the game's process after Steam was asked to start it. Found: it is observed like a
    /// started game, without the quick-exit hint. Not found in time: the launch is handed off, and
    /// nothing is tracked. The launch stays "in progress" until then, so a second launch is refused.
    /// </summary>
    private async Task WatchSteamLaunchAsync(string gameId, SteamWatch watch)
    {
        using var before = watch.Before;
        for (var attempt = 1; ; attempt++)
        {
            IGameProcess? attached = null;
            try
            {
                attached = _processWatcher.TryAttach(watch.Plan, before);
            }
            catch (Exception exception)
            {
                _logger.LogWarning("Looking for {GameId} after the Steam launch failed: {Exception}", gameId, ExceptionSummary.Describe(exception));
            }

            if (attached is not null)
            {
                lock (_gate)
                {
                    var entry = GetEntry(gameId);
                    entry.Launching = false;
                    if (_disposed)
                    {
                        attached.Dispose();
                        return;
                    }

                    var running = entry.Status.ProcessStarted();
                    if (HasExited(attached))
                    {
                        entry.Status = running;
                    }
                    else
                    {
                        Publish(gameId, entry, running);
                    }
                }

                _logger.LogInformation("Steam started {GameId}", gameId);
                _ = MonitorAsync(gameId, attached, startedAt: null);
                return;
            }

            if (attempt >= SteamWatchAttempts)
            {
                break;
            }

            try
            {
                await Task.Delay(SteamWatchInterval, _disposal.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_disposal.IsCancellationRequested)
            {
                return;
            }
        }

        lock (_gate)
        {
            var entry = GetEntry(gameId);
            entry.Launching = false;
            if (_disposed)
            {
                return;
            }

            Publish(gameId, entry, entry.Status.LaunchHandedOff());
        }

        _logger.LogInformation("{GameId} was handed to Steam and was not seen starting", gameId);
    }

    private void EnsureNotElevated()
    {
        bool elevated;
        try
        {
            elevated = _elevation.IsElevated();
        }
        catch (Exception exception)
        {
            _logger.LogError("Could not determine whether the launcher is elevated: {Exception}", ExceptionSummary.Describe(exception));
            throw new GameLaunchException(GameLaunchError.PrivilegeCheckFailed);
        }

        if (elevated)
        {
            throw new GameLaunchException(GameLaunchError.LauncherElevated);
        }
    }

    private GameInstallation? FindInstallation(string gameId) =>
        _installations.GetSnapshot().Installations.FirstOrDefault(
            installation => string.Equals(installation.GameId, gameId, StringComparison.Ordinal));

    private GameLaunchProfile LoadLaunchProfile(string gameId)
    {
        GameLaunchProfile? stored;
        try
        {
            stored = _profiles.Get(gameId);
        }
        catch (InvalidDataException)
        {
            throw new GameLaunchException(GameLaunchError.InvalidProfile);
        }
        catch (Exception exception) when (IsPersistenceFailure(exception))
        {
            _logger.LogError("Could not read the launch options for {GameId}: {Exception}", gameId, ExceptionSummary.Describe(exception));
            throw new GameLaunchException(GameLaunchError.ProfileUnavailable);
        }

        if (stored is null)
        {
            return GameLaunchProfile.CreateDefault(gameId);
        }

        return IsUsableProfile(stored, gameId) ? stored : throw new GameLaunchException(GameLaunchError.InvalidProfile);
    }

    private GameLaunchResult EndUnstartedLaunch(string gameId, GameRunStatus statusBeforeLaunch, GameLaunchError error)
    {
        lock (_gate)
        {
            var entry = GetEntry(gameId);
            entry.Launching = false;
            if (!_disposed)
            {
                Publish(
                    gameId,
                    entry,
                    error is GameLaunchError.Cancelled or GameLaunchError.AlreadyRunning
                        ? entry.Status.LaunchAbandoned(statusBeforeLaunch)
                        : entry.Status.LaunchFailed(error));
            }
        }

        if (error == GameLaunchError.Cancelled)
        {
            _logger.LogInformation("The launch of {GameId} was cancelled", gameId);
        }
        else
        {
            _logger.LogWarning("Could not launch {GameId}: {Error}", gameId, error);
        }

        return new GameLaunchResult(error);
    }

    /// <param name="startedAt">When the launcher started the process; null for one it found, which gets no quick-exit hint.</param>
    /// <param name="retainedHold">
    /// A plan hold that outlives the start (the PCSX2 disc image): released when the process exits,
    /// when observation stops (service disposal), or after <see cref="DiscImageHoldTime"/>.
    /// </param>
    private async Task MonitorAsync(string gameId, IGameProcess process, long? startedAt, IDisposable? retainedHold = null)
    {
        using var hold = retainedHold is null ? null : new TimedRelease(retainedHold, DiscImageHoldTime, _timeProvider);
        int? exitCode;
        try
        {
            exitCode = await process.WaitForExitAsync(_disposal.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposal.IsCancellationRequested)
        {
            process.Dispose();
            return;
        }
        catch (Exception exception)
        {
            // The process can no longer be observed. It is reported as exited with an unknown code
            // rather than as running indefinitely; the running-process check still guards relaunches.
            _logger.LogWarning("Could not observe {GameId}: {Exception}", gameId, ExceptionSummary.Describe(exception));
            exitCode = null;
        }

        process.Dispose();

        // Released before the exit is reported, so the image is free once "Exited" is shown.
        hold?.Dispose();
        var exitedQuickly =startedAt is { } started && _timeProvider.GetElapsedTime(started) < GameRunStatus.QuickExitThreshold;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var entry = GetEntry(gameId);
            Publish(gameId, entry, entry.Status.ProcessExited(exitCode, exitedQuickly));
        }

        _logger.LogInformation("{GameId} exited with code {ExitCode}", gameId, exitCode);
    }

    private static bool HasExited(IGameProcess process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static bool IsUsableProfile(GameLaunchProfile profile, string gameId) =>
        string.Equals(profile.GameId, gameId, StringComparison.Ordinal) &&
        GameLaunchProfileRules.Validate(profile) == GameLaunchError.None;

    private static bool IsPersistenceFailure(Exception exception) =>
        exception is DbException or IOException or UnauthorizedAccessException or ObjectDisposedException or InvalidOperationException;

    private GameEntry GetEntry(string gameId)
    {
        if (!_games.TryGetValue(gameId, out var entry))
        {
            entry = new GameEntry();
            _games.Add(gameId, entry);
        }

        return entry;
    }

    private void Publish(string gameId, GameEntry entry, GameRunStatus status)
    {
        if (entry.Status.Equals(status))
        {
            return;
        }

        entry.Status = status;
        try
        {
            StatusChanged?.Invoke(this, new GameRunStatusChangedEventArgs(gameId, status));
        }
        catch (Exception exception)
        {
            // A failing subscriber must not leave the tracked state inconsistent.
            _logger.LogError("A launch status subscriber failed: {Exception}", ExceptionSummary.Describe(exception));
        }
    }

    private sealed class GameEntry
    {
        public GameRunStatus Status { get; set; } = GameRunStatus.Stopped;

        public bool Launching { get; set; }
    }
}
