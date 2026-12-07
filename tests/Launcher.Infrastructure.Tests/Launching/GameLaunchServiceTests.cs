using Launcher.Core;
using Launcher.Core.Launching;
using Launcher.Infrastructure.Launching;

namespace Launcher.Infrastructure.Tests.Launching;

public sealed class GameLaunchServiceTests : IDisposable
{
    private const string GameId = "inscryption";
    private const string Sentinel = "SENTINEL";
    private const string Root = @"C:\Games\SENTINEL Root";
    private const string Executable = Root + @"\SENTINEL Game.exe";

    private readonly FakeInstallationService _installations = new();
    private readonly InMemoryLaunchProfileRepository _profiles = new();
    private readonly FakeLaunchPlanner _planner = new();
    private readonly FakeProcessLauncher _launcher = new();
    private readonly FakeRunningProcessProbe _probe = new();
    private readonly FakeElevation _elevation = new();
    private readonly SteppingTimeProvider _time = new();
    private readonly RecordingLogger<GameLaunchService> _logger = new();
    private readonly GameLaunchService _service;
    private readonly StatusRecorder _statuses;

    public GameLaunchServiceTests()
    {
        _installations.Set(new GameInstallation(GameId, Root, GameInstallationOrigin.Manual, true, Executable));
        _service = new GameLaunchService(_installations, _profiles, _planner, _launcher, _probe, _elevation, _time, _logger, new FakeSteamClientPlanner(), new FakeProcessWatcher());
        _statuses = new StatusRecorder(_service, GameId);
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _service.Dispose();
        _logger.AssertNoEntryContains(Sentinel, "--secret", "C:\\Games");
    }

    [Theory]
    [InlineData("unknown-game")]
    [InlineData("Not A Game")]
    public async Task UnsupportedGamesAreRefusedWithoutAnyWork(string gameId)
    {
        Assert.False(_service.IsLaunchSupported(gameId));
        var result = await _service.LaunchAsync(gameId, TestToken);

        Assert.Equal(GameLaunchError.LaunchNotSupported, result.Error);
        Assert.Equal(0, _planner.Plans);
        Assert.Equal(GameRunStatus.Stopped, _service.GetStatus(gameId));
    }

    /// <summary>
    /// q69: the game has started, then releasing the plan's handles fails. The process handle is
    /// released at once and the launch reports a failed start; the game is not stopped.
    /// </summary>
    [Fact]
    public async Task AFailureAfterTheGameHasStartedReleasesTheProcessHandleAndReportsAFailedStart()
    {
        _planner.FailHoldRelease = true;

        var result = await _service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.StartFailed, result.Error);
        var process = Assert.Single(_launcher.Started);
        Assert.True(process.IsDisposed);
        Assert.False(process.HasExited);
        Assert.True(Assert.Single(_planner.Holds).IsReleased);
        Assert.Equal(GameRunState.Failed, _service.GetStatus(GameId).State);
        Assert.Contains(_logger.Entries, entry => entry.Contains("the game is not observed", StringComparison.Ordinal));

        // Nothing was left behind: the next launch starts and is observed.
        _planner.FailHoldRelease = false;
        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);
        Assert.False(_launcher.Started[1].IsDisposed);
    }

    [Fact]
    public async Task ALaunchReportsStartingRunningAndExitedInOrder()
    {
        var result = await _service.LaunchAsync(GameId, TestToken);

        Assert.True(result.Started);
        var process = Assert.Single(_launcher.Started);
        Assert.Equal(GameRunState.Running, _service.GetStatus(GameId).State);
        Assert.Equal(1, _service.GetStatus(GameId).RunningInstances);

        _time.Advance(TimeSpan.FromSeconds(11));
        process.Exit(3);
        var exited = _statuses.WaitFor(status => status.State == GameRunState.Exited);

        Assert.Equal([GameRunState.Starting, GameRunState.Running, GameRunState.Exited], _statuses.States);
        Assert.Equal(3, exited.ExitCode);
        Assert.False(exited.ExitedQuickly);
        Assert.Equal(0, exited.RunningInstances);
        Assert.True(process.IsDisposed);
    }

    [Fact]
    public async Task AQuickExitAndAnUnreadableExitCodeAreReported()
    {
        await _service.LaunchAsync(GameId, TestToken);
        _time.Advance(TimeSpan.FromSeconds(9));
        _launcher.Started[0].Exit(null);

        var exited = _statuses.WaitFor(status => status.State == GameRunState.Exited);
        Assert.Null(exited.ExitCode);
        Assert.True(exited.ExitedQuickly);
    }

    [Fact]
    public async Task AProcessThatExitsDuringStartupIsNeverReportedAsRunning()
    {
        _launcher.StartExited = true;
        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);

        _statuses.WaitFor(status => status.State == GameRunState.Exited);
        Assert.Equal([GameRunState.Starting, GameRunState.Exited], _statuses.States);
    }

    [Fact]
    public async Task AProcessThatCannotBeObservedIsReportedAsExitedWithAnUnknownCode()
    {
        await _service.LaunchAsync(GameId, TestToken);
        _launcher.Started[0].FailObservation(new InvalidOperationException(Sentinel + " " + Executable));

        var exited = _statuses.WaitFor(status => status.State == GameRunState.Exited);
        Assert.Null(exited.ExitCode);
        Assert.True(_launcher.Started[0].IsDisposed);
    }

    [Fact]
    public async Task AnElevatedLauncherRefusesToLaunch()
    {
        _elevation.Elevated = true;
        var result = await _service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.LauncherElevated, result.Error);
        Assert.Equal(0, _planner.Plans);
        Assert.Empty(_launcher.Started);
        Assert.Equal(GameRunState.Failed, _service.GetStatus(GameId).State);
        Assert.Equal(GameLaunchError.LauncherElevated, _service.GetStatus(GameId).Error);
    }

    [Fact]
    public async Task AnUndeterminedElevationRefusesToLaunch()
    {
        _elevation.Failure = new UnauthorizedAccessException(Sentinel);
        Assert.Equal(GameLaunchError.PrivilegeCheckFailed, (await _service.LaunchAsync(GameId, TestToken)).Error);
        Assert.Equal(0, _planner.Plans);
    }

    [Fact]
    public async Task MissingUnavailableAndUnconfiguredGamesAreReported()
    {
        Assert.Equal(GameLaunchError.GameNotAvailable, (await _service.LaunchAsync("skul", TestToken)).Error);

        _installations.Set(new GameInstallation("skul", Root, GameInstallationOrigin.Manual, false, Executable));
        Assert.Equal(GameLaunchError.GameNotAvailable, (await _service.LaunchAsync("skul", TestToken)).Error);

        _installations.Set(new GameInstallation("skul", Root, GameInstallationOrigin.Steam, true));
        Assert.Equal(GameLaunchError.ExecutableNotConfigured, (await _service.LaunchAsync("skul", TestToken)).Error);

        _installations.Failure = new InvalidDataException(Sentinel);
        Assert.Equal(GameLaunchError.StartFailed, (await _service.LaunchAsync("skul", TestToken)).Error);
        Assert.Equal(0, _planner.Plans);
    }

    [Fact]
    public async Task PlannerAndProcessCreationFailuresAreReported()
    {
        _planner.Rejection = GameLaunchError.ExecutableOutsideGameRoot;
        Assert.Equal(GameLaunchError.ExecutableOutsideGameRoot, (await _service.LaunchAsync(GameId, TestToken)).Error);
        Assert.Equal(GameLaunchError.ExecutableOutsideGameRoot, _service.GetStatus(GameId).Error);

        _planner.Rejection = GameLaunchError.None;
        _launcher.Failure = new GameLaunchException(GameLaunchError.BadExecutableFormat);
        Assert.Equal(GameLaunchError.BadExecutableFormat, (await _service.LaunchAsync(GameId, TestToken)).Error);

        _launcher.Failure = new InvalidOperationException(Sentinel + " " + Executable);
        Assert.Equal(GameLaunchError.StartFailed, (await _service.LaunchAsync(GameId, TestToken)).Error);
        Assert.Equal(GameRunState.Failed, _service.GetStatus(GameId).State);
        Assert.Empty(_launcher.Started);
        Assert.Contains(_logger.Entries, entry => entry.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
    }

    [Fact]
    public async Task StoredProfilesAreRevalidatedBeforeEveryLaunch()
    {
        _profiles.Put(GameId, new GameLaunchProfile(GameId, ["bad\u0001" + Sentinel]));
        Assert.Equal(GameLaunchError.InvalidProfile, (await _service.LaunchAsync(GameId, TestToken)).Error);

        _profiles.Put(GameId, new GameLaunchProfile(GameId, workingDirectory: "relative"));
        Assert.Equal(GameLaunchError.InvalidProfile, (await _service.LaunchAsync(GameId, TestToken)).Error);

        _profiles.Put(GameId, new GameLaunchProfile("skul"));
        Assert.Equal(GameLaunchError.InvalidProfile, (await _service.LaunchAsync(GameId, TestToken)).Error);

        _profiles.Failure = new InvalidDataException(Sentinel);
        Assert.Equal(GameLaunchError.InvalidProfile, (await _service.LaunchAsync(GameId, TestToken)).Error);

        _profiles.Failure = new IOException(Sentinel + " " + Root);
        Assert.Equal(GameLaunchError.ProfileUnavailable, (await _service.LaunchAsync(GameId, TestToken)).Error);
        Assert.Equal(0, _planner.Plans);
    }

    [Fact]
    public async Task TheProfileIsPassedToThePlannerExactly()
    {
        string[] arguments = ["--secret", "", "with space", Sentinel];
        var workingDirectory = Root + @"\Data";
        _profiles.Put(GameId, new GameLaunchProfile(GameId, arguments, workingDirectory));

        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);
        Assert.Equal(arguments, _launcher.Started[0].Arguments);
        Assert.Equal(workingDirectory, Assert.Single(_planner.Created).WorkingDirectory);
    }

    [Fact]
    public async Task ASecondLaunchIsRefusedWhileRunningUnlessMultipleInstancesAreAllowed()
    {
        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);
        Assert.Equal(GameLaunchError.AlreadyRunning, (await _service.LaunchAsync(GameId, TestToken)).Error);
        Assert.Single(_launcher.Started);
        Assert.Equal(1, _planner.Plans);
        Assert.Equal(1, _service.GetStatus(GameId).RunningInstances);
        Assert.Equal(GameLaunchError.None, _service.GetStatus(GameId).Error);

        _profiles.Put(GameId, new GameLaunchProfile(GameId, allowMultipleInstances: true));
        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);
        Assert.Equal(2, _service.GetStatus(GameId).RunningInstances);
        Assert.Equal(1, _probe.Checks);

        var recorded = _statuses.Statuses.Count;
        _launcher.Started[0].Exit(0);
        _statuses.WaitFor(status => status.State == GameRunState.Running && status.RunningInstances == 1, recorded);
        _launcher.Started[1].Exit(1);
        Assert.Equal(1, _statuses.WaitFor(status => status.State == GameRunState.Exited).ExitCode);
    }

    [Fact]
    public async Task AGameRunningOutsideTheLauncherIsNotStartedAgain()
    {
        _probe.Running = true;
        Assert.Equal(GameLaunchError.AlreadyRunning, (await _service.LaunchAsync(GameId, TestToken)).Error);
        Assert.Empty(_launcher.Started);
        Assert.Equal(GameRunStatus.Stopped, _service.GetStatus(GameId));
        Assert.Equal([GameRunState.Starting, GameRunState.Stopped], _statuses.States);

        _profiles.Put(GameId, new GameLaunchProfile(GameId, allowMultipleInstances: true));
        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);
        Assert.Equal(1, _probe.Checks);
    }

    [Fact]
    public async Task AFailedLaunchWhileRunningKeepsTheRunningStatus()
    {
        _profiles.Put(GameId, new GameLaunchProfile(GameId, allowMultipleInstances: true));
        await _service.LaunchAsync(GameId, TestToken);
        _planner.Rejection = GameLaunchError.ExecutableNotFound;

        Assert.Equal(GameLaunchError.ExecutableNotFound, (await _service.LaunchAsync(GameId, TestToken)).Error);
        var status = _service.GetStatus(GameId);
        Assert.Equal((GameRunState.Running, 1, GameLaunchError.ExecutableNotFound), (status.State, status.RunningInstances, status.Error));
    }

    [Fact]
    public async Task CancellationBeforeProcessCreationStartsNothing()
    {
        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            Assert.Equal(GameLaunchError.Cancelled, (await _service.LaunchAsync(GameId, cancelled.Token)).Error);
            Assert.Equal(0, _planner.Plans);
        }

        using var duringPlanning = new CancellationTokenSource();
        _planner.OnPlan = duringPlanning.Cancel;
        Assert.Equal(GameLaunchError.Cancelled, (await _service.LaunchAsync(GameId, duringPlanning.Token)).Error);

        Assert.Empty(_launcher.Started);
        Assert.Equal(GameRunStatus.Stopped, _service.GetStatus(GameId));
        Assert.DoesNotContain(GameRunState.Failed, _statuses.States);
    }

    [Fact]
    public async Task CancellationAfterProcessCreationDoesNotAffectTheGame()
    {
        using var cancellation = new CancellationTokenSource();
        _launcher.OnStart = _ => cancellation.Cancel();

        Assert.True((await _service.LaunchAsync(GameId, cancellation.Token)).Started);
        await Task.Delay(100, TestToken);

        var process = Assert.Single(_launcher.Started);
        Assert.False(process.IsDisposed);
        Assert.Equal(GameRunState.Running, _service.GetStatus(GameId).State);
    }

    [Fact]
    public async Task OneHundredConcurrentLaunchAttemptsStartOneProcess()
    {
        using var gate = new ManualResetEventSlim();
        _planner.OnPlan = () => gate.Wait(TimeSpan.FromSeconds(30));

        var attempts = Enumerable.Range(0, 100).Select(_ => Task.Run(() => _service.LaunchAsync(GameId), TestToken)).ToArray();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (attempts.Count(attempt => attempt.IsCompleted) < 99 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, TestToken);
        }

        gate.Set();
        var results = await Task.WhenAll(attempts);

        Assert.Single(results, result => result.Started);
        Assert.All(results.Where(result => !result.Started), result => Assert.Equal(GameLaunchError.LaunchInProgress, result.Error));
        Assert.Single(_launcher.Started);
        Assert.Equal(1, _planner.Plans);
        Assert.Equal(GameLaunchError.AlreadyRunning, (await _service.LaunchAsync(GameId, TestToken)).Error);
    }

    [Fact]
    public async Task AFailingStatusSubscriberDoesNotBreakTheLaunch()
    {
        _service.StatusChanged += (_, _) => throw new InvalidOperationException(Sentinel);

        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);
        Assert.Equal(GameRunState.Running, _service.GetStatus(GameId).State);
    }

    [Fact]
    public async Task DisposingTheServiceStopsObservingWithoutStoppingTheGame()
    {
        await _service.LaunchAsync(GameId, TestToken);
        var process = _launcher.Started[0];

        _service.Dispose();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!process.IsDisposed && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, TestToken);
        }

        Assert.True(process.IsDisposed);
        Assert.False(process.HasExited);
        process.Exit(0);
        await Task.Delay(100, TestToken);
        Assert.DoesNotContain(GameRunState.Exited, _statuses.States);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => _service.LaunchAsync(GameId, TestToken));
        _service.Dispose();
    }

    [Fact]
    public async Task DisposingDuringPlanningStartsNothing()
    {
        _planner.OnPlan = _service.Dispose;

        Assert.Equal(GameLaunchError.Cancelled, (await _service.LaunchAsync(GameId, TestToken)).Error);
        Assert.Empty(_launcher.Started);
    }

    [Fact]
    public async Task DisposingDuringProcessCreationReleasesTheHandleAndLeavesTheGameRunning()
    {
        _launcher.OnStart = _ => _service.Dispose();

        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);
        var process = Assert.Single(_launcher.Started);
        Assert.True(process.IsDisposed);
        Assert.False(process.HasExited);
        Assert.DoesNotContain(GameRunState.Running, _statuses.States);
    }

    [Fact]
    public void ProfilesAreReadWithFallbacksForMissingInvalidAndUnavailableRecords()
    {
        var fallback = GameLaunchProfile.CreateDefault(GameId);
        Assert.Equal(new LaunchProfileLookup(fallback, GameLaunchError.None, false), _service.GetProfile(GameId));

        var stored = new GameLaunchProfile(GameId, ["-windowed"], Root, true);
        _profiles.Put(GameId, stored);
        Assert.Equal(new LaunchProfileLookup(stored, GameLaunchError.None, true), _service.GetProfile(GameId));

        _profiles.Put(GameId, new GameLaunchProfile(GameId, ["bad\u0001"]));
        Assert.Equal(new LaunchProfileLookup(fallback, GameLaunchError.InvalidProfile, true), _service.GetProfile(GameId));

        _profiles.Failure = new InvalidDataException(Sentinel);
        Assert.Equal(new LaunchProfileLookup(fallback, GameLaunchError.InvalidProfile, true), _service.GetProfile(GameId));

        _profiles.Failure = new IOException(Sentinel);
        Assert.Equal(new LaunchProfileLookup(fallback, GameLaunchError.ProfileUnavailable, false), _service.GetProfile(GameId));

        Assert.Equal(GameLaunchError.LaunchNotSupported, _service.GetProfile("unknown-game").Error);
        // ADR 0014: Shadow Tower Abyss is launchable, and its default profile is a PCSX2 one.
        _profiles.Failure = null;
        Assert.Equal(
            new LaunchProfileLookup(new GameLaunchProfile("shadow-tower-abyss", method: LaunchMethod.Pcsx2), GameLaunchError.None, false),
            _service.GetProfile("shadow-tower-abyss"));
        Assert.Equal(GameLaunchError.UnknownGame, _service.GetProfile("Not An Id").Error);
    }

    [Fact]
    public void ProfilesAreValidatedBeforeSaving()
    {
        Assert.Equal(GameLaunchError.InvalidArguments, _service.SaveProfile(new GameLaunchProfile(GameId, ["line\nbreak"])));
        Assert.Equal(GameLaunchError.InvalidWorkingDirectory, _service.SaveProfile(new GameLaunchProfile(GameId, workingDirectory: "relative")));
        Assert.Equal(GameLaunchError.UnknownGame, _service.SaveProfile(new GameLaunchProfile("Not An Id")));
        Assert.Equal(GameLaunchError.LaunchNotSupported, _service.SaveProfile(new GameLaunchProfile("unknown-game")));
        // ADR 0014: a PS2 game is never saved with the direct or Steam method.
        Assert.Equal(GameLaunchError.LaunchMethodNotSupported, _service.SaveProfile(new GameLaunchProfile("shadow-tower-abyss")));
        Assert.Equal(
            GameLaunchError.LaunchMethodNotSupported,
            _service.SaveProfile(new GameLaunchProfile("shadow-tower-abyss", method: LaunchMethod.Steam)));
        Assert.Equal(
            GameLaunchError.WorkingDirectoryOutsideGameRoot,
            _service.SaveProfile(new GameLaunchProfile(GameId, workingDirectory: @"C:\Games\SENTINEL Root Sibling")));
        Assert.Equal(0, _profiles.Saves);

        var profile = new GameLaunchProfile(GameId, ["--secret"], Root + @"\Data", true);
        Assert.Equal(GameLaunchError.None, _service.SaveProfile(profile));
        Assert.Equal(profile, _profiles.Get(GameId));

        _profiles.Failure = new IOException(Sentinel);
        Assert.Equal(GameLaunchError.ProfileUnavailable, _service.SaveProfile(profile));
    }

    [Fact]
    public void ProfilesCanBeReset()
    {
        _profiles.Put(GameId, new GameLaunchProfile(GameId, ["--secret"]));
        Assert.Equal(GameLaunchError.None, _service.ResetProfile(GameId));
        Assert.Null(_profiles.Get(GameId));
        Assert.Equal(GameLaunchError.UnknownGame, _service.ResetProfile("Not An Id"));

        _profiles.Failure = new IOException(Sentinel);
        Assert.Equal(GameLaunchError.ProfileUnavailable, _service.ResetProfile(GameId));
    }
}
