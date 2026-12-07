using System.Diagnostics;
using System.Globalization;
using Launcher.Core.Installations;

namespace Launcher.Installers.Tests;

/// <summary>Runs the installer in a separate test-only process that can be terminated at a checkpoint.</summary>
internal static class CrashHost
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    // After termination no other process may still hold the crash host's files; see FileHolders.
    private static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(10);

    private static string Executable => Path.Combine(AppContext.BaseDirectory, "Launcher.Installers.CrashHost.exe");

    public static List<string> Install(InstallerHarness harness, TestPackage package, string? gameRoot = null) =>
    [
        "install", "--workspace", harness.Workspace, "--game", InstallerHarness.GameId, "--root", gameRoot ?? harness.GameRoot,
        "--package", package.Path, "--mod", package.ModId, "--version", package.Version,
        "--sha256", package.Sha256, "--size", package.Size.ToString(CultureInfo.InvariantCulture)
    ];

    public static List<string> Uninstall(InstallerHarness harness) =>
        ["uninstall", "--workspace", harness.Workspace, "--game", InstallerHarness.GameId, "--root", harness.GameRoot, "--mod", InstallerHarness.ModId];

    public static List<string> LoaderInstall(
        string workspace,
        string gameRoot,
        string packagePath,
        BepInExLoaderPackagePolicy policy) =>
    [
        "loader-install",
        "--workspace", workspace,
        "--game", InstallerHarness.GameId,
        "--root", gameRoot,
        "--package", packagePath,
        "--version", policy.Version,
        "--sha256", policy.PackageSha256,
        "--size", policy.PackageSizeBytes.ToString(CultureInfo.InvariantCulture),
        "--entries", string.Join('|', policy.ArchiveEntries),
        "--installed-files", string.Join('|', policy.InstalledFiles)
    ];

    public static List<string> LoaderUninstall(
        string workspace,
        string gameRoot,
        BepInExLoaderPackagePolicy policy) =>
    [
        "loader-uninstall",
        "--workspace", workspace,
        "--game", InstallerHarness.GameId,
        "--root", gameRoot,
        "--version", policy.Version,
        "--sha256", policy.PackageSha256,
        "--size", policy.PackageSizeBytes.ToString(CultureInfo.InvariantCulture),
        "--entries", string.Join('|', policy.ArchiveEntries),
        "--installed-files", string.Join('|', policy.InstalledFiles)
    ];

    public static List<string> Recover(InstallerHarness harness, string? gameRoot = null) =>
        ["recover", "--workspace", harness.Workspace, "--game", InstallerHarness.GameId, "--root", gameRoot ?? harness.GameRoot];

    /// <summary>Holds an uncommitted, spilled SQLite write transaction on a store's database until killed.</summary>
    public static List<string> HoldSqliteWrite(string storeDirectory, string databasePath, string kind, string? tearHeader = null) =>
        tearHeader is null
            ? ["hold-sqlite-write", "--workspace", storeDirectory, "--database", databasePath, "--kind", kind]
            : ["hold-sqlite-write", "--workspace", storeDirectory, "--database", databasePath, "--kind", kind, "--tear-header", tearHeader];

    /// <summary>Runs to completion and returns the reported outcome.</summary>
    public static async Task<InstallationOutcome> RunAsync(IEnumerable<string> arguments)
    {
        using var process = Start(arguments);
        using var timeout = Deadline();
        var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = await process.StandardError.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        Assert.True(process.ExitCode == 0, $"The crash host failed with exit code {process.ExitCode}.\n{output}\n{error}");
        var result = output.Split('\n').Select(line => line.Trim()).Single(line => line.StartsWith("RESULT ", StringComparison.Ordinal));
        return Enum.Parse<InstallationOutcome>(result["RESULT ".Length..]);
    }

    /// <summary>Waits until the process blocks at the expected checkpoint, then terminates it.</summary>
    public static async Task KillAtAsync(IEnumerable<string> arguments, string block, string expected)
    {
        List<string> list = [.. arguments];
        using var process = Start([.. list, "--block", block]);
        try
        {
            using var timeout = Deadline();
            var lines = new List<string>();
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                lines.Add(line);
                if (line.StartsWith("BLOCKED ", StringComparison.Ordinal))
                {
                    Assert.True(Matches(line, expected), $"Expected {expected} but the crash host printed {line}.");
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(timeout.Token);
                    Assert.NotEqual(0, process.ExitCode);
                    await Task.Delay(TimeSpan.FromMilliseconds(250), timeout.Token);
                    await FileHolders.WaitUntilReleasedAsync(Roots(list), ReleaseTimeout, timeout.Token);
                    return;
                }
            }

            var error = await process.StandardError.ReadToEndAsync(timeout.Token);
            Assert.Fail($"The crash host ended before {expected}.\n{string.Join('\n', lines)}\n{error}");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
            }
        }
    }

    /// <summary>Starts a process that blocks at a checkpoint and leaves it running until disposed.</summary>
    public static async Task<Process> StartBlockedAsync(IEnumerable<string> arguments, string block, string expected)
    {
        var process = Start([.. arguments, "--block", block]);
        using var timeout = Deadline();
        var line = await process.StandardOutput.ReadLineAsync(timeout.Token);
        if (line is null || !Matches(line, expected))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            process.Dispose();
            Assert.Fail($"Expected {expected} but the crash host printed {line ?? "nothing"}.");
        }

        return process;
    }

    public static async Task KillAsync(Process process)
    {
        process.Kill(entireProcessTree: true);
        using var timeout = Deadline();
        await process.WaitForExitAsync(timeout.Token);
        process.Dispose();
    }

    public static string Spec(InstallationCheckpoint point) => $"{point.Kind}:{point.Sequence.ToString(CultureInfo.InvariantCulture)}";

    public static string Blocked(InstallationCheckpoint point) =>
        $"BLOCKED {point.Kind} {point.Sequence.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The workspace and game directories named in a crash host command line.</summary>
    private static List<string> Roots(List<string> arguments)
    {
        var roots = new List<string>();
        for (var index = 0; index + 1 < arguments.Count; index++)
        {
            if (arguments[index] is "--workspace" or "--root")
            {
                roots.Add(arguments[index + 1]);
            }
        }

        return roots;
    }

    /// <summary>An exact block line, or a checkpoint kind alone that matches any sequence.</summary>
    private static bool Matches(string line, string expected) =>
        line == expected || line.StartsWith(expected + " ", StringComparison.Ordinal);

    private static Process Start(IEnumerable<string> arguments)
    {
        Assert.True(File.Exists(Executable), "The crash host was not copied to the test output.");
        var start = new ProcessStartInfo(Executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        return Process.Start(start) ?? throw new InvalidOperationException("The crash host did not start.");
    }

    private static CancellationTokenSource Deadline()
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        source.CancelAfter(Timeout);
        return source;
    }
}

/// <summary>
/// Terminates a real installer process at every transaction boundary and recovers in a new
/// process. Before commit, recovery must restore the exact previous tree, identities, and
/// database state; from commit on, it must finish the committed change.
/// </summary>
public sealed class BepInExInstallerCrashTests
{
    private static readonly InstallationCheckpointKind[] Boundaries =
    [
        InstallationCheckpointKind.Staged,
        InstallationCheckpointKind.OperationStarted,
        InstallationCheckpointKind.DirectoryStagedBeforeIdentity,
        InstallationCheckpointKind.DirectoryMovedBeforeReopen,
        InstallationCheckpointKind.OperationApplied,
        InstallationCheckpointKind.OperationRecorded,
        InstallationCheckpointKind.BeforeCommit,
        InstallationCheckpointKind.Committed
    ];

    private static TestPackage? PackageFor(InstallerHarness harness, Scenario scenario) => scenario switch
    {
        Scenario.Install => harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1()),
        Scenario.Update => harness.Package("2.0.0", BepInExInstallerLifecycleTests.Version2()),
        _ => null
    };

    private static List<string> Arguments(InstallerHarness harness, TestPackage? package) =>
        package is null ? CrashHost.Uninstall(harness) : CrashHost.Install(harness, package);

    private static SortedDictionary<string, (string Kind, string? Sha256)> Content(SortedDictionary<string, EntrySnapshot> tree) =>
        new(tree.ToDictionary(entry => entry.Key, entry => (entry.Value.Kind, entry.Value.Sha256)), StringComparer.Ordinal);

    private static void AssertOwnershipMatchesTree(InstallerHarness harness)
    {
        var tree = harness.SnapshotGame();
        foreach (var file in harness.Store.LoadTarget(harness.TargetId).Files)
        {
            var entry = tree["BepInEx/plugins/" + file.Path];
            Assert.Equal(file.ObjectId, entry.Id);
            Assert.Equal(file.Sha256, entry.Sha256);
        }
    }

    // Install and Update are the slowest rows of the suite (one killed and one recovering process
    // per boundary). They carry Category=Slow so the routine run (--filter "Category!=Slow") skips
    // them; the full suite and CI still run all three. Uninstall stays untagged so a real
    // process-kill recovery runs in every routine run.
    [Theory]
    [InlineData(Scenario.Install, Traits = new[] { "Category", "Slow" })]
    [InlineData(Scenario.Update, Traits = new[] { "Category", "Slow" })]
    [InlineData(Scenario.Uninstall)]
    public async Task KillAtEveryBoundary_IsRecoveredByANewProcess(Scenario scenario)
    {
        List<InstallationCheckpoint> points;
        SortedDictionary<string, (string Kind, string? Sha256)> completed;
        List<string> completedMods;
        using (var probe = new InstallerHarness())
        {
            BepInExInstallerTransactionTests.Prepare(probe, scenario);
            var recorder = new RecordingObserver();
            Assert.True(BepInExInstallerTransactionTests.Run(probe, scenario, recorder).Succeeded);
            points = recorder.Seen.Where(point => Boundaries.Contains(point.Kind)).ToList();
            completed = Content(probe.SnapshotGame());
            completedMods = probe.Store.LoadTarget(probe.TargetId).Mods.Select(mod => $"{mod.ModId} {mod.Version}").ToList();
        }

        Assert.Contains(points, point => point.Kind == InstallationCheckpointKind.Committed);
        Assert.Equal(
            scenario != Scenario.Uninstall,
            points.Any(point => point.Kind == InstallationCheckpointKind.DirectoryMovedBeforeReopen));
        foreach (var point in points)
        {
            using var harness = new InstallerHarness();
            BepInExInstallerTransactionTests.Prepare(harness, scenario);
            var before = BepInExInstallerTransactionTests.Capture(harness);
            var package = PackageFor(harness, scenario);
            try
            {
                await CrashHost.KillAtAsync(Arguments(harness, package), CrashHost.Spec(point), CrashHost.Blocked(point));
                var interrupted = Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));

                Assert.Equal(InstallationOutcome.Succeeded, await CrashHost.RunAsync(CrashHost.Recover(harness)));

                if (point.Kind == InstallationCheckpointKind.Committed)
                {
                    Assert.Equal(completed, Content(harness.SnapshotGame()));
                    Assert.Equal(completedMods, harness.Store.LoadTarget(harness.TargetId).Mods.Select(mod => $"{mod.ModId} {mod.Version}"));
                    harness.AssertWorkspaceClean();
                }
                else
                {
                    if (point.Kind == InstallationCheckpointKind.DirectoryStagedBeforeIdentity)
                    {
                        Assert.Equal(before.Tree, harness.SnapshotGame());
                        var state = harness.Store.LoadTarget(harness.TargetId);
                        Assert.Equal(before.State.Mods, state.Mods);
                        Assert.Equal(before.State.Files, state.Files);
                        Assert.Equal(before.State.Directories, state.Directories);
                        var operation = Assert.Single(interrupted.Operations,
                            item => item.Sequence == point.Sequence && item.Kind == InstallationOperationKind.CreateDirectory);
                        Assert.Null(operation.ObjectId);
                        Assert.True(Directory.Exists(Path.Combine(
                            harness.Workspace,
                            "transactions",
                            interrupted.Id.ToString(CultureInfo.InvariantCulture),
                            operation.WorkspaceName!)));
                    }
                    else
                    {
                        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
                    }

                    var retried = package is null ? harness.Uninstall() : harness.Install(package);
                    Assert.Equal(InstallationOutcome.Succeeded, retried.Outcome);
                    Assert.Equal(completed, Content(harness.SnapshotGame()));
                }

                AssertOwnershipMatchesTree(harness);
            }
            catch (Exception exception)
            {
                throw new Xunit.Sdk.XunitException($"[{point.Kind} {point.Sequence}] {exception.Message}");
            }
        }
    }

    [Fact]
    public async Task KillDuringRollback_IsResumedByANewProcess()
    {
        using var harness = new InstallerHarness();
        BepInExInstallerTransactionTests.Prepare(harness, Scenario.Update);
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var package = PackageFor(harness, Scenario.Update)!;

        await CrashHost.KillAtAsync(
            [.. CrashHost.Install(harness, package), "--fail", "BeforeCommit"],
            "UndoApplied",
            "BLOCKED UndoApplied");

        Assert.Equal(InstallationOutcome.Succeeded, await CrashHost.RunAsync(CrashHost.Recover(harness)));
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    [Theory]
    [InlineData("SampleMod/Sample.dll")]
    [InlineData("SampleMod/config/settings.cfg")]
    public async Task ModifiedBackupAfterProcessDeath_MustBlockRecovery(string relativePath)
    {
        using var harness = new InstallerHarness();
        BepInExInstallerTransactionTests.Prepare(harness, Scenario.Update);
        var package = PackageFor(harness, Scenario.Update)!;

        await CrashHost.KillAtAsync(CrashHost.Install(harness, package), "BeforeCommit", "BLOCKED BeforeCommit -1");
        var transaction = Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
        var operation = Assert.Single(transaction.Operations,
            item => item.Kind == InstallationOperationKind.BackupFile && item.Path == relativePath);
        var backupPath = Path.Combine(harness.Workspace, "transactions",
            transaction.Id.ToString(CultureInfo.InvariantCulture), operation.WorkspaceName!);
        var changed = File.ReadAllBytes(backupPath);
        changed[0] ^= 0xFF;
        File.WriteAllBytes(backupPath, changed);
        var backupBefore = InstallerHarness.Snapshot(Path.GetDirectoryName(backupPath)!)[operation.WorkspaceName!];
        Assert.Equal(operation.ObjectId, backupBefore.Id);
        Assert.NotEqual(operation.Sha256, backupBefore.Sha256);

        var outcome = await CrashHost.RunAsync(CrashHost.Recover(harness));

        Assert.Equal(InstallationOutcome.RecoveryRequired, outcome);
        Assert.Equal(changed, File.ReadAllBytes(backupPath));
        Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
    }

    [Fact]
    public async Task ForeignDirectoryAfterCreateIntent_IsPreservedByRecovery()
    {
        using var harness = new InstallerHarness();
        var package = harness.Package("1.0.0", new Dictionary<string, byte[]>
        {
            ["Foreign/Plugin.dll"] = InstallerHarness.Content("plugin")
        });
        await CrashHost.KillAtAsync(CrashHost.Install(harness, package), "OperationStarted", "BLOCKED OperationStarted");
        var transaction = Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
        var operation = transaction.Operations[0];
        Assert.Equal(InstallationOperationKind.CreateDirectory, operation.Kind);
        Assert.Null(operation.ObjectId);
        Assert.False(Directory.Exists(harness.PluginPath(operation.Path)));
        Directory.CreateDirectory(harness.PluginPath(operation.Path));
        var before = harness.SnapshotGame();

        var outcome = await CrashHost.RunAsync(CrashHost.Recover(harness));

        Assert.Equal(before, harness.SnapshotGame());
        Assert.Equal(InstallationOutcome.Succeeded, outcome);
        Assert.Empty(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
        Assert.Empty(harness.Store.LoadTarget(harness.TargetId).Directories);
    }

    [Fact]
    public async Task KillDuringRecovery_IsResumedByAnotherProcess()
    {
        using var harness = new InstallerHarness();
        BepInExInstallerTransactionTests.Prepare(harness, Scenario.Update);
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var package = PackageFor(harness, Scenario.Update)!;

        await CrashHost.KillAtAsync(CrashHost.Install(harness, package), "BeforeCommit", "BLOCKED BeforeCommit -1");
        var recovering = await CrashHost.StartBlockedAsync(CrashHost.Recover(harness), "UndoApplied", "BLOCKED UndoApplied");
        await CrashHost.KillAsync(recovering);

        Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
        Assert.Equal(InstallationOutcome.Succeeded, await CrashHost.RunAsync(CrashHost.Recover(harness)));
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
        Assert.Equal(InstallationOutcome.Succeeded, harness.Install(package).Outcome);
    }

    [Fact]
    public async Task OperationInAnotherProcess_MakesTheTargetBusy()
    {
        using var harness = new InstallerHarness();
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var package = PackageFor(harness, Scenario.Install)!;

        var running = await CrashHost.StartBlockedAsync(CrashHost.Install(harness, package), "Staged", "BLOCKED Staged -1");
        try
        {
            Assert.Equal(InstallationOutcome.Busy, await CrashHost.RunAsync(CrashHost.Install(harness, package)));
            Assert.Equal(InstallationOutcome.Busy, await CrashHost.RunAsync(CrashHost.Recover(harness)));
            Assert.Equal(InstallationOutcome.Busy, harness.Install(package).Outcome);
        }
        finally
        {
            await CrashHost.KillAsync(running);
        }

        Assert.Equal(InstallationOutcome.Succeeded, await CrashHost.RunAsync(CrashHost.Recover(harness)));
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
        Assert.Equal(InstallationOutcome.Succeeded, await CrashHost.RunAsync(CrashHost.Install(harness, package)));
        AssertOwnershipMatchesTree(harness);
    }

    [Fact]
    public async Task IndependentTargets_ProceedConcurrentlyInSeparateProcesses()
    {
        using var harness = new InstallerHarness();
        var secondRoot = Path.Combine(harness.Root, "second-game");
        InstallerHarness.CreateGame(secondRoot);
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var package = PackageFor(harness, Scenario.Install)!;

        var first = await CrashHost.StartBlockedAsync(CrashHost.Install(harness, package), "BeforeCommit", "BLOCKED BeforeCommit -1");
        try
        {
            Assert.Equal(InstallationOutcome.Succeeded, await CrashHost.RunAsync(CrashHost.Install(harness, package, secondRoot)));
        }
        finally
        {
            await CrashHost.KillAsync(first);
        }

        Assert.Equal(
            BepInExInstallerLifecycleTests.SampleV1,
            File.ReadAllBytes(Path.Combine(secondRoot, "BepInEx", "plugins", "SampleMod", "Sample.dll")));
        Assert.Single(harness.Store.LoadTarget(InstallerHarness.TargetIdFor(secondRoot)).Mods);

        Assert.Equal(InstallationOutcome.Succeeded, await CrashHost.RunAsync(CrashHost.Recover(harness)));
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }
}
