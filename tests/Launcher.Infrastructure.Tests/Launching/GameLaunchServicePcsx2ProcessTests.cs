using Launcher.Core;
using Launcher.Core.Launching;
using Launcher.Infrastructure.Launching;

namespace Launcher.Infrastructure.Tests.Launching;

/// <summary>
/// ADR 0014 end to end through the production service and its Windows components: the harmless
/// test probe, copied as <c>pcsx2-qt.exe</c> into a temporary folder, records the exact arguments
/// it receives. The disc image is a few bytes the test writes. No real PCSX2 is started, no real
/// image is opened and no PCSX2 profile is read.
/// </summary>
public sealed class GameLaunchServicePcsx2ProcessTests : IDisposable
{
    private const string GameId = "shadow-tower-abyss";

    private readonly ProbeGame _pcsx2 = new("pcsx2-qt.exe");
    private readonly TemporaryDirectory _images = new();
    private readonly TemporaryDirectory _data = new();
    private readonly FakeInstallationService _installations = new();
    private readonly SqliteLaunchProfileRepository _profiles;
    private readonly RecordingLogger<GameLaunchService> _logger = new();

    /// <summary>A launch lock of this test only, so parallel tests never wait for each other.</summary>
    private readonly string _lockName = @"Local\Cryostation.Tests.Pcsx2Launch." + Guid.NewGuid().ToString("N");
    private readonly GameLaunchService _service;
    private readonly StatusRecorder _statuses;
    private readonly string _image;

    public GameLaunchServicePcsx2ProcessTests()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_images.Path, "PS2 [EN] ü")).FullName;
        _image = Path.Combine(folder, "Shadow Tower Abyss (Translated) [v1.1] ✓.chd");
        File.WriteAllBytes(_image, [0x43, 0x48, 0x44, 0x00]);
        _installations.Set(new GameInstallation(GameId, folder, GameInstallationOrigin.Manual, true, discImagePath: _image));
        _profiles = new SqliteLaunchProfileRepository(Path.Combine(_data.Path, "launcher.db"));
        _service = new GameLaunchService(_installations, _profiles, _logger) { Pcsx2LaunchLock = _lockName };
        _statuses = new StatusRecorder(_service, GameId);
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _service.Dispose();
        _profiles.Dispose();
        _pcsx2.Dispose();
        _images.Dispose();
        _data.Dispose();
        _logger.AssertNoEntryContains(
            _image,
            Path.GetFileName(_image),
            "Shadow Tower Abyss (",
            _pcsx2.ExecutablePath,
            "pcsx2-qt",
            "PS2 [EN]",
            "Bin Folder",
            "-batch",
            "-fullscreen",
            _images.Path,
            _data.Path);
    }

    [Theory]
    [InlineData(false, true, new[] { "-batch", "--" })]
    [InlineData(true, true, new[] { "-fullscreen", "-batch", "--" })]
    [InlineData(true, false, new[] { "-fullscreen", "--" })]
    [InlineData(false, false, new[] { "--" })]
    public async Task Pcsx2ReceivesExactlyTheTogglesTheEndOfOptionsAndTheImage(bool fullscreen, bool exitWithGame, string[] options)
    {
        NonElevated.Require("the launcher refuses to start games while elevated.");

        Assert.Equal(GameLaunchError.None, _service.SaveProfile(Profile(fullscreen, exitWithGame)));
        _pcsx2.Configure(exitCode: 3, waitForRelease: true);

        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);

        var result = Assert.Single(_pcsx2.WaitForResults(1));
        Assert.Equal(options.Length + 1, result.Arguments.Count);
        Assert.Equal(options, result.Arguments.Take(options.Length));
        Assert.Equal(_image, result.Arguments[^1], ignoreCase: true);
        Assert.Equal(_pcsx2.ExecutablePath, result.ProcessPath, ignoreCase: true);
        Assert.Equal(_pcsx2.ExecutableDirectory, result.WorkingDirectory, ignoreCase: true);
        Assert.Equal(GameRunState.Running, _service.GetStatus(GameId).State);

        _pcsx2.Release();
        var exited = _statuses.WaitFor(status => status.State == GameRunState.Exited);
        Assert.Equal(3, exited.ExitCode);
        Assert.True(exited.ExitedQuickly);
        // The image was never changed.
        Assert.Equal([0x43, 0x48, 0x44, 0x00], File.ReadAllBytes(_image));
    }

    [Fact]
    public async Task APcsx2StartedOutsideTheLauncherBlocksTheLaunch()
    {
        NonElevated.Require("the launcher refuses to start games while elevated.");

        Assert.Equal(GameLaunchError.None, _service.SaveProfile(Profile()));
        _pcsx2.Configure(waitForRelease: true);
        using var external = _pcsx2.StartExternally();
        _pcsx2.WaitForResults(1);

        var result = await _service.LaunchAsync(GameId, TestToken);

        Assert.Equal(GameLaunchError.EmulatorAlreadyRunning, result.Error);
        Assert.Equal(1, _pcsx2.CountResults());
        Assert.Equal(GameRunState.Failed, _service.GetStatus(GameId).State);

        _pcsx2.Release();
        Assert.True(external.WaitForExit(TimeSpan.FromSeconds(30)));
        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);
        _statuses.WaitFor(status => status.State == GameRunState.Exited);
        Assert.Equal(2, _pcsx2.CountResults());
    }

    [Fact]
    public async Task WithoutAChosenProgramOrWithAnEmptyImageNothingIsStarted()
    {
        NonElevated.Require("the launcher refuses to start games while elevated.");

        Assert.Equal(GameLaunchError.EmulatorNotConfigured, (await _service.LaunchAsync(GameId, TestToken)).Error);

        Assert.Equal(GameLaunchError.None, _service.SaveProfile(Profile()));
        File.WriteAllBytes(_image, []);
        Assert.Equal(GameLaunchError.DiscImageNotAllowed, (await _service.LaunchAsync(GameId, TestToken)).Error);

        Assert.Equal(0, _pcsx2.CountResults());
    }

    /// <summary>
    /// q58 L1: the image stays held (read access, read sharing) after PCSX2 has started, so it cannot
    /// be moved, deleted or written before PCSX2 has opened it; it can still be read, as PCSX2 does.
    /// Once PCSX2 exits, it is free again.
    /// </summary>
    [Fact]
    public async Task TheImageCannotBeReplacedWhilePcsx2RunsAndIsFreeOnceItExits()
    {
        NonElevated.Require("the launcher refuses to start games while elevated.");

        Assert.Equal(GameLaunchError.None, _service.SaveProfile(Profile()));
        _pcsx2.Configure(waitForRelease: true);
        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);
        _pcsx2.WaitForResults(1);
        var moved = _image + ".moved";

        AssertSharingViolation(() => File.Move(_image, moved));
        AssertSharingViolation(() => File.Delete(_image));
        AssertSharingViolation(() => File.WriteAllBytes(_image, [0x00]));
        Assert.Equal([0x43, 0x48, 0x44, 0x00], File.ReadAllBytes(_image));

        _pcsx2.Release();
        _statuses.WaitFor(status => status.State == GameRunState.Exited);
        File.Move(_image, moved);
        File.Move(moved, _image);
        Assert.Equal([0x43, 0x48, 0x44, 0x00], File.ReadAllBytes(_image));
    }

    /// <summary>
    /// q64 T1: while the image is held, its folder cannot be renamed or moved either, so the path
    /// PCSX2 was given cannot be redirected by moving the folder and putting another one in its
    /// place. Once PCSX2 exits and the hold is released, the folder can be moved again.
    /// </summary>
    [Fact]
    public async Task TheImagesFolderCannotBeMovedWhileTheImageIsHeld()
    {
        NonElevated.Require("the launcher refuses to start games while elevated.");

        Assert.Equal(GameLaunchError.None, _service.SaveProfile(Profile()));
        _pcsx2.Configure(waitForRelease: true);
        Assert.True((await _service.LaunchAsync(GameId, TestToken)).Started);
        _pcsx2.WaitForResults(1);
        var folder = Path.GetDirectoryName(_image)!;
        var movedFolder = folder + " moved";

        var refused = Record.Exception(() => Directory.Move(folder, movedFolder));
        Assert.True(refused is IOException or UnauthorizedAccessException, $"Moving the folder was not refused: {refused?.GetType().Name ?? "no exception"}");
        Assert.True(Directory.Exists(folder));
        Assert.False(Directory.Exists(movedFolder));

        _pcsx2.Release();
        _statuses.WaitFor(status => status.State == GameRunState.Exited);
        Directory.Move(folder, movedFolder);
        Directory.Move(movedFolder, folder);
        Assert.Equal([0x43, 0x48, 0x44, 0x00], File.ReadAllBytes(_image));
    }

    [Fact]
    public async Task TheImageIsReleasedAfterTheHoldTimeWhilePcsx2StillRuns()
    {
        NonElevated.Require("the launcher refuses to start games while elevated.");

        using var service = new GameLaunchService(_installations, _profiles, _logger)
        {
            Pcsx2LaunchLock = _lockName,
            DiscImageHoldTime = TimeSpan.FromMilliseconds(300)
        };
        Assert.Equal(GameLaunchError.None, service.SaveProfile(Profile()));
        _pcsx2.Configure(waitForRelease: true);
        Assert.True((await service.LaunchAsync(GameId, TestToken)).Started);
        _pcsx2.WaitForResults(1);
        var moved = _image + ".moved";

        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                File.Move(_image, moved);
                break;
            }
            catch (IOException) when (watch.Elapsed < TimeSpan.FromSeconds(30))
            {
                Thread.Sleep(25);
            }
        }

        Assert.NotEmpty(_pcsx2.LiveProcessIds());
        File.Move(moved, _image);
        _pcsx2.Release();
    }

    private static void AssertSharingViolation(Action action)
    {
        var exception = Assert.ThrowsAny<IOException>(action);
        Assert.Equal(32, exception.HResult & 0xFFFF); // ERROR_SHARING_VIOLATION
    }

    private GameLaunchProfile Profile(bool fullscreen = false, bool exitWithGame = true) =>
        new(GameId, method: LaunchMethod.Pcsx2, emulatorExecutablePath: _pcsx2.ExecutablePath, startFullscreen: fullscreen, exitWithGame: exitWithGame);
}
