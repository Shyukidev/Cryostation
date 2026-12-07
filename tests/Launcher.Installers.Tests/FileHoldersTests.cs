using System.Globalization;

namespace Launcher.Installers.Tests;

/// <summary>The crash-test diagnostic must name a real holder and see it go away after termination.</summary>
public sealed class FileHoldersTests : IDisposable
{
    private readonly InstallerHarness harness = new();

    public void Dispose() => harness.Dispose();

    [Fact]
    public async Task ABlockedCrashHostIsNamedAsTheHolderUntilItIsTerminated()
    {
        var package = harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1());
        var running = await CrashHost.StartBlockedAsync(CrashHost.Install(harness, package), "Staged", "BLOCKED Staged -1");
        var processId = running.Id;
        IReadOnlyList<string> held;
        Xunit.Sdk.FailException timedOut;
        try
        {
            held = FileHolders.HeldByOtherProcesses([harness.Workspace]);
            timedOut = await Assert.ThrowsAsync<Xunit.Sdk.FailException>(() => FileHolders.WaitUntilReleasedAsync(
                [harness.Workspace], TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken));
        }
        finally
        {
            await CrashHost.KillAsync(running);
        }

        var holder = $"Launcher.Installers.CrashHost (PID {processId.ToString(CultureInfo.InvariantCulture)})";
        Assert.Contains(held, entry => entry.Contains(".lock held by ", StringComparison.Ordinal) && entry.Contains(holder, StringComparison.Ordinal));
        Assert.Contains(holder, timedOut.Message, StringComparison.Ordinal);

        await FileHolders.WaitUntilReleasedAsync([harness.Workspace, harness.GameRoot], TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }
}
