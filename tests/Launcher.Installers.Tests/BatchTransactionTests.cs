using System.Text.Json.Nodes;
using Launcher.Catalog;
using Launcher.Core.Installations;

namespace Launcher.Installers.Tests;

/// <summary>
/// The batch transaction of ADR 0013 in one process: results, planning (all or nothing before the
/// first change), limits, cancellation, fault injection at every journaled point, and the
/// recovery cases that need no process kill.
/// </summary>
public sealed class BatchTransactionTests
{
    private static readonly InstallationCheckpointKind[] FailurePoints =
    [
        InstallationCheckpointKind.Staged,
        InstallationCheckpointKind.OperationStarted,
        InstallationCheckpointKind.DirectoryMovedBeforeReopen,
        InstallationCheckpointKind.OperationApplied,
        InstallationCheckpointKind.OperationRecorded,
        InstallationCheckpointKind.BeforeCommit
    ];

    private static IOException Injected() => new("Injected failure.");

    private static void AssertNothingChanged(
        InstallerHarness harness,
        (SortedDictionary<string, EntrySnapshot> Tree, InstallationTargetState State) before,
        long transactionRows)
    {
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
        Assert.Equal(transactionRows, BatchFixtures.TransactionRows(harness));
    }

    [Theory]
    [InlineData(BatchScenario.RepairWithAMissingFile)]
    [InlineData(BatchScenario.RepairWithEverythingGone)]
    [InlineData(BatchScenario.SwitchOfFiveKinds)]
    [InlineData(BatchScenario.SwitchIntoAFreedPath)]
    [InlineData(BatchScenario.TwoAdds)]
    public void Batch_AppliesEveryChangeWithOneJournalRowAndOneCommit(BatchScenario scenario)
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, scenario);
        var rows = BatchFixtures.TransactionRows(harness);
        var recorder = new RecordingObserver();

        var result = BatchFixtures.Apply(harness, entries, recorder);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Equal(InstallationTransactionKind.Batch, result.Kind);
        Assert.False(result.CleanupPending);
        Assert.Equal(rows + 1, BatchFixtures.TransactionRows(harness));
        Assert.Single(recorder.Seen, point => point.Kind == InstallationCheckpointKind.Committed);
        Assert.Single(recorder.Seen.Select(point => point.TransactionId).Distinct());
        Assert.Equal(BatchFixtures.ExpectedMods(scenario), BatchFixtures.Mods(harness));
        harness.AssertWorkspaceClean();
        BatchFixtures.AssertOwnershipMatchesTree(harness);

        // The operations run as all directory creations, then all backups, then all placements.
        var kinds = recorder.Seen
            .Where(point => point.Kind == InstallationCheckpointKind.OperationStarted)
            .Select(point => point.OperationKind!.Value)
            .ToList();
        Assert.Equal(kinds.OrderBy(kind => kind switch
        {
            InstallationOperationKind.CreateDirectory => 0,
            InstallationOperationKind.BackupFile => 1,
            _ => 2
        }), kinds);
    }

    [Fact]
    public void SwitchOfFiveKinds_LeavesEveryModExactlyInItsTargetRelease()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.SwitchOfFiveKinds);
        File.WriteAllText(harness.PluginPath("Unmanaged.dll"), "user plugin");

        Assert.Equal(InstallationOutcome.Succeeded, BatchFixtures.Apply(harness, entries).Outcome);

        Assert.False(File.Exists(harness.PluginPath("Alpha/Alpha.dll")));
        Assert.Equal(BatchFixtures.BetaV2, File.ReadAllBytes(harness.PluginPath("Beta/Beta.dll")));
        Assert.Equal(BatchFixtures.BetaReadme, File.ReadAllBytes(harness.PluginPath("Beta/readme.txt")));
        Assert.Equal(BatchFixtures.BetaExtra, File.ReadAllBytes(harness.PluginPath("Beta/extra/New.dll")));
        Assert.Equal(BatchFixtures.GammaV1, File.ReadAllBytes(harness.PluginPath("Gamma/Gamma.dll")));
        Assert.Equal(BatchFixtures.DeltaB, File.ReadAllBytes(harness.PluginPath("Delta/Delta.dll")));
        Assert.Equal(BatchFixtures.Epsilon, File.ReadAllBytes(harness.PluginPath("Epsilon/Epsilon.dll")));
        Assert.Equal("user plugin", File.ReadAllText(harness.PluginPath("Unmanaged.dll")));
        var state = harness.Store.LoadTarget(harness.TargetId);
        Assert.Equal(entries.Where(entry => entry.Installs).Select(entry => entry.PackageSha256).Order(StringComparer.Ordinal),
            state.Mods.Select(mod => mod.PackageSha256).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(state.Files, file => file.ModId == "alpha");
    }

    [Fact]
    public void Repair_PutsTheMissingFileBackAndReplacesTheIntactOnesWithTheSameContent()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.RepairWithAMissingFile);
        var before = harness.SnapshotGame();

        Assert.Equal(InstallationOutcome.Succeeded, BatchFixtures.Apply(harness, entries).Outcome);

        var after = harness.SnapshotGame();
        Assert.Equal(BepInExInstallerLifecycleTests.Readme, File.ReadAllBytes(harness.PluginPath("SampleMod/readme.txt")));
        Assert.Equal(before["BepInEx/plugins/SampleMod/Sample.dll"].Sha256, after["BepInEx/plugins/SampleMod/Sample.dll"].Sha256);
        // O2 (A): every file is backed up and placed again, so the intact file is a new object with the same content.
        Assert.NotEqual(before["BepInEx/plugins/SampleMod/Sample.dll"].Id, after["BepInEx/plugins/SampleMod/Sample.dll"].Id);
        Assert.Equal(3, harness.Store.LoadTarget(harness.TargetId).Files.Count);
        BatchFixtures.AssertOwnershipMatchesTree(harness);
    }

    [Theory]
    [InlineData(BatchScenario.RepairWithAMissingFile)]
    [InlineData(BatchScenario.RepairWithEverythingGone)]
    [InlineData(BatchScenario.SwitchOfFiveKinds)]
    [InlineData(BatchScenario.SwitchIntoAFreedPath)]
    [InlineData(BatchScenario.TwoAdds)]
    public void FailureAtEveryJournaledPoint_RestoresTheExactPreviousStateOfEveryMod(BatchScenario scenario)
    {
        List<InstallationCheckpoint> points;
        using (var probe = new InstallerHarness())
        {
            var recorder = new RecordingObserver();
            Assert.True(BatchFixtures.Apply(probe, BatchFixtures.Prepare(probe, scenario), recorder).Succeeded);
            points = recorder.Seen.Where(point => FailurePoints.Contains(point.Kind)).ToList();
        }

        Assert.Contains(points, point => point.Kind == InstallationCheckpointKind.BeforeCommit);
        foreach (var point in points)
        {
            using var harness = new InstallerHarness();
            var entries = BatchFixtures.Prepare(harness, scenario);
            var before = BepInExInstallerTransactionTests.Capture(harness);
            var fault = new CheckpointAction(point.Kind, _ => throw Injected(), point.Sequence);
            try
            {
                var result = BatchFixtures.Apply(harness, entries, fault);

                Assert.Equal(InstallationOutcome.RolledBack, result.Outcome);
                Assert.Equal(InstallationTransactionKind.Batch, result.Kind);
                BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
            }
            catch (Exception exception)
            {
                throw new Xunit.Sdk.XunitException($"[{point.Kind} {point.Sequence}] {exception.Message}");
            }
        }
    }

    [Fact]
    public void ACommitFailure_RollsBackEveryModOfTheBatch()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.SwitchOfFiveKinds);
        var before = BepInExInstallerTransactionTests.Capture(harness);
        // The journal row is made unfit for a batch commit right before it, so CommitBatch refuses.
        var fault = new CheckpointAction(InstallationCheckpointKind.BeforeCommit, point =>
            BatchFixtures.ExecuteSql(harness, $"UPDATE transaction_mods SET to_version = '9.9.9' WHERE transaction_id = {point.TransactionId} AND mod_id = 'beta';"));

        var result = BatchFixtures.Apply(harness, entries, fault);

        Assert.Equal(InstallationOutcome.RolledBack, result.Outcome);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    [Fact]
    public void CheckBatch_PassesWithoutChangingAnythingAndRefusesWhatApplyRefuses()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.SwitchOfFiveKinds);
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var rows = BatchFixtures.TransactionRows(harness);

        Assert.Equal(InstallationOutcome.Succeeded, BatchFixtures.Check(harness, entries).Outcome);
        AssertNothingChanged(harness, before, rows);
        Assert.False(Directory.Exists(Path.Combine(harness.Workspace, "transactions"))
            && Directory.EnumerateFileSystemEntries(Path.Combine(harness.Workspace, "transactions")).Any());

        File.AppendAllText(harness.PluginPath("Alpha/Alpha.dll"), "changed");
        var conflict = BatchFixtures.Check(harness, entries);
        Assert.Equal(InstallationOutcome.Conflict, conflict.Outcome);
        Assert.Contains(conflict.Conflicts, item => item.Kind == InstallationConflictKind.ModifiedOwnedFile && item.EntryModId == "alpha");
        Assert.Equal(rows, BatchFixtures.TransactionRows(harness));
    }

    [Fact]
    public void CheckBatch_ReportsAnUnfinishedJournalInsteadOfRecoveringIt()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.TwoAdds);
        var id = harness.Store.CreateTransaction(harness.TargetId, "other", InstallationTransactionKind.Install, null, "1.0.0", []);

        Assert.Equal(InstallationOutcome.RecoveryRequired, BatchFixtures.Check(harness, entries).Outcome);
        Assert.Equal(id, Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId)).Id);
    }

    [Fact]
    public void AModifiedOwnedFileInAnyEntry_RefusesTheWholeBatchBeforeAnythingIsJournaled()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.SwitchOfFiveKinds);
        File.AppendAllText(harness.PluginPath("Gamma/Gamma.dll"), "user edit");
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var rows = BatchFixtures.TransactionRows(harness);

        var result = BatchFixtures.Apply(harness, entries);

        Assert.Equal(InstallationOutcome.Conflict, result.Outcome);
        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(new InstallationConflict("Gamma/Gamma.dll", InstallationConflictKind.ModifiedOwnedFile, "gamma", "gamma"), conflict);
        AssertNothingChanged(harness, before, rows);
    }

    [Fact]
    public void EveryConflictOfEveryEntryIsListedWithItsEntry()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.SwitchOfFiveKinds);
        File.AppendAllText(harness.PluginPath("Alpha/Alpha.dll"), "user edit");
        File.Delete(harness.PluginPath("Delta/Delta.dll"));
        Directory.CreateDirectory(harness.PluginPath("Epsilon"));
        File.WriteAllText(harness.PluginPath("Epsilon/Epsilon.dll"), "unmanaged");
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var rows = BatchFixtures.TransactionRows(harness);

        var result = BatchFixtures.Apply(harness, entries);

        Assert.Equal(InstallationOutcome.Conflict, result.Outcome);
        Assert.Equal(
            [
                new InstallationConflict("Alpha/Alpha.dll", InstallationConflictKind.ModifiedOwnedFile, "alpha", "alpha"),
                new InstallationConflict("Delta/Delta.dll", InstallationConflictKind.MissingOwnedFile, "delta", "delta"),
                new InstallationConflict("Epsilon/Epsilon.dll", InstallationConflictKind.UnmanagedFile, null, "epsilon")
            ],
            result.Conflicts.OrderBy(item => item.Path, StringComparer.Ordinal));
        AssertNothingChanged(harness, before, rows);
    }

    [Fact]
    public void ADestinationOwnedByAModTheBatchKeeps_IsAConflict()
    {
        using var harness = new InstallerHarness();
        BatchFixtures.Installed(harness, "alpha", "1.0.0", new() { ["Shared/Plugin.dll"] = BatchFixtures.AlphaShared });
        var zeta = harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Shared/Plugin.dll"] = BatchFixtures.ZetaShared }, modId: "zeta");
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var rows = BatchFixtures.TransactionRows(harness);

        var result = BatchFixtures.Apply(harness, [BatchFixtures.Add(zeta)]);

        Assert.Equal(InstallationOutcome.Conflict, result.Outcome);
        Assert.Equal(
            new InstallationConflict("Shared/Plugin.dll", InstallationConflictKind.OwnedByOtherMod, "alpha", "zeta"),
            Assert.Single(result.Conflicts));
        AssertNothingChanged(harness, before, rows);
    }

    [Fact]
    public void ADestinationKeptByAChangedMod_IsAConflictForAnotherEntry()
    {
        using var harness = new InstallerHarness();
        var beta = BatchFixtures.Installed(harness, "beta", "1.0.0", new() { ["Beta/Beta.dll"] = BatchFixtures.BetaV1, ["Beta/readme.txt"] = BatchFixtures.BetaReadme });
        var betaNext = harness.Package("2.0.0", new Dictionary<string, byte[]> { ["Beta/Beta.dll"] = BatchFixtures.BetaV2, ["Beta/readme.txt"] = BatchFixtures.BetaReadme }, modId: "beta");
        var zeta = harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Beta/readme.txt"] = BatchFixtures.ZetaShared }, modId: "zeta");
        var before = BepInExInstallerTransactionTests.Capture(harness);

        var result = BatchFixtures.Apply(harness, [BatchFixtures.Change(beta, betaNext), BatchFixtures.Add(zeta)]);

        Assert.Equal(InstallationOutcome.Conflict, result.Outcome);
        Assert.Contains(result.Conflicts, item => item.Path == "Beta/readme.txt" && item.Kind == InstallationConflictKind.DuplicateDestinationInBatch);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    [Fact]
    public void ADestinationFreedByARemoveInTheSameBatch_IsPlaced()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.SwitchIntoAFreedPath);

        var result = BatchFixtures.Apply(harness, entries);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Equal(BatchFixtures.ZetaShared, File.ReadAllBytes(harness.PluginPath("Shared/Plugin.dll")));
        var file = Assert.Single(harness.Store.LoadTarget(harness.TargetId).Files);
        Assert.Equal(("Shared/Plugin.dll", "zeta"), (file.Path, file.ModId));
    }

    [Theory]
    [InlineData("Shared/Plugin.dll")]
    [InlineData("shared/PLUGIN.dll")]
    public void TwoEntriesWithTheSameDestination_AreAConflict(string secondPath)
    {
        using var harness = new InstallerHarness();
        var alpha = harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Shared/Plugin.dll"] = BatchFixtures.AlphaShared }, modId: "alpha");
        var zeta = harness.Package("1.0.0", new Dictionary<string, byte[]> { [secondPath] = BatchFixtures.ZetaShared }, modId: "zeta");
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var rows = BatchFixtures.TransactionRows(harness);

        var result = BatchFixtures.Apply(harness, [BatchFixtures.Add(alpha), BatchFixtures.Add(zeta)]);

        Assert.Equal(InstallationOutcome.Conflict, result.Outcome);
        Assert.Equal(
            [
                new InstallationConflict("Shared/Plugin.dll", InstallationConflictKind.DuplicateDestinationInBatch, "zeta", "alpha"),
                new InstallationConflict(secondPath, InstallationConflictKind.DuplicateDestinationInBatch, "alpha", "zeta")
            ],
            result.Conflicts);
        AssertNothingChanged(harness, before, rows);
    }

    [Fact]
    public void ARemovedFileWhereAnotherEntryNeedsADirectory_IsRefused()
    {
        using var harness = new InstallerHarness();
        var alpha = BatchFixtures.Installed(harness, "alpha", "1.0.0", new() { ["Thing"] = BatchFixtures.AlphaV1 });
        var zeta = harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Thing/Inner.dll"] = BatchFixtures.ZetaShared }, modId: "zeta");
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var rows = BatchFixtures.TransactionRows(harness);

        var result = BatchFixtures.Apply(harness, [BatchFixtures.Remove(alpha), BatchFixtures.Add(zeta)]);

        Assert.Equal(InstallationOutcome.Conflict, result.Outcome);
        Assert.Equal(new InstallationConflict("Thing", InstallationConflictKind.PathKindChangeInBatch, "alpha", "zeta"), Assert.Single(result.Conflicts));
        AssertNothingChanged(harness, before, rows);
    }

    [Fact]
    public void ARemovedDirectoryWhereAnotherEntryNeedsAFile_IsRefused()
    {
        using var harness = new InstallerHarness();
        var alpha = BatchFixtures.Installed(harness, "alpha", "1.0.0", new() { ["Thing/Inner.dll"] = BatchFixtures.AlphaV1 });
        var zeta = harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Thing"] = BatchFixtures.ZetaShared }, modId: "zeta");
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var rows = BatchFixtures.TransactionRows(harness);

        var result = BatchFixtures.Apply(harness, [BatchFixtures.Remove(alpha), BatchFixtures.Add(zeta)]);

        Assert.Equal(InstallationOutcome.Conflict, result.Outcome);
        Assert.Equal(new InstallationConflict("Thing", InstallationConflictKind.PathKindChangeInBatch, null, "zeta"), Assert.Single(result.Conflicts));
        AssertNothingChanged(harness, before, rows);
    }

    [Fact]
    public void AFileOfOneEntryWhereAnotherEntryNeedsADirectory_IsRefused()
    {
        using var harness = new InstallerHarness();
        var alpha = harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Thing"] = BatchFixtures.AlphaV1 }, modId: "alpha");
        var zeta = harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Thing/Inner.dll"] = BatchFixtures.ZetaShared }, modId: "zeta");
        var before = BepInExInstallerTransactionTests.Capture(harness);

        var result = BatchFixtures.Apply(harness, [BatchFixtures.Add(alpha), BatchFixtures.Add(zeta)]);

        Assert.Equal(InstallationOutcome.Conflict, result.Outcome);
        Assert.Contains(result.Conflicts, item => item.Kind == InstallationConflictKind.PathKindChangeInBatch && item.EntryModId == "zeta");
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    [Fact]
    public void AnAddOfARecordedMod_IsRefusedAndTheInstalledReleaseStays()
    {
        using var harness = new InstallerHarness();
        var installed = BatchFixtures.Installed(harness, "alpha", "1.0.0", new() { ["Alpha/Alpha.dll"] = BatchFixtures.AlphaV1 });
        var before = BepInExInstallerTransactionTests.Capture(harness);

        var result = BatchFixtures.Apply(harness, [BatchFixtures.Add(installed)]);

        // L5: the records no longer fit the caller's plan, which is a typed outcome of its own.
        Assert.Equal(InstallationOutcome.PlanChanged, result.Outcome);
        Assert.Equal(InstallationOutcome.PlanChanged, BatchFixtures.Check(harness, [BatchFixtures.Add(installed)]).Outcome);
        Assert.Contains("already installed", result.Message, StringComparison.Ordinal);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    [Theory]
    [InlineData(ModBatchEntryRole.Remove)]
    [InlineData(ModBatchEntryRole.Change)]
    [InlineData(ModBatchEntryRole.Repair)]
    public void AnEntryWhoseConfirmedReleaseIsNotTheRecordedOne_RefusesTheBatch(ModBatchEntryRole role)
    {
        using var harness = new InstallerHarness();
        var installed = BatchFixtures.Installed(harness, "alpha", "1.0.0", new() { ["Alpha/Alpha.dll"] = BatchFixtures.AlphaV1 });
        var other = harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Alpha/Alpha.dll"] = BatchFixtures.AlphaShared }, modId: "alpha");
        var next = harness.Package("2.0.0", new Dictionary<string, byte[]> { ["Alpha/Alpha.dll"] = BatchFixtures.BetaV2 }, modId: "alpha");
        var entry = role switch
        {
            ModBatchEntryRole.Remove => ModBatchRequestEntry.Remove("alpha", "1.0.0", other.Sha256),
            ModBatchEntryRole.Change => ModBatchRequestEntry.Change("alpha", "0.9.0", installed.Sha256, next.Version, next.Path, next.Sha256, next.Size),
            _ => BatchFixtures.Repair(other)
        };
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var rows = BatchFixtures.TransactionRows(harness);

        var result = BatchFixtures.Apply(harness, [entry]);

        Assert.Equal(InstallationOutcome.PlanChanged, result.Outcome);
        Assert.Equal(InstallationOutcome.PlanChanged, BatchFixtures.Check(harness, [entry]).Outcome);
        Assert.Contains("changed since", result.Message, StringComparison.Ordinal);
        AssertNothingChanged(harness, before, rows);
    }

    [Fact]
    public void ARemoveOrAChangeWithAMissingFile_IsAConflictBecauseOnlyARepairReleasesAbsentFiles()
    {
        using var harness = new InstallerHarness();
        var alpha = BatchFixtures.Installed(harness, "alpha", "1.0.0", new() { ["Alpha/Alpha.dll"] = BatchFixtures.AlphaV1, ["Alpha/readme.txt"] = BatchFixtures.BetaReadme });
        var beta = BatchFixtures.Installed(harness, "beta", "1.0.0", new() { ["Beta/Beta.dll"] = BatchFixtures.BetaV1, ["Beta/readme.txt"] = BatchFixtures.BetaReadme });
        var betaNext = harness.Package("2.0.0", new Dictionary<string, byte[]> { ["Beta/Beta.dll"] = BatchFixtures.BetaV2 }, modId: "beta");
        File.Delete(harness.PluginPath("Alpha/readme.txt"));
        File.Delete(harness.PluginPath("Beta/readme.txt"));
        var before = BepInExInstallerTransactionTests.Capture(harness);

        var result = BatchFixtures.Apply(harness, [BatchFixtures.Remove(alpha), BatchFixtures.Change(beta, betaNext)]);

        Assert.Equal(InstallationOutcome.Conflict, result.Outcome);
        Assert.Equal(
            [
                new InstallationConflict("Alpha/readme.txt", InstallationConflictKind.MissingOwnedFile, "alpha", "alpha"),
                new InstallationConflict("Beta/readme.txt", InstallationConflictKind.MissingOwnedFile, "beta", "beta")
            ],
            result.Conflicts);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    [Fact]
    public void ARepairNeverReleasesAChangedFile()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.RepairWithAMissingFile);
        File.AppendAllText(harness.PluginPath("SampleMod/Sample.dll"), "changed");
        var before = BepInExInstallerTransactionTests.Capture(harness);

        var result = BatchFixtures.Apply(harness, entries);

        Assert.Equal(InstallationOutcome.Conflict, result.Outcome);
        Assert.Equal(InstallationConflictKind.ModifiedOwnedFile, Assert.Single(result.Conflicts).Kind);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    [Fact]
    public void TheBatchShapeIsEnforced()
    {
        using var harness = new InstallerHarness();
        var installed = BatchFixtures.Installed(harness, InstallerHarness.ModId, "1.0.0", BepInExInstallerLifecycleTests.Version1());
        var add = BatchFixtures.Add(harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Alpha/Alpha.dll"] = BatchFixtures.AlphaV1 }, modId: "alpha"));
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var rows = BatchFixtures.TransactionRows(harness);

        // A repair is never part of a switch.
        Assert.Equal(InstallationOutcome.Rejected, BatchFixtures.Apply(harness, [BatchFixtures.Repair(installed), add]).Outcome);
        Assert.Equal(InstallationOutcome.Rejected, BatchFixtures.Apply(harness, []).Outcome);
        Assert.Equal(InstallationOutcome.Rejected, BatchFixtures.Apply(harness, [add, add]).Outcome);
        Assert.Equal(InstallationOutcome.Rejected, BatchFixtures.Apply(harness,
            [ModBatchRequestEntry.Remove(IBepInExLoaderStore.TransactionOwnerId, "5.4.21", installed.Sha256)]).Outcome);
        Assert.Equal(InstallationOutcome.Rejected, BatchFixtures.Apply(harness,
            [ModBatchRequestEntry.Remove(IInstallationStore.BatchTransactionOwnerId, "1.0.0", installed.Sha256)]).Outcome);
        Assert.Equal(InstallationOutcome.Rejected, BatchFixtures.Apply(harness,
            [ModBatchRequestEntry.Remove(InstallerHarness.ModId, "not a version", installed.Sha256)]).Outcome);
        Assert.Equal(InstallationOutcome.Rejected, BatchFixtures.Apply(harness,
            [ModBatchRequestEntry.Install("alpha", "1.0.0", "relative.umod", installed.Sha256, 10)]).Outcome);
        Assert.Equal(InstallationOutcome.Rejected, BatchFixtures.Apply(harness,
            Enumerable.Range(0, ModBatchLimits.MaxEntries + 1).Select(index => ModBatchRequestEntry.Remove($"mod-{index}", "1.0.0", installed.Sha256)).ToList()).Outcome);
        AssertNothingChanged(harness, before, rows);
    }

    [Fact]
    public void ThePackageLoaderConstraintIsCheckedForEveryPackage()
    {
        using var harness = new InstallerHarness();
        var fine = harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Alpha/Alpha.dll"] = BatchFixtures.AlphaV1 }, modId: "alpha");
        var needsNewer = harness.Package(
            "1.0.0",
            new Dictionary<string, byte[]> { ["Beta/Beta.dll"] = BatchFixtures.BetaV1 },
            manifest => manifest["requirements"] = new JsonArray(new JsonObject { ["id"] = "bepinex", ["versionConstraint"] = ">=5.5.0" }),
            modId: "beta");
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var rows = BatchFixtures.TransactionRows(harness);

        var result = BatchFixtures.Apply(harness, [BatchFixtures.Add(fine), BatchFixtures.Add(needsNewer)]);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Contains("BepInEx version", result.Message, StringComparison.Ordinal);
        AssertNothingChanged(harness, before, rows);
    }

    [Fact]
    public void APackageThatDoesNotMatchItsHash_RefusesTheBatch()
    {
        using var harness = new InstallerHarness();
        var alpha = harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Alpha/Alpha.dll"] = BatchFixtures.AlphaV1 }, modId: "alpha");
        var beta = harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Beta/Beta.dll"] = BatchFixtures.BetaV1 }, modId: "beta");
        var before = BepInExInstallerTransactionTests.Capture(harness);

        var result = BatchFixtures.Apply(harness,
            [BatchFixtures.Add(alpha), ModBatchRequestEntry.Install("beta", "1.0.0", beta.Path, alpha.Sha256, beta.Size)]);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    [Theory]
    [InlineData(0L, false)]
    [InlineData(-1L, true)]
    public void FreeSpaceForTheStagedBytesAndTheReserveIsRequired(long offset, bool refused)
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.TwoAdds);
        var staged = BatchFixtures.AlphaV1.Length + BatchFixtures.BetaV1.Length;
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var rows = BatchFixtures.TransactionRows(harness);
        string? asked = null;
        long FreeSpace(string path)
        {
            asked = path;
            return staged + ModBatchLimits.FreeSpaceReserveBytes + offset;
        }

        var check = BatchFixtures.Check(harness, entries, FreeSpace);
        var result = BatchFixtures.Apply(harness, entries, freeSpace: FreeSpace);

        Assert.Equal(harness.Workspace, asked);
        if (refused)
        {
            Assert.Equal(InstallationOutcome.Rejected, check.Outcome);
            Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
            Assert.Contains("free space", result.Message, StringComparison.Ordinal);
            AssertNothingChanged(harness, before, rows);
        }
        else
        {
            Assert.Equal(InstallationOutcome.Succeeded, check.Outcome);
            Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        }
    }

    [Fact]
    public void AFreeSpaceQueryThatFails_RefusesTheBatch()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.TwoAdds);
        var before = BepInExInstallerTransactionTests.Capture(harness);

        var result = BatchFixtures.Apply(harness, entries, freeSpace: _ => throw new IOException("not ready"));

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    [Fact]
    public void TheOperationAndStagedByteLimitsAreEnforced()
    {
        using var harness = new InstallerHarness();
        var installer = BatchFixtures.Installer(harness, freeSpace: _ => long.MaxValue);
        using var operations = new InstallationPlan((ISecureDirectory)null!);
        for (var sequence = 1; sequence <= ModBatchLimits.MaxOperations + 1; sequence++)
        {
            operations.Operations.Add(new InstallationOperation(
                sequence, InstallationOperationKind.CreateDirectory, $"d{sequence}", $"d{sequence}.dir", null, null, 0, InstallationOperationStatus.Pending));
        }

        using var bytes = new InstallationPlan((ISecureDirectory)null!);
        for (var sequence = 1; sequence <= 3; sequence++)
        {
            bytes.Placements.Add(sequence, new UmodFile($"payload/{sequence}", $"f{sequence}", ModBatchLimits.MaxStagedBytes / 2, new string('a', 64)));
        }

        using var withinLimits = new InstallationPlan((ISecureDirectory)null!);
        withinLimits.Placements.Add(1, new UmodFile("payload/1", "f1", ModBatchLimits.MaxStagedBytes, new string('a', 64)));

        Assert.Contains("file operations", Assert.Throws<InstallationRejectedException>(() => installer.RequireBatchLimits(operations, harness.Workspace)).Message, StringComparison.Ordinal);
        Assert.Contains("2 GiB", Assert.Throws<InstallationRejectedException>(() => installer.RequireBatchLimits(bytes, harness.Workspace)).Message, StringComparison.Ordinal);
        installer.RequireBatchLimits(withinLimits, harness.Workspace);
    }

    [Fact]
    public void CancellationDuringStaging_RollsBackWithNothingChanged()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.SwitchOfFiveKinds);
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var rows = BatchFixtures.TransactionRows(harness);
        using var cancellation = new CancellationTokenSource();

        // The free-space check is the last step before the journal row and the staging; a
        // cancellation requested there is seen by the staging loop, inside the transaction.
        var result = BatchFixtures.Apply(harness, entries, null, cancellation.Token, _ =>
        {
            cancellation.Cancel();
            return long.MaxValue;
        });

        Assert.Equal(InstallationOutcome.Cancelled, result.Outcome);
        Assert.Contains("rolled back", result.Message, StringComparison.Ordinal);
        Assert.Equal(rows + 1, BatchFixtures.TransactionRows(harness));
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    [Fact]
    public void CancellationAfterStaging_IsNotHonouredAndTheBatchRunsToItsEnd()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.SwitchOfFiveKinds);
        using var cancellation = new CancellationTokenSource();
        var cancel = new CheckpointAction(InstallationCheckpointKind.Staged, _ => cancellation.Cancel());

        var result = BatchFixtures.Apply(harness, entries, cancel, cancellation.Token);

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Equal(BatchFixtures.ExpectedMods(BatchScenario.SwitchOfFiveKinds), BatchFixtures.Mods(harness));
    }

    [Fact]
    public void EveryPackageIsHeldAgainstWritesUntilTheBatchEnds()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.SwitchOfFiveKinds);
        var packages = entries.Where(entry => entry.Installs).Select(entry => entry.PackagePath!).ToList();
        var attempts = new List<string>();
        var probe = new CheckpointAction(InstallationCheckpointKind.BeforeCommit, _ =>
        {
            foreach (var package in packages)
            {
                try
                {
                    using var writer = new FileStream(package, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                    attempts.Add("opened " + Path.GetFileName(package));
                }
                catch (IOException)
                {
                    attempts.Add("held");
                }
            }
        });

        Assert.True(BatchFixtures.Apply(harness, entries, probe).Succeeded);
        Assert.Equal(Enumerable.Repeat("held", packages.Count), attempts);
        foreach (var package in packages)
        {
            using var writer = new FileStream(package, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        }
    }

    [Fact]
    public void SomethingAppearingAtARepairedAbsentPath_IsNeverReplacedAndTheBatchRollsBack()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.RepairWithAMissingFile);
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var foreign = InstallerHarness.Content("appeared during the repair");
        var placeReadme = new CheckpointAction(InstallationCheckpointKind.OperationStarted, point =>
        {
            if (point.OperationKind == InstallationOperationKind.PlaceFile)
            {
                var operation = harness.Store.LoadUnfinishedTransactions(harness.TargetId).Single().Operations
                    .Single(item => item.Sequence == point.Sequence);
                if (operation.Path == "SampleMod/readme.txt")
                {
                    File.WriteAllBytes(harness.PluginPath(operation.Path), foreign);
                }
            }
        }, once: false);

        var result = BatchFixtures.Apply(harness, entries, placeReadme);

        Assert.Equal(InstallationOutcome.RolledBack, result.Outcome);
        Assert.Equal(foreign, File.ReadAllBytes(harness.PluginPath("SampleMod/readme.txt")));
        var after = harness.SnapshotGame();
        after.Remove("BepInEx/plugins/SampleMod/readme.txt");
        Assert.Equal(before.Tree, after);
        Assert.Equal(before.State.Files, harness.Store.LoadTarget(harness.TargetId).Files);
        harness.AssertWorkspaceClean();
    }

    [Fact]
    public void CleanupPendingAfterTheCommit_LeavesEveryModInItsTargetStateAndIsRetried()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.SwitchOfFiveKinds);
        string? foreign = null;
        var plant = new CheckpointAction(InstallationCheckpointKind.Committed, point =>
        {
            foreign = Path.Combine(BatchFixtures.TransactionDirectory(harness, point.TransactionId), "foreign.txt");
            File.WriteAllText(foreign, "not the launcher's");
        });

        var result = BatchFixtures.Apply(harness, entries, plant);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.True(result.CleanupPending);
        Assert.Equal(BatchFixtures.ExpectedMods(BatchScenario.SwitchOfFiveKinds), BatchFixtures.Mods(harness));
        Assert.Equal(BatchFixtures.BetaV2, File.ReadAllBytes(harness.PluginPath("Beta/Beta.dll")));
        Assert.False(File.Exists(harness.PluginPath("Alpha/Alpha.dll")));
        BatchFixtures.AssertOwnershipMatchesTree(harness);
        Assert.Equal(InstallationTransactionState.Committed, Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId)).State);

        // The next operation retries the cleanup and stays blocked while it cannot finish it.
        Assert.Equal(InstallationOutcome.RecoveryRequired, harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot).Outcome);
        Assert.Equal("not the launcher's", File.ReadAllText(foreign!));
        File.Delete(foreign!);
        Assert.Equal(InstallationOutcome.Succeeded, harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot).Outcome);
        harness.AssertWorkspaceClean();
        Assert.Equal(BatchFixtures.ExpectedMods(BatchScenario.SwitchOfFiveKinds), BatchFixtures.Mods(harness));
    }

    [Fact]
    public void AnUnfinishedSingleModTransactionIsRecoveredBeforeABatchStarts()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.TwoAdds);
        var stale = harness.Store.CreateTransaction(harness.TargetId, "other", InstallationTransactionKind.Install, null, "1.0.0", []);

        Assert.True(BatchFixtures.Apply(harness, entries).Succeeded);
        harness.AssertWorkspaceClean();
        Assert.DoesNotContain(harness.Store.LoadUnfinishedTransactions(harness.TargetId), transaction => transaction.Id == stale);
    }

    [Fact]
    public void ReleasedAbsentPathsNotPlacedAgain_AreStillProvedAbsentBeforeTheCommit()
    {
        using var harness = new InstallerHarness();
        BatchFixtures.Installed(harness, InstallerHarness.ModId, "1.0.0", BepInExInstallerLifecycleTests.Version1());
        File.Delete(harness.PluginPath("SampleMod/readme.txt"));
        var package = harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1());
        UmodManifest manifest;
        using (var stream = File.OpenRead(package.Path))
        {
            manifest = new UmodPackageInspector().Inspect(stream, InstallerHarness.ModId, "1.0.0", CancellationToken.None);
        }

        using var root = new Infrastructure.Installations.WindowsInstallationFileSystem().OpenRoot(harness.GameRoot);
        using var layout = BepInExPluginDirectory.Open(root, verifyLoader: false);
        // The absent-file rule exists only for a batch repair entry (ADR 0013 phase 2).
        using var plan = InstallationPlanner.PlanBatch(
            layout,
            harness.Store.LoadTarget(harness.TargetId),
            [new BatchPlanEntry(ModBatchEntryRole.Repair, InstallerHarness.ModId, manifest)],
            CancellationToken.None);
        Assert.Equal("SampleMod/readme.txt", Assert.Single(plan.ReleasedAbsent).Path);
        File.WriteAllText(harness.PluginPath("SampleMod/readme.txt"), "appeared");
        var appeared = harness.SnapshotGame()["BepInEx/plugins/SampleMod/readme.txt"].Id!;
        OwnedFile Placed(string path, string modId, string objectId) => new(path, modId, new string('a', 64), 8, objectId);

        // Another path, or no placement at all: the absence is proved, and fails.
        Assert.Equal("SampleMod/readme.txt", Assert.Single(InstallationPlanner.FindNoLongerAbsent(plan, [Placed("SampleMod/Sample.dll", InstallerHarness.ModId, appeared)])).Path);
        Assert.Equal("SampleMod/readme.txt", Assert.Single(InstallationPlanner.FindNoLongerAbsent(plan)).Path);
        // I1: the same path placed by another mod never stands in for the proof.
        Assert.Equal("SampleMod/readme.txt", Assert.Single(InstallationPlanner.FindNoLongerAbsent(plan, [Placed("SampleMod/readme.txt", "other-mod", appeared)])).Path);
        // Placed again by its own mod, but the entry there is not the placed file.
        Assert.Equal("SampleMod/readme.txt", Assert.Single(InstallationPlanner.FindNoLongerAbsent(plan, [Placed("samplemod/README.txt", InstallerHarness.ModId, "1:2")])).Path);
        // Placed again by its own mod (in any letter case of the path), and the entry there is that file.
        Assert.Empty(InstallationPlanner.FindNoLongerAbsent(plan, [Placed("samplemod/README.txt", InstallerHarness.ModId, appeared)]));
    }

    /// <summary>
    /// L3: in a folder that distinguishes letter case, a released path that the repair places
    /// again is proved to hold only the placed file: an entry at a letter-case variant of its name
    /// that appears before the commit is not the placed file, so nothing is committed.
    /// </summary>
    [Fact]
    public void AnEntryAtALetterCaseVariantOfARepairedPathInACaseSensitiveFolder_RollsTheRepairBack()
    {
        using var harness = new InstallerHarness();
        var folder = harness.PluginPath("SampleMod");
        Directory.CreateDirectory(folder);
        if (CaseSensitivity.TryEnable(folder) is { } reason)
        {
            Assert.Skip(reason);
        }

        var entries = BatchFixtures.Prepare(harness, BatchScenario.RepairWithAMissingFile);
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var variant = Path.Combine(folder, "README.TXT");
        var plant = new CheckpointAction(InstallationCheckpointKind.BeforeCommit, _ => File.WriteAllText(variant, "a case variant"));

        var result = BatchFixtures.Apply(harness, entries, plant);

        Assert.Equal(InstallationOutcome.RolledBack, result.Outcome);
        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal(("SampleMod/readme.txt", InstallationConflictKind.UnexpectedFile), (conflict.Path, conflict.Kind));
        Assert.Equal("a case variant", File.ReadAllText(variant));
        Assert.False(File.Exists(harness.PluginPath("SampleMod/readme.txt")));
        var after = harness.SnapshotGame();
        after.Remove("BepInEx/plugins/SampleMod/README.TXT");
        Assert.Equal(before.Tree, after);
        Assert.Equal(before.State.Files, harness.Store.LoadTarget(harness.TargetId).Files);
        harness.AssertWorkspaceClean();
    }

    /// <summary>The same repair in the same case-sensitive folder without a planted variant commits.</summary>
    [Fact]
    public void ARepairInACaseSensitiveFolder_Commits()
    {
        using var harness = new InstallerHarness();
        var folder = harness.PluginPath("SampleMod");
        Directory.CreateDirectory(folder);
        if (CaseSensitivity.TryEnable(folder) is { } reason)
        {
            Assert.Skip(reason);
        }

        var entries = BatchFixtures.Prepare(harness, BatchScenario.RepairWithAMissingFile);

        Assert.Equal(InstallationOutcome.Succeeded, BatchFixtures.Apply(harness, entries).Outcome);
        Assert.Equal(BepInExInstallerLifecycleTests.Readme, File.ReadAllBytes(harness.PluginPath("SampleMod/readme.txt")));
        BatchFixtures.AssertOwnershipMatchesTree(harness);
    }

    /// <summary>
    /// L2: a batch whose records alone need more operations than the limit is refused before any
    /// owned file is opened (no conflict is reported for the missing files) and before the exact
    /// check (the free-space query is never made).
    /// </summary>
    [Fact]
    public void RecordsThatAloneExceedTheOperationLimit_AreRefusedBeforeAnyOwnedFileIsOpened()
    {
        using var harness = new InstallerHarness();
        var sha = new string('b', 64);
        BulkRecords(harness, "bulk", sha, ModBatchLimits.MaxOperations + 1);
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var rows = BatchFixtures.TransactionRows(harness);
        var queries = 0;

        var result = BatchFixtures.Apply(harness, [ModBatchRequestEntry.Remove("bulk", "1.0.0", sha)], freeSpace: _ =>
        {
            queries++;
            return long.MaxValue;
        });

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Contains("file operations", result.Message, StringComparison.Ordinal);
        Assert.Empty(result.Conflicts);
        Assert.Equal(0, queries);
        AssertNothingChanged(harness, before, rows);
    }

    /// <summary>
    /// Security follow-up (c): records of exactly the operation limit pass the early bound. The
    /// batch goes on to the exact plan, which opens the owned files and reports them missing; it
    /// is never refused for its size, and nothing changes.
    /// </summary>
    [Fact]
    public void RecordsOfExactlyTheOperationLimit_PassTheEarlyBoundAndReachTheExactPlan()
    {
        using var harness = new InstallerHarness();
        var sha = new string('b', 64);
        BulkRecords(harness, "bulk", sha, ModBatchLimits.MaxOperations);
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var rows = BatchFixtures.TransactionRows(harness);

        var result = BatchFixtures.Apply(harness, [ModBatchRequestEntry.Remove("bulk", "1.0.0", sha)], freeSpace: _ => long.MaxValue);

        Assert.DoesNotContain("file operations", result.Message, StringComparison.Ordinal);
        Assert.Equal(InstallationOutcome.Conflict, result.Outcome);
        Assert.Equal(ModBatchLimits.MaxOperations, result.Conflicts.Count);
        AssertNothingChanged(harness, before, rows);
    }

    /// <summary>
    /// L2: the bound grows with each verified manifest and is checked before the next package is
    /// read: the third entry's package does not match its hash, but it is never hashed.
    /// </summary>
    [Fact]
    public void TheBoundIsCheckedAfterEachVerifiedManifestBeforeTheNextPackageIsRead()
    {
        using var harness = new InstallerHarness();
        var sha = new string('b', 64);
        BulkRecords(harness, "bulk", sha, ModBatchLimits.MaxOperations - 10);
        var many = harness.Package(
            "1.0.0",
            Enumerable.Range(0, 11).ToDictionary(index => $"Many/f{index}.dll", index => InstallerHarness.Content($"many {index}")),
            modId: "many");
        var unread = harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Unread/Unread.dll"] = BatchFixtures.Epsilon }, modId: "unread");
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var queries = 0;

        var result = BatchFixtures.Apply(
            harness,
            [
                ModBatchRequestEntry.Remove("bulk", "1.0.0", sha),
                BatchFixtures.Add(many),
                ModBatchRequestEntry.Install("unread", "1.0.0", unread.Path, many.Sha256, unread.Size)
            ],
            freeSpace: _ =>
            {
                queries++;
                return long.MaxValue;
            });

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Contains("file operations", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, queries);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    [Fact]
    public void TheEarlyBoundRefusesOnlyWhatTheExactLimitsRefuse()
    {
        BepInExInstaller.RequireBatchBound(ModBatchLimits.MaxOperations, ModBatchLimits.MaxStagedBytes);
        Assert.Contains("file operations", Assert.Throws<InstallationRejectedException>(
            () => BepInExInstaller.RequireBatchBound(ModBatchLimits.MaxOperations + 1, 0)).Message, StringComparison.Ordinal);
        Assert.Contains("2 GiB", Assert.Throws<InstallationRejectedException>(
            () => BepInExInstaller.RequireBatchBound(0, ModBatchLimits.MaxStagedBytes + 1)).Message, StringComparison.Ordinal);
    }

    /// <summary>The minimum of a change is exactly what its plan does when nothing conflicts.</summary>
    [Fact]
    public void TheMinimumWorkOfEveryEntryMatchesItsConflictFreePlan()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.SwitchOfFiveKinds);
        var recorder = new RecordingObserver();
        var state = harness.Store.LoadTarget(harness.TargetId);
        long operations = state.Files.Count(file => file.ModId == "alpha");
        long bytes = 0;
        foreach (var entry in entries.Where(entry => entry.Installs))
        {
            using var package = File.OpenRead(entry.PackagePath!);
            var manifest = new UmodPackageInspector().Inspect(package, entry.ModId, entry.Version!, CancellationToken.None);
            var (entryOperations, entryBytes) = BepInExInstaller.MinimumWork(entry, manifest, state);
            operations += entryOperations;
            bytes += entryBytes;
        }

        Assert.True(BatchFixtures.Apply(harness, entries, recorder).Succeeded);

        var started = recorder.Seen.Where(point => point.Kind == InstallationCheckpointKind.OperationStarted).ToList();
        Assert.Equal(started.Count(point => point.OperationKind != InstallationOperationKind.CreateDirectory), operations);
        Assert.Equal(
            BatchFixtures.BetaV2.Length + BatchFixtures.BetaExtra.Length + BatchFixtures.GammaV1.Length + BatchFixtures.DeltaB.Length + BatchFixtures.Epsilon.Length,
            bytes);
    }

    /// <summary>I4: a single-mod install names its mod by a stable ID, checked before the package is opened.</summary>
    [Theory]
    [InlineData("@cryostation:bepinex-loader")]
    [InlineData("@cryostation:batch")]
    [InlineData("Sample-Mod")]
    [InlineData("sample mod")]
    public void ASingleModInstallWithoutAStableModId_IsRefusedFirst(string modId)
    {
        using var harness = new InstallerHarness();
        var package = harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1());
        var before = BepInExInstallerTransactionTests.Capture(harness);

        var result = harness.Installer().Install(
            new ModInstallationRequest(InstallerHarness.GameId, harness.GameRoot, package.Path, modId, "1.0.0", package.Sha256, package.Size),
            TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal("The requested mod ID or version is not valid.", result.Message);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    /// <summary>Records for a mod without any file in the game folder, written straight into the database.</summary>
    private static void BulkRecords(InstallerHarness harness, string modId, string sha256, int files) =>
        BatchFixtures.ExecuteSql(harness, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"""
            INSERT INTO installed_mods (target_id, mod_id, version, package_sha256) VALUES ('{harness.TargetId}', '{modId}', '1.0.0', '{sha256}');
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {files})
            INSERT INTO owned_files (target_id, path_key, path, mod_id, sha256, size_bytes, object_id)
            SELECT '{harness.TargetId}', 'BULK/F' || i || '.DLL', 'Bulk/f' || i || '.dll', '{modId}', '{sha256}', 1, '1:' || i FROM n;
            """));
}
