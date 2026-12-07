using System.Globalization;
using System.Text.Json.Nodes;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;
using Microsoft.Data.Sqlite;

namespace Launcher.Installers.Tests;

/// <summary>
/// ADR 0015 phase 1 at the installer boundary: a v2 package without a <c>patchers</c> file installs
/// exactly like v1, and interrupted journals written by a v4 store migrate (through v5 to v6) untouched
/// and are recovered by a new process. The phase-1 refusal of <c>patchers</c> files was lifted in
/// phase 2; <see cref="PatcherPackagePhase2Tests"/> covers their placement.
/// </summary>
public sealed class PatcherPackagePhase1Tests
{
    private const string PatcherSource = "patchers/Sample.Preloader.dll";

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

    /// <summary>A v2 package: the given plugin files plus one preloader under <c>patchers/&lt;modId&gt;/</c>.</summary>
    internal static TestPackage PatcherPackage(
        InstallerHarness harness,
        string version,
        Dictionary<string, byte[]> plugins,
        string modId = InstallerHarness.ModId)
    {
        var preloader = InstallerHarness.Content($"{modId} preloader {version}");
        return harness.Package(
            version,
            plugins,
            manifest =>
            {
                manifest["schemaVersion"] = 2;
                manifest["files"]!.AsArray().Add(new JsonObject
                {
                    ["source"] = PatcherSource,
                    ["root"] = "patchers",
                    ["destination"] = $"{modId}/Sample.Preloader.dll",
                    ["sizeBytes"] = preloader.Length,
                    ["sha256"] = InstallerHarness.Sha256(preloader)
                });
            },
            modId,
            new Dictionary<string, byte[]> { [PatcherSource] = preloader });
    }

    /// <summary>A v2 manifest whose files all use the plugins root (named or by default) installs exactly as v1 does.</summary>
    [Fact]
    public void AV2PackageWithoutPatchersInstallsExactlyLikeV1()
    {
        using var v1 = new InstallerHarness();
        using var v2 = new InstallerHarness();
        var files = BepInExInstallerLifecycleTests.Version1();

        var first = v1.Install(v1.Package("1.0.0", files));
        var second = v2.Install(v2.Package("1.0.0", files, manifest =>
        {
            manifest["schemaVersion"] = 2;
            manifest["files"]![0]!["root"] = "plugins";
        }));

        Assert.True(first.Succeeded, first.Message);
        Assert.True(second.Succeeded, second.Message);
        Assert.Equal(BatchFixtures.Content(v1.SnapshotGame()), BatchFixtures.Content(v2.SnapshotGame()));
        Assert.Equal(
            v1.Store.LoadTarget(v1.TargetId).Files.Select(file => (file.Path, file.ModId, file.Sha256, file.SizeBytes)),
            v2.Store.LoadTarget(v2.TargetId).Files.Select(file => (file.Path, file.ModId, file.Sha256, file.SizeBytes)));
        Assert.Equal(
            v1.Store.LoadTarget(v1.TargetId).Directories.Select(directory => directory.Path),
            v2.Store.LoadTarget(v2.TargetId).Directories.Select(directory => directory.Path));
    }

    [Theory]
    [InlineData(Scenario.Update, Traits = new[] { "Category", "Slow" })]
    [InlineData(Scenario.Uninstall)]
    public async Task AnUnfinishedV4SingleModJournalAtEveryBoundary_IsMigratedUntouchedAndRecovered(Scenario scenario)
    {
        List<InstallationCheckpoint> points;
        SortedDictionary<string, (string Kind, string? Sha256)> completed;
        using (var probe = new InstallerHarness())
        {
            BepInExInstallerTransactionTests.Prepare(probe, scenario);
            var recorder = new RecordingObserver();
            Assert.True(BepInExInstallerTransactionTests.Run(probe, scenario, recorder).Succeeded);
            points = recorder.Seen.Where(point => Boundaries.Contains(point.Kind)).ToList();
            completed = BatchFixtures.Content(probe.SnapshotGame());
        }

        foreach (var point in points)
        {
            using var harness = new InstallerHarness();
            BepInExInstallerTransactionTests.Prepare(harness, scenario);
            var before = BepInExInstallerTransactionTests.Capture(harness);
            var arguments = scenario == Scenario.Update
                ? CrashHost.Install(harness, harness.Package("2.0.0", BepInExInstallerLifecycleTests.Version2()))
                : CrashHost.Uninstall(harness);
            try
            {
                await CrashHost.KillAtAsync(arguments, CrashHost.Spec(point), CrashHost.Blocked(point));
                var interrupted = Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
                MigrateFromVersion4(harness, interrupted);

                Assert.Equal(InstallationOutcome.Succeeded, await CrashHost.RunAsync(CrashHost.Recover(harness)));
                if (point.Kind == InstallationCheckpointKind.Committed)
                {
                    Assert.Equal(completed, BatchFixtures.Content(harness.SnapshotGame()));
                    harness.AssertWorkspaceClean();
                }
                else if (point.Kind == InstallationCheckpointKind.DirectoryStagedBeforeIdentity)
                {
                    Assert.Equal(before.Tree, harness.SnapshotGame());
                    Assert.Equal(before.State.Files, harness.Store.LoadTarget(harness.TargetId).Files);
                    Assert.Empty(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
                }
                else
                {
                    BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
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
    [Trait("Category", "Slow")]
    public async Task AnUnfinishedV4BatchAtEveryBoundary_IsMigratedUntouchedAndRecovered()
    {
        List<InstallationCheckpoint> points;
        SortedDictionary<string, (string Kind, string? Sha256)> completed;
        List<string> completedMods;
        using (var probe = new InstallerHarness())
        {
            var recorder = new RecordingObserver();
            Assert.True(BatchFixtures.Apply(probe, BatchFixtures.Prepare(probe, BatchScenario.TwoAdds), recorder).Succeeded);
            points = recorder.Seen.Where(point => Boundaries.Contains(point.Kind)).ToList();
            completed = BatchFixtures.Content(probe.SnapshotGame());
            completedMods = BatchFixtures.Mods(probe);
        }

        Assert.Contains(points, point => point.Kind == InstallationCheckpointKind.Committed);
        foreach (var point in points)
        {
            using var harness = new InstallerHarness();
            var entries = BatchFixtures.Prepare(harness, BatchScenario.TwoAdds);
            var before = BepInExInstallerTransactionTests.Capture(harness);
            try
            {
                await CrashHost.KillAtAsync(BatchFixtures.Arguments(harness, entries), CrashHost.Spec(point), CrashHost.Blocked(point));
                var interrupted = Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
                Assert.Equal(InstallationTransaction.BatchFormat, interrupted.Format);
                MigrateFromVersion4(harness, interrupted);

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
                        Assert.Equal(before.Tree, harness.SnapshotGame());
                        Assert.Equal(before.State.Files, harness.Store.LoadTarget(harness.TargetId).Files);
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
                throw new Xunit.Sdk.XunitException($"[{point.Kind} {point.Sequence}] {exception.Message}");
            }
        }
    }

    /// <summary>
    /// Rebuilds the database as a v4 store left it, opens a current store over it, and proves that the
    /// interrupted row reads back exactly as it was written, with every operation in the plugins base.
    /// </summary>
    internal static void MigrateFromVersion4(InstallerHarness harness, InstallationTransaction interrupted)
    {
        BatchJournalTests.RebuildAsVersion4(harness);
        Assert.Equal((4L, true, true), BatchJournalTests.Schema(harness));
        Assert.Equal(0L, Scalar(harness, "SELECT COUNT(*) FROM pragma_table_info('transaction_operations') WHERE name = 'base';"));

        using var migrated = new SqliteInstallationStore(harness.Workspace);
        Assert.Equal((6L, true, true), BatchJournalTests.Schema(harness));
        var row = Assert.Single(migrated.LoadUnfinishedTransactions(harness.TargetId));
        Assert.Equal(
            (interrupted.Id, interrupted.ModId, interrupted.Kind, interrupted.FromVersion, interrupted.ToVersion, interrupted.State, interrupted.Format),
            (row.Id, row.ModId, row.Kind, row.FromVersion, row.ToVersion, row.State, row.Format));
        Assert.Equal(interrupted.Operations, row.Operations);
        Assert.Equal(interrupted.BatchMods, row.BatchMods);
        Assert.Equal(0L, Scalar(harness, "SELECT COUNT(*) FROM transaction_operations WHERE base IS NOT 'plugins';"));
        Assert.Equal(0L, Scalar(harness, "SELECT COUNT(*) FROM owned_files WHERE base IS NOT 'plugins';"));
        Assert.Equal(0L, Scalar(harness, "SELECT COUNT(*) FROM created_directories WHERE base IS NOT 'plugins';"));
    }

    private static long Scalar(InstallerHarness harness, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(harness.Workspace, SqliteInstallationStore.DatabaseFileName),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
