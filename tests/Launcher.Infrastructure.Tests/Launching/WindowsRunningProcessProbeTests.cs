using Launcher.Core.Launching;
using Launcher.Infrastructure.Launching;

namespace Launcher.Infrastructure.Tests.Launching;

public sealed class WindowsRunningProcessProbeTests : IDisposable
{
    private readonly ProbeGame _game = new();
    private readonly WindowsRunningProcessProbe _probe = new();

    public void Dispose() => _game.Dispose();

    [Fact]
    public void TheIdentityFallbackReadsOnlyCanonicalPathsOnFixedDrives()
    {
        using var plan = PlanFor(_game.ExecutablePath);
        var hardLink = Path.Combine(_game.ExecutableDirectory, "alias.exe");
        Assert.True(FileSystemLinks.TryCreateHardLink(hardLink, _game.ExecutablePath), "A hard link could not be created here.");

        // The same file under another canonical local name is found by its identity.
        Assert.True(WindowsRunningProcessProbe.MatchesImage(_game.ExecutablePath, plan));
        Assert.True(WindowsRunningProcessProbe.MatchesImage(hardLink, plan));

        // The same file through a device or UNC form is never opened for its identity.
        Assert.False(WindowsRunningProcessProbe.MatchesImage(@"\\?\" + hardLink, plan));
        Assert.False(WindowsRunningProcessProbe.MatchesImage(@"\\localhost\" + hardLink[0] + "$" + hardLink[2..], plan));
        Assert.False(WindowsRunningProcessProbe.MatchesImage(null, plan));
        Assert.False(WindowsRunningProcessProbe.IsLocalFixedPath(@"\\server\share\game.exe"));
        Assert.True(WindowsRunningProcessProbe.IsLocalFixedPath(_game.ExecutablePath));
    }

    [Fact]
    public void NothingIsRunningUntilTheGameStarts()
    {
        using var plan = PlanFor(_game.ExecutablePath);
        Assert.False(_probe.IsRunning(plan));
    }

    [Fact]
    public void AGameStartedOutsideTheLauncherIsDetectedUntilItExits()
    {
        _game.Configure(waitForRelease: true);
        using var plan = PlanFor(_game.ExecutablePath);
        using var external = _game.StartExternally();
        _game.WaitForResults(1);

        Assert.True(_probe.IsRunning(plan));

        _game.Release();
        Assert.True(external.WaitForExit(TimeSpan.FromSeconds(30)));
        Assert.False(_probe.IsRunning(plan));
    }

    [Fact]
    public void AnotherProgramWithTheSameNameIsNotMistakenForTheGame()
    {
        var decoyDirectory = Path.Combine(_game.Outside, "Decoy");
        var decoy = _game.CopyProbe(decoyDirectory, _game.ExecutableName);
        _game.Configure(waitForRelease: true, directory: decoyDirectory);
        using var running = _game.StartExternally(decoy);
        _game.WaitForResults(1, decoyDirectory);

        using var plan = PlanFor(_game.ExecutablePath);
        Assert.False(_probe.IsRunning(plan));
    }

    [Fact]
    public void TheSameFileStartedThroughAHardLinkIsDetectedByIdentity()
    {
        var aliasDirectory = Path.Combine(_game.Outside, "Alias");
        _game.CopyProbe(aliasDirectory, "Unused.exe");
        var alias = Path.Combine(aliasDirectory, _game.ExecutableName);
        Assert.True(FileSystemLinks.TryCreateHardLink(alias, _game.ExecutablePath));
        _game.Configure(waitForRelease: true, directory: aliasDirectory);
        using var running = _game.StartExternally(alias);
        _game.WaitForResults(1, aliasDirectory);

        using var plan = PlanFor(_game.ExecutablePath);
        Assert.True(_probe.IsRunning(plan));
    }

    private GameLaunchPlan PlanFor(string executable) => new(executable, executable, [], _game.ExecutableDirectory);
}
