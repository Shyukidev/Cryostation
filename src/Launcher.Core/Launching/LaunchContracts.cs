namespace Launcher.Core.Launching;

/// <summary>
/// Starts registered games directly and reports the status of the processes it started. It
/// never stops, injects into, or otherwise controls a game process after it starts.
/// </summary>
public interface IGameLaunchService
{
    /// <summary>
    /// Raised on the launching thread or a background thread while the service holds its lock.
    /// Handlers must not block; UI handlers must marshal to the UI thread.
    /// </summary>
    event EventHandler<GameRunStatusChangedEventArgs>? StatusChanged;

    bool IsLaunchSupported(string gameId);

    GameRunStatus GetStatus(string gameId);

    /// <summary>Cancellation is honored only before the process is created.</summary>
    Task<GameLaunchResult> LaunchAsync(string gameId, CancellationToken cancellationToken = default);

    LaunchProfileLookup GetProfile(string gameId);

    GameLaunchError SaveProfile(GameLaunchProfile profile);

    GameLaunchError ResetProfile(string gameId);
}

/// <summary>
/// A stored or default profile. When <see cref="Error"/> is set, <see cref="Profile"/> is the
/// default profile and the stored one must be reset before launching.
/// </summary>
public sealed record LaunchProfileLookup(GameLaunchProfile Profile, GameLaunchError Error, bool IsStored);

public interface ILaunchProfileRepository
{
    /// <summary>Returns null when none is stored; throws <see cref="InvalidDataException"/> for a malformed record.</summary>
    GameLaunchProfile? Get(string gameId);

    void Save(GameLaunchProfile profile);

    void Remove(string gameId);
}

/// <summary>Validates a launch against the file system immediately before process creation.</summary>
public interface IGameLaunchPlanner
{
    /// <summary>Throws <see cref="GameLaunchException"/> when the launch is not allowed.</summary>
    GameLaunchPlan Plan(GameInstallation installation, GameLaunchProfile profile);
}

/// <summary>
/// Validates a launch in PCSX2 (ADR 0014) immediately before process creation: the profile's
/// <c>pcsx2-qt.exe</c> and the installation's disc image are opened by handle and checked, and the
/// plan carries the launcher-owned argument vector of <see cref="Pcsx2LaunchArguments"/>. The image
/// is held with read access and read sharing only and its content is never read.
/// </summary>
public interface IPcsx2LaunchPlanner
{
    /// <summary>Throws <see cref="GameLaunchException"/> when the launch is not allowed.</summary>
    GameLaunchPlan Plan(GameInstallation installation, GameLaunchProfile profile);
}

/// <summary>
/// A validated launch. It may hold the executable open, denying writes and deletion, until
/// it is disposed after process creation. A plan may also carry a hold that must outlive process
/// creation (ADR 0014: the disc image stays held until PCSX2 has had time to open it); the
/// launcher takes that hold with <see cref="TakeRetainedHold"/> once the process has started, and
/// disposing the plan releases it when it was not taken. Only the launch planners create a plan, after
/// they validated the executable, so other code cannot hand the process launcher an unchecked path.
/// </summary>
public sealed class GameLaunchPlan : IDisposable
{
    private IDisposable? _executableHold;
    private IDisposable? _retainedHold;

    internal GameLaunchPlan(
        string executablePath,
        string resolvedExecutablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IDisposable? executableHold = null,
        IDisposable? retainedHold = null)
    {
        ArgumentNullException.ThrowIfNull(executablePath);
        ArgumentNullException.ThrowIfNull(resolvedExecutablePath);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(workingDirectory);
        ExecutablePath = executablePath;
        ResolvedExecutablePath = resolvedExecutablePath;
        Arguments = [.. arguments];
        WorkingDirectory = workingDirectory;
        _executableHold = executableHold;
        _retainedHold = retainedHold;
    }

    /// <summary>
    /// Hands the hold that must outlive process creation to the caller, who then releases it; null
    /// when the plan has none or it was already taken or released.
    /// </summary>
    public IDisposable? TakeRetainedHold() => Interlocked.Exchange(ref _retainedHold, null);

    public string ExecutablePath { get; }

    /// <summary>The executable's final path after resolving links on the way to it.</summary>
    public string ResolvedExecutablePath { get; }

    public IReadOnlyList<string> Arguments { get; }

    public string WorkingDirectory { get; }

    public void Dispose()
    {
        Interlocked.Exchange(ref _executableHold, null)?.Dispose();
        Interlocked.Exchange(ref _retainedHold, null)?.Dispose();
    }
}

public interface IGameProcessLauncher
{
    /// <summary>Starts the planned executable without a shell. Throws <see cref="GameLaunchException"/>.</summary>
    IGameProcess Start(GameLaunchPlan plan);
}

/// <summary>A started game process. Disposing releases the handle without affecting the process.</summary>
public interface IGameProcess : IDisposable
{
    bool HasExited { get; }

    /// <summary>Completes when the process exits, with its exit code, or null when the code cannot be read.</summary>
    Task<int?> WaitForExitAsync(CancellationToken cancellationToken);
}

/// <summary>Detects a running process for the planned executable, including ones started elsewhere.</summary>
public interface IRunningProcessProbe
{
    bool IsRunning(GameLaunchPlan plan);
}

public interface IProcessElevation
{
    /// <summary>Throws when elevation cannot be determined.</summary>
    bool IsElevated();
}

/// <summary>
/// Plans the start of the Steam client for a launch through Steam (ADR 0012): the located
/// <c>steam.exe</c>, validated by handle like a game executable, with <c>-applaunch</c>, the app ID
/// and the allowed arguments. Throws <see cref="GameLaunchException"/> when no valid client exists.
/// </summary>
public interface ISteamClientPlanner
{
    GameLaunchPlan Plan(string appId, IReadOnlyList<string> arguments);
}

/// <summary>
/// Finds a live process whose image is the planned executable and keeps a handle to it that can
/// only query and wait (ADR 0012). It never stops or signals the process.
/// </summary>
public interface IGameProcessWatcher
{
    /// <summary>
    /// The processes of the planned executable that run now, before Steam is asked to start the
    /// game. Their handles are kept until the snapshot is disposed, so their process IDs cannot be
    /// reused by a later process in the meantime.
    /// </summary>
    IDisposable SnapshotRunning(GameLaunchPlan plan);

    /// <summary>A matching process that is not in <paramref name="before"/>, or null when none runs now.</summary>
    IGameProcess? TryAttach(GameLaunchPlan plan, IDisposable before);
}
