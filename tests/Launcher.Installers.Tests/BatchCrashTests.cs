using System.Globalization;
using Launcher.Core.Installations;

namespace Launcher.Installers.Tests;

/// <summary>
/// Terminates a real batch (ADR 0013) in the crash host at every transaction boundary and
/// recovers in a new process. Before the commit, recovery restores the exact previous tree, file
/// IDs and records of every mod and a retried batch reaches the reference state; from the commit
/// on, recovery finishes the batch to the state an uninterrupted batch produces.
/// </summary>
public sealed class BatchCrashTests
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

    // One killed and one recovering process per boundary. The two-add batch stays in the routine
    // run (--filter "Category!=Slow"), as the uninstall row of BepInExInstallerCrashTests does.
    [Theory]
    [InlineData(BatchScenario.RepairWithAMissingFile, Traits = new[] { "Category", "Slow" })]
    [InlineData(BatchScenario.RepairWithEverythingGone, Traits = new[] { "Category", "Slow" })]
    [InlineData(BatchScenario.SwitchOfFiveKinds, Traits = new[] { "Category", "Slow" })]
    [InlineData(BatchScenario.SwitchIntoAFreedPath, Traits = new[] { "Category", "Slow" })]
    [InlineData(BatchScenario.TwoAdds)]
    public async Task KillAtEveryBoundary_IsRecoveredByANewProcess(BatchScenario scenario)
    {
        List<InstallationCheckpoint> points;
        SortedDictionary<string, (string Kind, string? Sha256)> completed;
        List<string> completedMods;
        using (var probe = new InstallerHarness())
        {
            var recorder = new RecordingObserver();
            Assert.True(BatchFixtures.Apply(probe, BatchFixtures.Prepare(probe, scenario), recorder).Succeeded);
            points = recorder.Seen.Where(point => Boundaries.Contains(point.Kind)).ToList();
            completed = BatchFixtures.Content(probe.SnapshotGame());
            completedMods = BatchFixtures.Mods(probe);
        }

        Assert.Equal(BatchFixtures.ExpectedMods(scenario), completedMods);
        Assert.Contains(points, point => point.Kind == InstallationCheckpointKind.Committed);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{scenario}: {points.Count} kill points; "
            + string.Join(", ", points.GroupBy(point => point.Kind).Select(group => $"{group.Key} {group.Count()}")));
        foreach (var point in points)
        {
            using var harness = new InstallerHarness();
            var entries = BatchFixtures.Prepare(harness, scenario);
            var before = BepInExInstallerTransactionTests.Capture(harness);
            try
            {
                await CrashHost.KillAtAsync(BatchFixtures.Arguments(harness, entries), CrashHost.Spec(point), CrashHost.Blocked(point));
                var interrupted = Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
                Assert.Equal(InstallationTransaction.BatchFormat, interrupted.Format);
                Assert.Equal(InstallationTransactionKind.Batch, interrupted.Kind);
                Assert.Equal(IInstallationStore.BatchTransactionOwnerId, interrupted.ModId);
                Assert.Equal(entries.Select(entry => entry.ModId).Order(StringComparer.Ordinal), interrupted.BatchMods.Select(mod => mod.ModId));
                Assert.All(interrupted.Operations, operation => Assert.Contains(operation.ModId, entries.Select(entry => entry.ModId)));

                Assert.Equal(InstallationOutcome.Succeeded, await CrashHost.RunAsync(CrashHost.Recover(harness)));

                if (point.Kind == InstallationCheckpointKind.Committed)
                {
                    Assert.Equal(completed, BatchFixtures.Content(harness.SnapshotGame()));
                    Assert.Equal(completedMods, BatchFixtures.Mods(harness));
                    harness.AssertWorkspaceClean();
                }
                else
                {
                    if (point.Kind == InstallationCheckpointKind.DirectoryStagedBeforeIdentity)
                    {
                        // The unacknowledged staged directory stays in the private workspace, as for a single mod.
                        Assert.Equal(before.Tree, harness.SnapshotGame());
                        var state = harness.Store.LoadTarget(harness.TargetId);
                        Assert.Equal(before.State.Mods, state.Mods);
                        Assert.Equal(before.State.Files, state.Files);
                        Assert.Equal(before.State.Directories, state.Directories);
                        var operation = Assert.Single(interrupted.Operations,
                            item => item.Sequence == point.Sequence && item.Kind == InstallationOperationKind.CreateDirectory);
                        Assert.Null(operation.ObjectId);
                        Assert.True(Directory.Exists(Path.Combine(
                            BatchFixtures.TransactionDirectory(harness, interrupted.Id), operation.WorkspaceName!)));
                        Assert.Empty(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
                    }
                    else
                    {
                        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
                    }

                    var retried = BatchFixtures.Apply(harness, entries);
                    Assert.Equal(InstallationOutcome.Succeeded, retried.Outcome);
                    Assert.Equal(completed, BatchFixtures.Content(harness.SnapshotGame()));
                    Assert.Equal(completedMods, BatchFixtures.Mods(harness));
                }

                BatchFixtures.AssertOwnershipMatchesTree(harness);
            }
            catch (Exception exception)
            {
                throw new Xunit.Sdk.XunitException($"[{scenario} {point.Kind} {point.Sequence}] {exception.Message}");
            }
        }
    }

    [Fact]
    public async Task KillDuringTheRollbackOfABatch_IsResumedByANewProcess()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.SwitchOfFiveKinds);
        var before = BepInExInstallerTransactionTests.Capture(harness);

        await CrashHost.KillAtAsync(
            [.. BatchFixtures.Arguments(harness, entries), "--fail", "BeforeCommit"],
            "UndoApplied",
            "BLOCKED UndoApplied");
        Assert.Equal(InstallationTransactionState.RollingBack, Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId)).State);

        Assert.Equal(InstallationOutcome.Succeeded, await CrashHost.RunAsync(CrashHost.Recover(harness)));
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    [Fact]
    public async Task KillDuringRecoveryOfABatch_IsResumedByAnotherProcess()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.SwitchOfFiveKinds);
        var before = BepInExInstallerTransactionTests.Capture(harness);

        await CrashHost.KillAtAsync(BatchFixtures.Arguments(harness, entries), "BeforeCommit", "BLOCKED BeforeCommit -1");
        var recovering = await CrashHost.StartBlockedAsync(CrashHost.Recover(harness), "UndoApplied", "BLOCKED UndoApplied");
        await CrashHost.KillAsync(recovering);

        Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
        Assert.Equal(InstallationOutcome.Succeeded, await CrashHost.RunAsync(CrashHost.Recover(harness)));
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
        Assert.Equal(InstallationOutcome.Succeeded, BatchFixtures.Apply(harness, entries).Outcome);
        Assert.Equal(BatchFixtures.ExpectedMods(BatchScenario.SwitchOfFiveKinds), BatchFixtures.Mods(harness));
    }

    [Fact]
    public async Task AModifiedBackupOfOneModAfterProcessDeath_BlocksRecoveryAndNothingIsDeleted()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.SwitchOfFiveKinds);

        await CrashHost.KillAtAsync(BatchFixtures.Arguments(harness, entries), "BeforeCommit", "BLOCKED BeforeCommit -1");
        var transaction = Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
        var backup = Assert.Single(transaction.Operations,
            item => item.Kind == InstallationOperationKind.BackupFile && item.ModId == "alpha");
        Assert.Contains(transaction.Operations, item => item.Kind == InstallationOperationKind.PlaceFile && item.ModId == "beta");
        var backupPath = Path.Combine(BatchFixtures.TransactionDirectory(harness, transaction.Id), backup.WorkspaceName!);
        var changed = File.ReadAllBytes(backupPath);
        changed[0] ^= 0xFF;
        File.WriteAllBytes(backupPath, changed);
        Assert.Equal(BatchFixtures.BetaV2, File.ReadAllBytes(harness.PluginPath("Beta/Beta.dll")));

        var outcome = await CrashHost.RunAsync(CrashHost.Recover(harness));

        Assert.Equal(InstallationOutcome.RecoveryRequired, outcome);
        Assert.Equal(changed, File.ReadAllBytes(backupPath));
        Assert.Equal(InstallationTransactionState.RecoveryRequired, Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId)).State);
        Assert.Equal(["alpha 1.0.0", "beta 1.0.0", "delta 1.0.0", "gamma 2.0.0"], BatchFixtures.Mods(harness));
        // The other mods' changes were taken back; alpha's file stays in its (changed) backup, nothing was deleted.
        Assert.False(File.Exists(harness.PluginPath("Alpha/Alpha.dll")));
        Assert.Equal(BatchFixtures.BetaV1, File.ReadAllBytes(harness.PluginPath("Beta/Beta.dll")));
    }

    [Fact]
    public async Task AForeignFileAtARestorePath_BlocksRecoveryAndIsPreserved()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.SwitchOfFiveKinds);

        await CrashHost.KillAtAsync(BatchFixtures.Arguments(harness, entries), "BeforeCommit", "BLOCKED BeforeCommit -1");
        var transaction = Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
        var backup = Assert.Single(transaction.Operations, item => item.Kind == InstallationOperationKind.BackupFile && item.ModId == "alpha");
        var backupPath = Path.Combine(BatchFixtures.TransactionDirectory(harness, transaction.Id), backup.WorkspaceName!);
        File.WriteAllText(harness.PluginPath("Alpha/Alpha.dll"), "foreign");

        var outcome = await CrashHost.RunAsync(CrashHost.Recover(harness));

        Assert.Equal(InstallationOutcome.RecoveryRequired, outcome);
        Assert.Equal("foreign", File.ReadAllText(harness.PluginPath("Alpha/Alpha.dll")));
        Assert.Equal(BatchFixtures.AlphaV1, File.ReadAllBytes(backupPath));
        Assert.Equal(InstallationTransactionState.RecoveryRequired, Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId)).State);
        Assert.Contains("alpha 1.0.0", BatchFixtures.Mods(harness));
    }

    [Fact]
    public async Task AForeignDirectoryAfterACreateIntent_IsPreservedByRecovery()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.TwoAdds);
        await CrashHost.KillAtAsync(BatchFixtures.Arguments(harness, entries), "OperationStarted:1", "BLOCKED OperationStarted 1");
        var transaction = Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
        var operation = transaction.Operations[0];
        Assert.Equal(InstallationOperationKind.CreateDirectory, operation.Kind);
        Assert.Null(operation.ObjectId);
        Assert.False(Directory.Exists(harness.PluginPath(operation.Path)));
        Directory.CreateDirectory(harness.PluginPath(operation.Path));
        var before = harness.SnapshotGame();

        var outcome = await CrashHost.RunAsync(CrashHost.Recover(harness));

        Assert.Equal(InstallationOutcome.Succeeded, outcome);
        Assert.Equal(before, harness.SnapshotGame());
        Assert.Empty(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
        Assert.Empty(harness.Store.LoadTarget(harness.TargetId).Directories);
        Assert.Empty(harness.Store.LoadTarget(harness.TargetId).Mods);
    }

    [Fact]
    public async Task ABatchInAnotherProcess_MakesTheTargetBusyForTheWholeBatch()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.TwoAdds);
        var before = BepInExInstallerTransactionTests.Capture(harness);

        // Blocked at a placement of the second mod: the first mod's file is already in place.
        int secondPlacement;
        using (var probe = new InstallerHarness())
        {
            var recorder = new RecordingObserver();
            Assert.True(BatchFixtures.Apply(probe, BatchFixtures.Prepare(probe, BatchScenario.TwoAdds), recorder).Succeeded);
            secondPlacement = recorder.Seen
                .Where(point => point.Kind == InstallationCheckpointKind.OperationRecorded && point.OperationKind == InstallationOperationKind.PlaceFile)
                .Select(point => point.Sequence)
                .Max();
        }

        var spec = $"OperationStarted:{secondPlacement.ToString(CultureInfo.InvariantCulture)}";
        var running = await CrashHost.StartBlockedAsync(
            BatchFixtures.Arguments(harness, entries), spec, $"BLOCKED OperationStarted {secondPlacement.ToString(CultureInfo.InvariantCulture)}");
        try
        {
            Assert.True(File.Exists(harness.PluginPath("Alpha/Alpha.dll")));
            Assert.Equal(InstallationOutcome.Busy, await CrashHost.RunAsync(BatchFixtures.Arguments(harness, entries)));
            Assert.Equal(InstallationOutcome.Busy, await CrashHost.RunAsync(CrashHost.Recover(harness)));
            Assert.Equal(InstallationOutcome.Busy, BatchFixtures.Apply(harness, entries).Outcome);
            Assert.Equal(InstallationOutcome.Busy, BatchFixtures.Check(harness, entries).Outcome);
            Assert.Equal(InstallationOutcome.Busy, harness.Uninstall("alpha").Outcome);
        }
        finally
        {
            await CrashHost.KillAsync(running);
        }

        Assert.Equal(InstallationOutcome.Succeeded, await CrashHost.RunAsync(CrashHost.Recover(harness)));
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    [Fact]
    public async Task BatchesOnIndependentTargets_ProceedConcurrently()
    {
        using var first = new InstallerHarness();
        using var second = new InstallerHarness();
        var firstEntries = BatchFixtures.Prepare(first, BatchScenario.TwoAdds);
        var secondEntries = BatchFixtures.Prepare(second, BatchScenario.TwoAdds);
        var before = BepInExInstallerTransactionTests.Capture(first);

        var running = await CrashHost.StartBlockedAsync(BatchFixtures.Arguments(first, firstEntries), "BeforeCommit", "BLOCKED BeforeCommit -1");
        try
        {
            Assert.Equal(InstallationOutcome.Succeeded, await CrashHost.RunAsync(BatchFixtures.Arguments(second, secondEntries)));
        }
        finally
        {
            await CrashHost.KillAsync(running);
        }

        Assert.Equal(BatchFixtures.ExpectedMods(BatchScenario.TwoAdds), BatchFixtures.Mods(second));
        Assert.Equal(InstallationOutcome.Succeeded, await CrashHost.RunAsync(CrashHost.Recover(first)));
        BepInExInstallerTransactionTests.AssertUnchanged(first, before);
    }
}
