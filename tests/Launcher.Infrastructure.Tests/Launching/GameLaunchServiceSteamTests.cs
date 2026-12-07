using Launcher.Core;
using Launcher.Core.Launching;
using Launcher.Infrastructure.Launching;

namespace Launcher.Infrastructure.Tests.Launching;

/// <summary>
/// Launch through Steam (ADR 0012) against a fake process starter, a fake Steam client planner and
/// a fake process watcher: nothing is started, no Steam client is looked for.
/// </summary>
public sealed class GameLaunchServiceSteamTests : IDisposable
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
    private readonly FakeSteamClientPlanner _steam = new();
    private readonly FakeProcessWatcher _watcher = new();
    private readonly RecordingLogger<GameLaunchService> _logger = new();
    private GameLaunchService? _service;
    private StatusRecorder? _statuses;

    public GameLaunchServiceSteamTests()
    {
        _installations.Set(new GameInstallation(GameId, Root, GameInstallationOrigin.Steam, true, Executable));
        _installations.Set(new GameInstallation("skul", @"C:\Games\SENTINEL Skul", GameInstallationOrigin.Steam, true, @"C:\Games\SENTINEL Skul\Skul.exe"));
        _profiles.Put(GameId, new GameLaunchProfile(GameId, ["-windowed", "-screen-width", "1920"], method: LaunchMethod.Steam));
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private GameLaunchService Service => _service ??= Create(attempts: 1000, interval: TimeSpan.FromMilliseconds(5));

    private StatusRecorder Statuses => _statuses ??= new StatusRecorder(Service, GameId);

    public void Dispose()
    {
        _service?.Dispose();
        _logger.AssertNoEntryContains(Sentinel, "-screen-width", "1920", @"C:\Games", "steam.exe", @"C:\Program Files");
    }

    [Fact]
    public async Task SteamIsAskedToStartTheGameWithItsAppIdAndTheUsersArgumentsAndTheGameIsThenObserved()
    {
        _ = Statuses;
        var result = await Service.LaunchAsync(GameId, TestToken);

        Assert.True(result.Started);
        // The game's executable was planned (validated) and checked for a running instance first.
        Assert.Equal(1, _planner.Plans);
        Assert.Equal(1, _probe.Checks);
        var asked = Assert.Single(_steam.Calls);
        Assert.Equal("1092790", asked.AppId);
        Assert.Equal(["-windowed", "-screen-width", "1920"], asked.Arguments);
        var client = Assert.Single(_launcher.Started);
        Assert.Equal(["-applaunch", "1092790", "-windowed", "-screen-width", "1920"], client.Arguments);
        // Steam's client is released at once; it is never waited for.
        Assert.True(client.IsDisposed);
        Assert.Equal(GameRunState.Starting, Service.GetStatus(GameId).State);

        var game = _watcher.Appear();
        var running = Statuses.WaitFor(status => status.State == GameRunState.Running);
        Assert.Equal(1, running.RunningInstances);
        // What is watched for is the game's validated executable, not Steam.
        Assert.All(_watcher.Plans, plan => Assert.Equal(Executable, plan.ResolvedExecutablePath));

        // The real watch reports no exit code for a process the launcher did not start.
        game.Exit(null);
        var exited = Statuses.WaitFor(status => status.State == GameRunState.Exited);
        Assert.Null(exited.ExitCode);
        Assert.False(exited.ExitedQuickly);
        Assert.Equal([GameRunState.Starting, GameRunState.Running, GameRunState.Exited], Statuses.States);
        Assert.True(game.IsDisposed);
    }

    /// <summary>
    /// q69: Steam's client has started, then releasing the client plan's handles fails. The client's
    /// handle and the snapshot of instances that ran before (with their handles) are released at
    /// once, nothing is watched, and the launch reports a failed start.
    /// </summary>
    [Fact]
    public async Task AFailureAfterSteamHasStartedReleasesTheClientAndTheSnapshotAndReportsAFailedStart()
    {
        _profiles.Put(GameId, new GameLaunchProfile(GameId, allowMultipleInstances: true, method: LaunchMethod.Steam));
        var earlier = _watcher.Appear();
        _steam.FailHoldRelease = true;

        var result = await Service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.StartFailed, result.Error);
        var client = Assert.Single(_launcher.Started);
        Assert.True(client.IsDisposed);
        Assert.True(Assert.Single(_steam.Holds).IsReleased);
        Assert.Equal(1, _watcher.Snapshots);
        Assert.True(_watcher.SnapshotDisposed);
        Assert.Equal([earlier], _watcher.LastSnapshotProcesses);
        Assert.Equal(0, _watcher.Looks);
        Assert.Equal(GameRunState.Failed, Service.GetStatus(GameId).State);
        Assert.Contains(_logger.Entries, entry => entry.Contains("the game is not watched", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailureBeforeSteamIsAskedReleasesTheSnapshotAndStartsNothing()
    {
        _launcher.Failure = new GameLaunchException(GameLaunchError.AccessDenied);

        var result = await Service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.AccessDenied, result.Error);
        Assert.Empty(_launcher.Started);
        Assert.True(_watcher.SnapshotDisposed);
        Assert.True(Assert.Single(_steam.Holds).IsReleased);
    }

    [Fact]
    public async Task AnInstanceThatRanBeforeTheSteamLaunchIsNeverTakenForTheNewGame()
    {
        // Several instances are allowed, and one runs already when Steam is asked.
        _profiles.Put(GameId, new GameLaunchProfile(GameId, allowMultipleInstances: true, method: LaunchMethod.Steam));
        var earlier = _watcher.Appear();
        _service = Create(attempts: 5, interval: TimeSpan.FromMilliseconds(1));
        _ = Statuses;

        Assert.True((await Service.LaunchAsync(GameId, TestToken)).Started);

        // The earlier instance is not attached: nothing new appeared, so the launch is handed off.
        Statuses.WaitFor(status => status.State == GameRunState.HandedOff);
        Assert.Equal(1, _watcher.Snapshots);
        Assert.Equal(5, _watcher.Looks);
        Assert.True(_watcher.SnapshotDisposed);
        Assert.False(earlier.IsDisposed);
        Assert.Equal([GameRunState.Starting, GameRunState.HandedOff], Statuses.States);
    }

    [Fact]
    public async Task OnlyAProcessThatAppearsAfterTheSteamLaunchIsAttached()
    {
        _profiles.Put(GameId, new GameLaunchProfile(GameId, allowMultipleInstances: true, method: LaunchMethod.Steam));
        var earlier = _watcher.Appear();
        _ = Statuses;

        Assert.True((await Service.LaunchAsync(GameId, TestToken)).Started);
        var later = _watcher.Appear();
        Statuses.WaitFor(status => status.State == GameRunState.Running);

        earlier.Exit(null);
        await Task.Delay(50, TestToken);
        Assert.Equal(GameRunState.Running, Service.GetStatus(GameId).State);
        Assert.False(earlier.IsDisposed);

        later.Exit(null);
        Statuses.WaitFor(status => status.State == GameRunState.Exited);
        Assert.True(later.IsDisposed);
        Assert.True(_watcher.SnapshotDisposed);
    }

    [Fact]
    public async Task TheSnapshotIsReleasedWhenTheSteamClientCannotStart()
    {
        _launcher.Failure = new GameLaunchException(GameLaunchError.AccessDenied);

        Assert.Equal(GameLaunchError.AccessDenied, (await Service.LaunchAsync(GameId, TestToken)).Error);

        Assert.Equal(1, _watcher.Snapshots);
        Assert.True(_watcher.SnapshotDisposed);
    }

    [Fact]
    public async Task TheWorkingDirectorySettingIsNotUsedThroughSteam()
    {
        _profiles.Put(GameId, new GameLaunchProfile(GameId, [], Root + @"\Data", method: LaunchMethod.Steam));

        Assert.True((await Service.LaunchAsync(GameId, TestToken)).Started);

        var plan = Assert.Single(_planner.Created);
        Assert.Equal(Root, plan.WorkingDirectory);
        Assert.Equal(["-applaunch", "1092790"], Assert.Single(_launcher.Started).Arguments);
    }

    [Fact]
    public async Task EachGameUsesItsOwnAppId()
    {
        _profiles.Put("skul", new GameLaunchProfile("skul", method: LaunchMethod.Steam));

        Assert.True((await Service.LaunchAsync("skul", TestToken)).Started);

        Assert.Equal("1147560", Assert.Single(_steam.Calls).AppId);
    }

    [Fact]
    public async Task AGameThatIsNotSeenInTimeIsHandedOffAndCanBeLaunchedAgain()
    {
        _service = Create(attempts: 3, interval: TimeSpan.FromMilliseconds(1));
        _ = Statuses;

        Assert.True((await Service.LaunchAsync(GameId, TestToken)).Started);
        var handedOff = Statuses.WaitFor(status => status.State == GameRunState.HandedOff);

        Assert.Equal(0, handedOff.RunningInstances);
        Assert.Equal(GameLaunchError.None, handedOff.Error);
        Assert.Equal(3, _watcher.Looks);
        Assert.Equal([GameRunState.Starting, GameRunState.HandedOff], Statuses.States);
        // The watch has ended, so the next launch is not refused as "in progress".
        Assert.True((await Service.LaunchAsync(GameId, TestToken)).Started);
    }

    [Fact]
    public async Task WhileTheLauncherWatchesASecondLaunchIsRefusedAsInProgress()
    {
        Assert.True((await Service.LaunchAsync(GameId, TestToken)).Started);

        var second = await Service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.LaunchInProgress, second.Error);
        Assert.Single(_launcher.Started);
    }

    [Fact]
    public async Task AFolderRegisteredByHandIsNeverStartedThroughSteam()
    {
        _installations.Set(new GameInstallation(GameId, Root, GameInstallationOrigin.Manual, true, Executable));

        var result = await Service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.SteamLaunchNeedsSteamInstallation, result.Error);
        Assert.Empty(_steam.Calls);
        Assert.Empty(_launcher.Started);
        Assert.Equal(GameRunState.Failed, Service.GetStatus(GameId).State);
    }

    [Fact]
    public async Task ArgumentsSteamCannotTakeAreRefusedOnSaveAndAStoredOneBlocksTheLaunch()
    {
        var error = Service.SaveProfile(new GameLaunchProfile(GameId, ["two words"], method: LaunchMethod.Steam));
        Assert.Equal(GameLaunchError.InvalidSteamArguments, error);
        Assert.Equal(0, _profiles.Saves);

        // A tampered database could still hold one; it is checked again before the launch.
        _profiles.Put(GameId, new GameLaunchProfile(GameId, ["steam://open/console"], method: LaunchMethod.Steam));
        var result = await Service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.InvalidProfile, result.Error);
        Assert.Empty(_steam.Calls);
        Assert.Empty(_launcher.Started);
    }

    [Fact]
    public async Task NoValidSteamClientFailsTheLaunchWithoutStartingAnything()
    {
        _steam.Rejection = GameLaunchError.SteamNotFound;

        var result = await Service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.SteamNotFound, result.Error);
        Assert.Empty(_launcher.Started);
        Assert.Equal(GameLaunchError.SteamNotFound, Service.GetStatus(GameId).Error);
    }

    /// <summary>
    /// ADR 0012, O7, with the real Steam client planner over a temporary folder and a refusing
    /// publisher check: the launch fails with its own error, nothing is started or watched, and the
    /// log names only the error kind, never the client's folder.
    /// </summary>
    [Fact]
    public async Task ASteamClientNotSignedByValveIsNeverStarted()
    {
        using var directory = new TemporaryDirectory();
        var steamFolder = Directory.CreateDirectory(Path.Combine(directory.Path, "Steam")).FullName;
        File.WriteAllBytes(Path.Combine(steamFolder, "steam.exe"), []);
        var verifier = new WindowsSteamClientPlannerTests.FakePublisherVerifier { Outcome = _ => SteamClientSignatureCheck.OtherPublisher };
        var planner = new WindowsSteamClientPlanner(new FixedSteamRoots(steamFolder), verifier);
        using var service = new GameLaunchService(
            _installations, _profiles, _planner, _launcher, _probe, _elevation, _time, _logger, planner, _watcher);

        var result = await service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.SteamClientNotVerified, result.Error);
        Assert.Single(verifier.Checked);
        Assert.Empty(_launcher.Started);
        Assert.Equal(0, _watcher.Snapshots);
        Assert.Equal(GameLaunchError.SteamClientNotVerified, service.GetStatus(GameId).Error);
        Assert.Contains(_logger.Entries, entry => entry.Contains(nameof(GameLaunchError.SteamClientNotVerified), StringComparison.Ordinal));
        _logger.AssertNoEntryContains(directory.Path, steamFolder);

        // The same client, accepted by the check, is started as before.
        var accepting = new WindowsSteamClientPlanner(new FixedSteamRoots(steamFolder), new WindowsSteamClientPlannerTests.FakePublisherVerifier());
        using var accepted = new GameLaunchService(
            _installations, _profiles, _planner, _launcher, _probe, _elevation, _time, _logger, accepting, _watcher)
        {
            SteamWatchAttempts = 1,
            SteamWatchInterval = TimeSpan.FromMilliseconds(1)
        };
        Assert.True((await accepted.LaunchAsync(GameId, TestToken)).Started);
        var client = Assert.Single(_launcher.Started);
        Assert.Equal(["-applaunch", "1092790", "-windowed", "-screen-width", "1920"], client.Arguments);
    }

    private sealed class FixedSteamRoots(params string[] roots) : Launcher.Infrastructure.GameLibrary.ISteamRootLocator
    {
        public Launcher.Infrastructure.GameLibrary.SteamRootSearchResult FindRoots() => new(roots, 0);
    }

    [Fact]
    public async Task ARunningInstanceIsFoundBeforeSteamIsAsked()
    {
        _probe.Running = true;

        var result = await Service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.AlreadyRunning, result.Error);
        Assert.Empty(_steam.Calls);
        Assert.Empty(_launcher.Started);
        Assert.Equal(GameRunStatus.Stopped, Service.GetStatus(GameId));
    }

    [Fact]
    public async Task AnElevatedLauncherNeverStartsSteam()
    {
        _elevation.Elevated = true;

        var result = await Service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.LauncherElevated, result.Error);
        Assert.Empty(_steam.Calls);
        Assert.Empty(_launcher.Started);
    }

    [Fact]
    public async Task AStartFailureOfTheSteamClientIsReported()
    {
        _launcher.Failure = new GameLaunchException(GameLaunchError.AccessDenied);

        var result = await Service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.AccessDenied, result.Error);
        Assert.Equal(0, _watcher.Looks);
    }

    [Fact]
    public async Task AWatchThatFailsIsLoggedByTypeAndEndsHandedOff()
    {
        _service = Create(attempts: 2, interval: TimeSpan.FromMilliseconds(1));
        _ = Statuses;
        _watcher.Failure = new InvalidOperationException(Sentinel + " " + Executable);

        Assert.True((await Service.LaunchAsync(GameId, TestToken)).Started);

        Statuses.WaitFor(status => status.State == GameRunState.HandedOff);
        Assert.Contains(_logger.Entries, entry => entry.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClosingTheLauncherDuringTheWatchEndsItWithoutTouchingAnything()
    {
        _ = Statuses;
        Assert.True((await Service.LaunchAsync(GameId, TestToken)).Started);

        Service.Dispose();
        await Task.Delay(100, TestToken);
        var afterDispose = _watcher.Looks;
        var game = _watcher.Appear();
        await Task.Delay(100, TestToken);

        // The watch stopped; a game that appears now is neither looked for nor reported.
        Assert.Equal(afterDispose, _watcher.Looks);
        Assert.Equal([GameRunState.Starting], Statuses.States);
        Assert.False(game.IsDisposed);
    }

    [Fact]
    public async Task ADirectProfileIsStillStartedDirectly()
    {
        _profiles.Put(GameId, new GameLaunchProfile(GameId, ["-windowed"]));

        Assert.True((await Service.LaunchAsync(GameId, TestToken)).Started);

        Assert.Empty(_steam.Calls);
        Assert.Equal(["-windowed"], Assert.Single(_launcher.Started).Arguments);
        Assert.Equal(GameRunState.Running, Service.GetStatus(GameId).State);
        Assert.Equal(0, _watcher.Looks);
    }

    private GameLaunchService Create(int attempts, TimeSpan interval) => new(
        _installations, _profiles, _planner, _launcher, _probe, _elevation, _time, _logger, _steam, _watcher)
    {
        SteamWatchAttempts = attempts,
        SteamWatchInterval = interval
    };
}
