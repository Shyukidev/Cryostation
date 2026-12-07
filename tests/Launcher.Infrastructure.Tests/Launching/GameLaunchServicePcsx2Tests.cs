using Launcher.Core;
using Launcher.Core.Launching;
using Launcher.Infrastructure.Launching;

namespace Launcher.Infrastructure.Tests.Launching;

/// <summary>
/// Launch in PCSX2 (ADR 0014) against a fake PCSX2 planner, a fake process starter and a fake
/// running-process probe: nothing is started and no file is opened.
/// </summary>
public sealed class GameLaunchServicePcsx2Tests : IDisposable
{
    private const string GameId = "shadow-tower-abyss";
    private const string Sentinel = "SENTINEL";
    private const string ImageFolder = @"E:\SENTINEL PS2";
    private const string Image = ImageFolder + @"\SENTINEL Shadow Tower Abyss.chd";
    private const string Emulator = @"C:\SENTINEL PCSX2\pcsx2-qt.exe";

    private readonly FakeInstallationService _installations = new();
    private readonly InMemoryLaunchProfileRepository _profiles = new();
    private readonly FakeLaunchPlanner _planner = new();
    private readonly FakePcsx2Planner _pcsx2 = new();
    private readonly FakeProcessLauncher _launcher = new();
    private readonly FakeRunningProcessProbe _probe = new();
    private readonly FakeElevation _elevation = new();
    private readonly SteppingTimeProvider _time = new();
    private readonly FakeSteamClientPlanner _steam = new();
    private readonly RecordingLogger<GameLaunchService> _logger = new();

    /// <summary>A launch lock of this test only, so parallel tests never wait for each other.</summary>
    private readonly string _lockName = @"Local\Cryostation.Tests.Pcsx2Launch." + Guid.NewGuid().ToString("N");
    private readonly GameLaunchService _service;
    private readonly StatusRecorder _statuses;

    public GameLaunchServicePcsx2Tests()
    {
        _installations.Set(new GameInstallation(GameId, ImageFolder, GameInstallationOrigin.Manual, true, discImagePath: Image));
        _profiles.Put(GameId, Pcsx2Profile());
        _service = CreateService(_launcher, _probe);
        _statuses = new StatusRecorder(_service, GameId);
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _service.Dispose();
        // ADR 0014, section 12: never the PCSX2 path, the image path or name, or the arguments.
        _logger.AssertNoEntryContains(Sentinel, "pcsx2-qt", ".chd", "-batch", "-fullscreen", @"C:\", @"E:\");
    }

    [Fact]
    public async Task ShadowTowerAbyssStartsInTheChosenPcsx2WithTheLauncherOwnedArguments()
    {
        Assert.True(_service.IsLaunchSupported(GameId));

        var result = await _service.LaunchAsync(GameId, TestToken);

        Assert.True(result.Started);
        var planned = Assert.Single(_pcsx2.Calls);
        Assert.Equal(Pcsx2Profile(), planned.Profile);
        Assert.Equal(Image, planned.Installation.DiscImagePath);
        var process = Assert.Single(_launcher.Started);
        Assert.Equal(["-batch", "--", Image], process.Arguments);
        Assert.Equal(1, _probe.Checks);
        // Neither the game planner nor Steam is involved.
        Assert.Equal(0, _planner.Plans);
        Assert.Empty(_steam.Calls);
        Assert.True(_pcsx2.Created.Single().IsReleased);
        Assert.Equal(GameRunState.Running, _service.GetStatus(GameId).State);
        Assert.Contains(_logger.Entries, entry => entry.Contains("Pcsx2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pcsx2IsObservedLikeAGameUntilItExitsWithTheQuickExitHint()
    {
        await _service.LaunchAsync(GameId, TestToken);
        _time.Advance(TimeSpan.FromSeconds(3));
        _launcher.Started[0].Exit(1);

        var exited = _statuses.WaitFor(status => status.State == GameRunState.Exited);

        Assert.Equal([GameRunState.Starting, GameRunState.Running, GameRunState.Exited], _statuses.States);
        Assert.Equal(1, exited.ExitCode);
        Assert.True(exited.ExitedQuickly);
    }

    [Fact]
    public async Task APcsx2ThatAlreadyRunsIsRefusedAndNothingIsStarted()
    {
        _probe.Running = true;

        var result = await _service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.EmulatorAlreadyRunning, result.Error);
        Assert.Empty(_launcher.Started);
        Assert.True(_pcsx2.Created.Single().IsReleased);
        var failed = _statuses.WaitFor(status => status.State == GameRunState.Failed);
        Assert.Equal(GameLaunchError.EmulatorAlreadyRunning, failed.Error);
    }

    [Fact]
    public async Task OnlyOnePcsx2RunsForTheGameEvenWhenTheProbeSeesNothing()
    {
        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);

        var second = await _service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.AlreadyRunning, second.Error);
        Assert.Single(_launcher.Started);
        Assert.Single(_pcsx2.Calls);
    }

    [Fact]
    public async Task ASecondLaunchWhileTheFirstIsInProgressIsRefused()
    {
        using var gate = new ManualResetEventSlim();
        _pcsx2.OnPlan = () => gate.Wait(TestToken);

        var first = _service.LaunchAsync(GameId, TestToken);
        var second = await _service.LaunchAsync(GameId, TestToken);
        gate.Set();

        Assert.Equal(GameLaunchError.LaunchInProgress, second.Error);
        Assert.True((await first).Started);
        Assert.Single(_launcher.Started);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AnElevatedOrUncheckableLauncherNeverPlansOrStartsPcsx2(bool elevated, bool failure)
    {
        _elevation.Elevated = elevated;
        _elevation.Failure = failure ? new InvalidOperationException(Sentinel) : null;

        var result = await _service.LaunchAsync(GameId, TestToken);

        Assert.Equal(elevated ? GameLaunchError.LauncherElevated : GameLaunchError.PrivilegeCheckFailed, result.Error);
        Assert.Empty(_pcsx2.Calls);
        Assert.Empty(_launcher.Started);
    }

    [Fact]
    public async Task AMissingImageOrProgramIsReportedAsNotConfigured()
    {
        _installations.Set(new GameInstallation(GameId, ImageFolder, GameInstallationOrigin.Manual, true));
        Assert.Equal(GameLaunchError.DiscImageNotConfigured, (await _service.LaunchAsync(GameId, TestToken)).Error);

        _installations.Set(new GameInstallation(GameId, ImageFolder, GameInstallationOrigin.Manual, true, discImagePath: Image));
        _profiles.Remove(GameId);
        Assert.Equal(GameLaunchError.EmulatorNotConfigured, (await _service.LaunchAsync(GameId, TestToken)).Error);

        Assert.Empty(_pcsx2.Calls);
        Assert.Empty(_launcher.Started);
    }

    [Fact]
    public async Task AnUnavailableRegistrationIsNotLaunched()
    {
        _installations.Set(new GameInstallation(GameId, ImageFolder, GameInstallationOrigin.Manual, false, discImagePath: Image));

        Assert.Equal(GameLaunchError.GameNotAvailable, (await _service.LaunchAsync(GameId, TestToken)).Error);
        Assert.Empty(_pcsx2.Calls);
    }

    [Fact]
    public async Task AStoredDirectOrSteamProfileOfAPs2GameIsNeverUsed()
    {
        foreach (var method in new[] { LaunchMethod.Direct, LaunchMethod.Steam })
        {
            _profiles.Put(GameId, new GameLaunchProfile(GameId, method: method));

            Assert.Equal(GameLaunchError.InvalidProfile, (await _service.LaunchAsync(GameId, TestToken)).Error);
            Assert.Equal(GameLaunchError.InvalidProfile, _service.GetProfile(GameId).Error);
        }

        Assert.Empty(_pcsx2.Calls);
        Assert.Equal(0, _planner.Plans);
        Assert.Empty(_steam.Calls);
        Assert.Empty(_launcher.Started);
    }

    [Fact]
    public async Task AStoredPcsx2ProfileOfAWindowsGameIsNeverUsed()
    {
        _installations.Set(new GameInstallation("skul", @"C:\Games\SENTINEL Skul", GameInstallationOrigin.Manual, true, @"C:\Games\SENTINEL Skul\Skul.exe"));
        _profiles.Put("skul", new GameLaunchProfile("skul", method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator));

        Assert.Equal(GameLaunchError.InvalidProfile, (await _service.LaunchAsync("skul", TestToken)).Error);
        Assert.Equal(GameLaunchError.LaunchMethodNotSupported, _service.SaveProfile(new GameLaunchProfile("skul", method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator)));
        Assert.Empty(_pcsx2.Calls);
        Assert.Equal(0, _planner.Plans);
    }

    [Fact]
    public async Task APlannerRefusalIsReportedAndNothingIsStarted()
    {
        _pcsx2.Rejection = GameLaunchError.DiscImageInUse;

        var result = await _service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.DiscImageInUse, result.Error);
        Assert.Equal(0, _probe.Checks);
        Assert.Empty(_launcher.Started);
        Assert.Equal(GameRunState.Failed, _service.GetStatus(GameId).State);
    }

    [Fact]
    public async Task CancellationBeforeTheStartLeavesNothingRunning()
    {
        using var cancellation = new CancellationTokenSource();
        _pcsx2.OnPlan = cancellation.Cancel;

        var result = await _service.LaunchAsync(GameId, cancellation.Token);

        Assert.Equal(GameLaunchError.Cancelled, result.Error);
        Assert.Empty(_launcher.Started);
        Assert.True(_pcsx2.Created.Single().IsReleased);
        Assert.Equal(GameRunStatus.Stopped, _service.GetStatus(GameId));
    }

    [Fact]
    public void Pcsx2ProfilesAreSavedAndReadWithTheirToggles()
    {
        var profile = Pcsx2Profile(fullscreen: true, exitWithGame: false);

        Assert.Equal(GameLaunchError.None, _service.SaveProfile(profile));
        Assert.Equal(new LaunchProfileLookup(profile, GameLaunchError.None, true), _service.GetProfile(GameId));
        Assert.Equal(GameLaunchError.EmulatorNotAllowed, _service.SaveProfile(new GameLaunchProfile(GameId, method: LaunchMethod.Pcsx2, emulatorExecutablePath: @"C:\SENTINEL\cmd.exe")));
        Assert.Equal(GameLaunchError.InvalidProfile, _service.SaveProfile(new GameLaunchProfile(GameId, ["-nogui"], method: LaunchMethod.Pcsx2)));
        Assert.Equal(GameLaunchError.None, _service.ResetProfile(GameId));
        Assert.Equal(
            new LaunchProfileLookup(GameLaunchProfile.CreateDefault(GameId), GameLaunchError.None, false),
            _service.GetProfile(GameId));
    }

    // q58 L1: the disc image stays held after the start until PCSX2 exits or the hold time passes.

    [Fact]
    public async Task TheDiscImageStaysHeldAfterTheStartUntilPcsx2Exits()
    {
        _pcsx2.RetainImage = true;

        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);

        Assert.True(_pcsx2.Created.Single().IsReleased);
        var image = _pcsx2.Retained.Single();
        Assert.False(image.IsReleased);

        _launcher.Started[0].Exit(0);
        _statuses.WaitFor(status => status.State == GameRunState.Exited);
        Assert.True(image.IsReleased);
    }

    [Fact]
    public async Task TheDiscImageIsReleasedAfterTheHoldTimeWhilePcsx2StillRuns()
    {
        using var service = CreateService(_launcher, _probe, holdTime: TimeSpan.FromMilliseconds(50));
        _pcsx2.RetainImage = true;

        Assert.True((await service.LaunchAsync(GameId, TestToken)).Started);

        var image = _pcsx2.Retained.Single();
        WaitUntil(() => image.IsReleased);
        Assert.False(_launcher.Started[0].HasExited);
        Assert.Equal(GameRunState.Running, service.GetStatus(GameId).State);
    }

    [Fact]
    public async Task DisposingTheServiceReleasesTheDiscImageAndLeavesPcsx2Running()
    {
        _pcsx2.RetainImage = true;
        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);

        _service.Dispose();

        WaitUntil(() => _pcsx2.Retained.Single().IsReleased);
        Assert.False(_launcher.Started[0].HasExited);
    }

    [Fact]
    public async Task AFailedStartReleasesTheDiscImageAtOnce()
    {
        _pcsx2.RetainImage = true;
        _launcher.Failure = new GameLaunchException(GameLaunchError.AccessDenied);

        Assert.Equal(GameLaunchError.AccessDenied, (await _service.LaunchAsync(GameId, TestToken)).Error);

        Assert.True(_pcsx2.Retained.Single().IsReleased);
        Assert.True(_pcsx2.Created.Single().IsReleased);
    }

    /// <summary>
    /// q64 L-B: PCSX2 has started, then a later step of the launch fails (here releasing the
    /// plan's start-time handles). The image hold and the process handle are released at once,
    /// the launch reports a failed start, PCSX2 is not stopped, and the launch lock is free again.
    /// </summary>
    [Fact]
    public async Task AFailureAfterPcsx2HasStartedReleasesTheImageAndTheProcessHandleAtOnce()
    {
        _pcsx2.RetainImage = true;
        _pcsx2.FailStartHoldRelease = true;

        var result = await _service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.StartFailed, result.Error);
        var process = Assert.Single(_launcher.Started);
        Assert.True(process.IsDisposed);
        Assert.False(process.HasExited);
        Assert.True(_pcsx2.Retained.Single().IsReleased);
        Assert.True(_pcsx2.Created.Single().IsReleased);
        Assert.Equal(GameRunState.Failed, _service.GetStatus(GameId).State);
        Assert.Contains(_logger.Entries, entry => entry.Contains("PCSX2 is not observed", StringComparison.Ordinal));

        // Nothing was left behind: the next launch takes the lock and starts normally.
        _pcsx2.FailStartHoldRelease = false;
        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);
        Assert.False(_pcsx2.Retained[1].IsReleased);
        Assert.False(_launcher.Started[1].IsDisposed);
    }

    /// <summary>
    /// q69 L-B: PCSX2 has started, then taking the plan's retained image hold itself fails. The
    /// image hold (still in the plan) and the start-time handles are released with the plan, the
    /// process handle is released, the launch reports a failed start and the lock is free again.
    /// </summary>
    [Fact]
    public async Task AFailureWhileTakingTheImageHoldReleasesTheHoldAndTheProcessHandle()
    {
        _pcsx2.RetainImage = true;
        using var service = new GameLaunchService(_installations, _profiles, _planner, _launcher, _probe, _elevation, _time, _logger, _steam, new FakeProcessWatcher(), _pcsx2)
        {
            Pcsx2LaunchLock = _lockName,
            Pcsx2LaunchLockTimeout = TimeSpan.FromSeconds(30),
            TakeRetainedHold = _ => throw new InvalidOperationException("The test could not take the hold.")
        };

        var result = await service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.StartFailed, result.Error);
        var process = Assert.Single(_launcher.Started);
        Assert.True(process.IsDisposed);
        Assert.False(process.HasExited);
        Assert.True(_pcsx2.Retained.Single().IsReleased);
        Assert.True(_pcsx2.Created.Single().IsReleased);
        Assert.Equal(GameRunState.Failed, service.GetStatus(GameId).State);
        Assert.Contains(_logger.Entries, entry => entry.Contains("PCSX2 is not observed", StringComparison.Ordinal));

        // The lock was released: the test's other service takes it and starts normally.
        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);
        Assert.False(_pcsx2.Retained[1].IsReleased);
    }

    // q58 L2: plan, running check and start are one step across launcher instances.

    [Fact]
    public async Task TwoLaunchersStartingPcsx2AtOnceStartExactlyOne()
    {
        var shared = new SharedPcsx2();
        using var first = CreateService(shared, shared);
        using var second = CreateService(shared, shared);
        using var entered = new SemaphoreSlim(0);
        using var gate = new ManualResetEventSlim();
        shared.OnStart = BlockTheFirstStart(entered, gate);

        var firstLaunch = first.LaunchAsync(GameId, TestToken);
        Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(30), TestToken));
        var secondLaunch = second.LaunchAsync(GameId, TestToken);

        // The second launcher waits for the lock before it plans, while the first is inside the start.
        Assert.NotSame(secondLaunch, await Task.WhenAny(secondLaunch, Task.Delay(300, TestToken)));
        Assert.Single(_pcsx2.Calls);
        gate.Set();

        Assert.True((await firstLaunch).Started);
        Assert.Equal(GameLaunchError.EmulatorAlreadyRunning, (await secondLaunch).Error);
        Assert.Equal(1, shared.StartCount);
        Assert.Equal(GameRunState.Failed, second.GetStatus(GameId).State);
    }

    [Fact]
    public async Task ALauncherThatCannotTakeTheLockInTimeSaysSoAndStartsNothing()
    {
        var shared = new SharedPcsx2();
        using var first = CreateService(shared, shared);
        using var second = CreateService(shared, shared, lockTimeout: TimeSpan.FromMilliseconds(100));
        using var entered = new SemaphoreSlim(0);
        using var gate = new ManualResetEventSlim();
        shared.OnStart = BlockTheFirstStart(entered, gate);

        var firstLaunch = first.LaunchAsync(GameId, TestToken);
        Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(30), TestToken));

        var result = await second.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.EmulatorLaunchInProgress, result.Error);
        Assert.Single(_pcsx2.Calls);
        Assert.Equal(GameLaunchError.EmulatorLaunchInProgress, second.GetStatus(GameId).Error);
        gate.Set();
        Assert.True((await firstLaunch).Started);
        Assert.Equal(1, shared.StartCount);
    }

    [Fact]
    public async Task CancellingWhileWaitingForTheLockStartsNothing()
    {
        var shared = new SharedPcsx2();
        using var first = CreateService(shared, shared);
        using var second = CreateService(shared, shared);
        using var entered = new SemaphoreSlim(0);
        using var gate = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        shared.OnStart = BlockTheFirstStart(entered, gate);

        var firstLaunch = first.LaunchAsync(GameId, TestToken);
        Assert.True(await entered.WaitAsync(TimeSpan.FromSeconds(30), TestToken));
        var secondLaunch = second.LaunchAsync(GameId, cancellation.Token);
        await cancellation.CancelAsync();

        Assert.Equal(GameLaunchError.Cancelled, (await secondLaunch).Error);
        Assert.Equal(GameRunStatus.Stopped, second.GetStatus(GameId));
        gate.Set();
        Assert.True((await firstLaunch).Started);
        Assert.Equal(1, shared.StartCount);
    }

    [Fact]
    public async Task ALockAbandonedByAnEndedLauncherIsTakenOver()
    {
        Mutex? abandoned = null;
        var owner = new Thread(() =>
        {
            abandoned = new Mutex(initiallyOwned: false, _lockName);
            abandoned.WaitOne();
            // The thread ends while it owns the lock, as a launcher process that crashed mid-start.
        });
        owner.Start();
        owner.Join();

        try
        {
            Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);
            Assert.Contains(_logger.Entries, entry => entry.Contains("abandoned", StringComparison.Ordinal));

            // The lock was released after the start: a later launch takes it at once.
            _launcher.Started[0].Exit(0);
            _statuses.WaitFor(status => status.State == GameRunState.Exited);
            Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);
        }
        finally
        {
            abandoned?.Dispose();
        }
    }

    /// <summary>
    /// Holds the first start inside the launcher until <paramref name="gate"/> is set (at most the
    /// wait limit, so a failing test never hangs); later starts return at once.
    /// </summary>
    private static Action BlockTheFirstStart(SemaphoreSlim entered, ManualResetEventSlim gate)
    {
        var starts = 0;
        return () =>
        {
            if (Interlocked.Increment(ref starts) == 1)
            {
                entered.Release();
                gate.Wait(TimeSpan.FromSeconds(30));
            }
        };
    }

    private GameLaunchService CreateService(
        IGameProcessLauncher launcher,
        IRunningProcessProbe probe,
        TimeSpan? holdTime = null,
        TimeSpan? lockTimeout = null) =>
        new(_installations, _profiles, _planner, launcher, probe, _elevation, _time, _logger, _steam, new FakeProcessWatcher(), _pcsx2)
        {
            Pcsx2LaunchLock = _lockName,
            DiscImageHoldTime = holdTime ?? TimeSpan.FromSeconds(60),
            Pcsx2LaunchLockTimeout = lockTimeout ?? TimeSpan.FromSeconds(30)
        };

    private static void WaitUntil(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), "The expected condition was not reached.");
            Thread.Sleep(10);
        }
    }

    private static GameLaunchProfile Pcsx2Profile(bool fullscreen = false, bool exitWithGame = true) =>
        new(GameId, method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator, startFullscreen: fullscreen, exitWithGame: exitWithGame);

    /// <summary>
    /// One process starter and running-process probe shared by several launcher instances, as one
    /// PCSX2 on one PC: a PCSX2 counts as running once its start has returned, until it exits.
    /// </summary>
    private sealed class SharedPcsx2 : IGameProcessLauncher, IRunningProcessProbe
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<FakeGameProcess> _started = new();

        public Action? OnStart { get; set; }

        public int StartCount => _started.Count;

        public IGameProcess Start(GameLaunchPlan plan)
        {
            OnStart?.Invoke();
            var process = new FakeGameProcess(plan.Arguments);
            _started.Enqueue(process);
            return process;
        }

        public bool IsRunning(GameLaunchPlan plan) => _started.Any(process => !process.HasExited);
    }

    /// <summary>Records what it was asked and plans the given program with the launcher's own arguments.</summary>
    private sealed class FakePcsx2Planner : IPcsx2LaunchPlanner
    {
        public List<(GameInstallation Installation, GameLaunchProfile Profile)> Calls { get; } = [];

        public List<TrackedHold> Created { get; } = [];

        /// <summary>The image holds handed out as the plans' retained holds, when <see cref="RetainImage"/> is set.</summary>
        public List<TrackedHold> Retained { get; } = [];

        public bool RetainImage { get; set; }

        /// <summary>When set, releasing a plan's start-time hold throws after releasing it (q64 L-B).</summary>
        public bool FailStartHoldRelease { get; set; }

        public GameLaunchError Rejection { get; set; }

        public Action? OnPlan { get; set; }

        public GameLaunchPlan Plan(GameInstallation installation, GameLaunchProfile profile)
        {
            lock (Calls)
            {
                Calls.Add((installation, profile));
            }

            OnPlan?.Invoke();
            if (Rejection != GameLaunchError.None)
            {
                throw new GameLaunchException(Rejection);
            }

            var hold = new TrackedHold { FailOnRelease = FailStartHoldRelease };
            lock (Created)
            {
                Created.Add(hold);
            }

            TrackedHold? retained = null;
            if (RetainImage)
            {
                retained = new TrackedHold();
                lock (Retained)
                {
                    Retained.Add(retained);
                }
            }

            var emulator = profile.EmulatorExecutablePath!;
            return new GameLaunchPlan(
                emulator,
                emulator,
                Pcsx2LaunchArguments.Build(profile.StartFullscreen, profile.ExitWithGame, installation.DiscImagePath!),
                Path.GetDirectoryName(emulator)!,
                hold,
                retained);
        }
    }

    private sealed class TrackedHold : IDisposable
    {
        private int _released;

        public bool IsReleased => Volatile.Read(ref _released) != 0;

        public bool FailOnRelease { get; init; }

        public void Dispose()
        {
            Interlocked.Exchange(ref _released, 1);
            if (FailOnRelease)
            {
                throw new IOException("The test hold failed to release.");
            }
        }
    }
}
