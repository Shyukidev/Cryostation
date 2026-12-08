using Launcher.Core;
using Launcher.Core.Launching;
using Launcher.Infrastructure.Launching;

namespace Launcher.Infrastructure.Tests.Launching;

/// <summary>End-to-end launches of the harmless probe through the production service and its Windows components.</summary>
public sealed class GameLaunchServiceProcessTests : IDisposable
{
    private const string GameId = "skul";
    private const string ArgumentSentinel = "ARG-SENTINEL-41";

    private readonly ProbeGame _game = new();
    private readonly TemporaryDirectory _data = new();
    private readonly FakeInstallationService _installations = new();
    private readonly SqliteLaunchProfileRepository _profiles;
    private readonly RecordingLogger<GameLaunchService> _logger = new();
    private readonly GameLaunchService _service;
    private readonly StatusRecorder _statuses;

    public GameLaunchServiceProcessTests()
    {
        _installations.Set(_game.Installation(GameId));
        _profiles = new SqliteLaunchProfileRepository(Path.Combine(_data.Path, "launcher.db"));
        _service = new GameLaunchService(_installations, _profiles, _logger);
        _statuses = new StatusRecorder(_service, GameId);
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _service.Dispose();
        _profiles.Dispose();
        _game.Dispose();
        _data.Dispose();
        _logger.AssertNoEntryContains(
            ArgumentSentinel,
            _game.Root,
            _game.ExecutableName,
            "Bin Folder",
            "Game Root",
            _data.Path);
    }

    [Fact]
    public async Task TheGameReceivesTheConfiguredArgumentsAndWorkingDirectoryExactly()
    {
        NonElevated.Require("the launcher refuses to start games while elevated.");

        // The largest profile allowed: hostile arguments up to the limit, ending with a sentinel.
        string[] arguments =
        [
            .. WindowsGameProcessLauncherTests.HostileArguments.Take(GameLaunchProfileRules.MaxArguments - 1),
            ArgumentSentinel
        ];
        Assert.Equal(GameLaunchError.None, _service.SaveProfile(new GameLaunchProfile(GameId, arguments, _game.Root)));
        _game.Configure(exitCode: 7, waitForRelease: true);

        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);

        var result = Assert.Single(_game.WaitForResults(1));
        Assert.Equal(arguments, result.Arguments);
        Assert.Equal(_game.Root, result.WorkingDirectory, ignoreCase: true);
        Assert.Equal(_game.ExecutablePath, result.ProcessPath, ignoreCase: true);
        Assert.Equal((GameRunState.Running, 1), (_service.GetStatus(GameId).State, _service.GetStatus(GameId).RunningInstances));

        _game.Release();
        Assert.Equal(7, _statuses.WaitFor(status => status.State == GameRunState.Exited).ExitCode);
    }

    [Fact]
    public async Task TheExecutableFolderIsTheDefaultWorkingDirectory()
    {
        NonElevated.Require("the launcher refuses to start games while elevated.");

        _game.Configure();
        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);

        Assert.Equal(_game.ExecutableDirectory, Assert.Single(_game.WaitForResults(1)).WorkingDirectory, ignoreCase: true);
        Assert.Empty(_game.WaitForResults(1)[0].Arguments);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    [InlineData(3, 1500)]
    public async Task ImmediateAndDelayedExitsAreReported(int exitCode, int delayMilliseconds)
    {
        NonElevated.Require("the launcher refuses to start games while elevated.");

        _game.Configure(exitCode, delayMilliseconds);
        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);

        var exited = _statuses.WaitFor(status => status.State == GameRunState.Exited);
        Assert.Equal(exitCode, exited.ExitCode);
        Assert.True(exited.ExitedQuickly);
        Assert.Equal(0, exited.RunningInstances);
        Assert.DoesNotContain(GameRunState.Failed, _statuses.States);
    }

    [Fact]
    public async Task OneHundredConcurrentLaunchAttemptsStartExactlyOneProcess()
    {
        NonElevated.Require("the launcher refuses to start games while elevated.");

        _game.Configure(waitForRelease: true);

        var attempts = Enumerable.Range(0, 100).Select(_ => Task.Run(() => _service.LaunchAsync(GameId), TestToken)).ToArray();
        var results = await Task.WhenAll(attempts);

        Assert.Single(results, result => result.Started);
        Assert.All(
            results.Where(result => !result.Started),
            result => Assert.Contains(result.Error, new[] { GameLaunchError.LaunchInProgress, GameLaunchError.AlreadyRunning }));
        Assert.Single(_game.WaitForResults(1));
        await Task.Delay(1000, TestToken);
        Assert.Equal(1, _game.CountResults());
        Assert.Single(_game.LiveProcessIds());

        Assert.Equal(GameLaunchError.AlreadyRunning, (await _service.LaunchAsync(GameId, TestToken)).Error);
        Assert.Single(_game.LiveProcessIds());
        Assert.Equal(1, _service.GetStatus(GameId).RunningInstances);
    }

    [Fact]
    public async Task AGameStartedOutsideTheLauncherIsNotStartedAgainUnlessMultipleInstancesAreAllowed()
    {
        NonElevated.Require("the launcher refuses to start games while elevated.");

        _game.Configure(waitForRelease: true);
        using var external = _game.StartExternally();
        _game.WaitForResults(1);

        Assert.Equal(GameLaunchError.AlreadyRunning, (await _service.LaunchAsync(GameId, TestToken)).Error);
        Assert.Equal(GameRunStatus.Stopped, _service.GetStatus(GameId));
        await Task.Delay(500, TestToken);
        Assert.Equal(1, _game.CountResults());

        Assert.Equal(GameLaunchError.None, _service.SaveProfile(new GameLaunchProfile(GameId, allowMultipleInstances: true)));
        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);
        Assert.Equal(2, _game.WaitForResults(2).Count);
        Assert.Equal(2, _game.LiveProcessIds().Count);
        Assert.Equal(1, _service.GetStatus(GameId).RunningInstances);
    }

    [Fact]
    public async Task CancellingAfterCreationAndDisposingTheServiceLeaveTheGameRunning()
    {
        NonElevated.Require("the launcher refuses to start games while elevated.");

        _game.Configure(exitCode: 5, waitForRelease: true);
        using var cancellation = new CancellationTokenSource();

        Assert.True((await _service.LaunchAsync(GameId, cancellation.Token)).Started);
        await cancellation.CancelAsync();
        using var game = System.Diagnostics.Process.GetProcessById(Assert.Single(_game.WaitForResults(1)).ProcessId);
        _service.Dispose();
        await Task.Delay(1000, TestToken);

        Assert.False(game.HasExited);
        Assert.Equal(GameRunState.Running, _service.GetStatus(GameId).State);

        _game.Release();
        await game.WaitForExitAsync(TestToken).WaitAsync(TimeSpan.FromSeconds(30), TestToken);
        Assert.Equal(5, game.ExitCode);
        await Task.Delay(200, TestToken);
        Assert.DoesNotContain(GameRunState.Exited, _statuses.States);
    }

    [Fact]
    public async Task MissingReplacedAndUnsupportedExecutablesAreRejected()
    {
        NonElevated.Require("the launcher refuses to start games while elevated.");

        File.Delete(_game.ExecutablePath);
        Assert.Equal(GameLaunchError.ExecutableNotFound, (await _service.LaunchAsync(GameId, TestToken)).Error);

        File.WriteAllText(_game.ExecutablePath, "not a program");
        Assert.Equal(GameLaunchError.BadExecutableFormat, (await _service.LaunchAsync(GameId, TestToken)).Error);

        var script = Path.Combine(_game.ExecutableDirectory, "Start.cmd");
        File.WriteAllText(script, "@echo " + ArgumentSentinel);
        _installations.Set(new GameInstallation(GameId, _game.Root, GameInstallationOrigin.Manual, true, script));
        Assert.Equal(GameLaunchError.UnsupportedExecutableType, (await _service.LaunchAsync(GameId, TestToken)).Error);

        var outside = _game.CopyProbe(_game.Outside, "Outside.exe");
        _installations.Set(new GameInstallation(GameId, _game.Root, GameInstallationOrigin.Manual, true, outside));
        Assert.Equal(GameLaunchError.ExecutableOutsideGameRoot, (await _service.LaunchAsync(GameId, TestToken)).Error);

        Assert.Equal(GameRunState.Failed, _service.GetStatus(GameId).State);
        Assert.Equal(0, _game.CountResults());
        Assert.Equal(0, _game.CountResults(_game.Outside));
    }

    [Fact]
    public async Task InvalidWorkingDirectoriesAreRejected()
    {
        NonElevated.Require("the launcher refuses to start games while elevated.");

        var missing = Path.Combine(_game.Root, "Missing Folder");
        Assert.Equal(GameLaunchError.None, _service.SaveProfile(new GameLaunchProfile(GameId, workingDirectory: missing)));
        Assert.Equal(GameLaunchError.WorkingDirectoryNotFound, (await _service.LaunchAsync(GameId, TestToken)).Error);

        Assert.Equal(
            GameLaunchError.WorkingDirectoryOutsideGameRoot,
            _service.SaveProfile(new GameLaunchProfile(GameId, workingDirectory: _game.Outside)));
        Assert.Equal(GameLaunchError.WorkingDirectoryNotFound, (await _service.LaunchAsync(GameId, TestToken)).Error);
        Assert.Equal(0, _game.CountResults());
    }
}
