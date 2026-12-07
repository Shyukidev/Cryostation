using Launcher.Core.Launching;
using Launcher.Infrastructure.Launching;

namespace Launcher.Infrastructure.Tests.Launching;

/// <summary>
/// The process watch of ADR 0012 against the harmless test probe, started outside the launcher as
/// Steam would start a game. The watch only queries and waits; the probe ends by its release file.
/// </summary>
public sealed class WindowsGameProcessWatcherTests : IDisposable
{
    private readonly ProbeGame _game = new();

    public void Dispose() => _game.Dispose();

    private GameLaunchPlan Plan() => new(_game.ExecutablePath, _game.ExecutablePath, [], _game.ExecutableDirectory);

    [Fact]
    public void NothingIsFoundWhileTheGameIsNotRunning()
    {
        var watcher = new WindowsGameProcessWatcher();
        using var before = watcher.SnapshotRunning(Plan());

        Assert.Null(watcher.TryAttach(Plan(), before));
    }

    [Fact]
    public void AnInstanceThatRanBeforeTheSnapshotIsNeverAttachedButALaterOneIs()
    {
        _game.Configure(waitForRelease: true);
        using var earlier = _game.StartExternally();
        _game.WaitForResults(1);
        var watcher = new WindowsGameProcessWatcher();
        using var before = watcher.SnapshotRunning(Plan());

        Assert.Null(watcher.TryAttach(Plan(), before));

        using var later = _game.StartExternally();
        _game.WaitForResults(2);
        using var watched = watcher.TryAttach(Plan(), before);

        Assert.NotNull(watched);
        Assert.False(watched.HasExited);
        // With both noted, neither is new.
        using var both = watcher.SnapshotRunning(Plan());
        Assert.Null(watcher.TryAttach(Plan(), both));
    }

    [Fact]
    public void ASnapshotFromAnotherSourceIsRefused()
    {
        Assert.Throws<ArgumentException>(() => new WindowsGameProcessWatcher().TryAttach(Plan(), new MemoryStream()));
    }

    [Fact]
    public async Task AGameStartedByAnotherProgramIsFoundAndObservedUntilItEnds()
    {
        var watcher = new WindowsGameProcessWatcher();
        using var before = watcher.SnapshotRunning(Plan());
        _game.Configure(waitForRelease: true);
        using var external = _game.StartExternally();
        _game.WaitForResults(1);

        using var watched = watcher.TryAttach(Plan(), before);

        Assert.NotNull(watched);
        Assert.False(watched.HasExited);
        var exit = watched.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.False(exit.IsCompleted);

        _game.Release();
        var code = await exit.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        // The exit code of a process the launcher did not start is not read.
        Assert.Null(code);
        Assert.True(watched.HasExited);
        Assert.True(external.HasExited);
    }

    [Fact]
    public async Task DisposingTheWatchLeavesTheGameRunning()
    {
        var watcher = new WindowsGameProcessWatcher();
        using var before = watcher.SnapshotRunning(Plan());
        _game.Configure(waitForRelease: true);
        using var external = _game.StartExternally();
        _game.WaitForResults(1);

        var watched = watcher.TryAttach(Plan(), before);
        Assert.NotNull(watched);
        using var cancellation = new CancellationTokenSource();
        var exit = watched.WaitForExitAsync(cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exit);
        watched.Dispose();

        Assert.False(external.HasExited);
        Assert.Single(_game.LiveProcessIds());
    }
}
