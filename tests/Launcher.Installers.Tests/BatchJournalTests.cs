using System.Globalization;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;
using Microsoft.Data.Sqlite;

namespace Launcher.Installers.Tests;

/// <summary>
/// Journal format 2 and schema v4 (ADR 0013 section 3 and 10): an interrupted format-1 journal
/// written by a v3 launcher migrates untouched and is recovered by the unchanged resolver at every
/// checkpoint, and a malformed batch row is never completed or rolled back.
/// </summary>
public sealed class BatchJournalTests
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

    /// <summary>
    /// Turns a v5 database back into the exact v4 layout (ADR 0015 undone): the two rebuilt tables
    /// without <c>base</c> and with the v4 primary keys, and no <c>base</c> operation column.
    /// The same text as <c>SqliteInstallationStoreSchemaV5Tests.RebuildAsVersion4Sql</c>.
    /// </summary>
    internal const string RebuildAsVersion4Sql =
        """
        CREATE TABLE owned_files_v4 (
            target_id TEXT NOT NULL,
            path_key TEXT NOT NULL,
            path TEXT NOT NULL,
            mod_id TEXT NOT NULL,
            sha256 TEXT NOT NULL,
            size_bytes INTEGER NOT NULL,
            object_id TEXT NOT NULL,
            PRIMARY KEY (target_id, path_key),
            FOREIGN KEY (target_id, mod_id) REFERENCES installed_mods (target_id, mod_id)
        );
        INSERT INTO owned_files_v4 SELECT target_id, path_key, path, mod_id, sha256, size_bytes, object_id FROM owned_files;
        DROP TABLE owned_files;
        ALTER TABLE owned_files_v4 RENAME TO owned_files;
        CREATE TABLE created_directories_v4 (
            target_id TEXT NOT NULL,
            path_key TEXT NOT NULL,
            path TEXT NOT NULL,
            object_id TEXT NOT NULL,
            PRIMARY KEY (target_id, path_key)
        );
        INSERT INTO created_directories_v4 SELECT target_id, path_key, path, object_id FROM created_directories;
        DROP TABLE created_directories;
        ALTER TABLE created_directories_v4 RENAME TO created_directories;
        ALTER TABLE transaction_operations DROP COLUMN base;
        PRAGMA user_version = 4;
        """;

    /// <summary>Rebuilds the database to the v4 schema with <c>user_version = 4</c>, as a v4 launcher left it.</summary>
    internal static void RebuildAsVersion4(InstallerHarness harness) =>
        BatchFixtures.ExecuteSql(harness, "PRAGMA foreign_keys = OFF; BEGIN; " + RebuildAsVersion4Sql + " COMMIT;");

    /// <summary>Rebuilds the database to the v3 schema with <c>user_version = 3</c>, as a v3 launcher left it.</summary>
    internal static void RebuildAsVersion3(InstallerHarness harness) =>
        BatchFixtures.ExecuteSql(
            harness,
            "PRAGMA foreign_keys = OFF; BEGIN; " + RebuildAsVersion4Sql + " COMMIT;" +
            """
            PRAGMA foreign_keys = OFF;
            BEGIN;
            DROP TABLE transaction_mods;
            ALTER TABLE transaction_operations DROP COLUMN mod_id;
            ALTER TABLE transactions DROP COLUMN format;
            PRAGMA user_version = 3;
            COMMIT;
            """);

    internal static (long UserVersion, bool HasFormat, bool HasBatchMods) Schema(InstallerHarness harness)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(harness.Workspace, SqliteInstallationStore.DatabaseFileName),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        connection.Open();
        long Scalar(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        return (
            Scalar("PRAGMA user_version;"),
            Scalar("SELECT COUNT(*) FROM pragma_table_info('transactions') WHERE name = 'format';") == 1,
            Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'transaction_mods';") == 1);
    }

    [Theory]
    [InlineData(Scenario.Update, Traits = new[] { "Category", "Slow" })]
    [InlineData(Scenario.Uninstall)]
    public async Task AnUnfinishedV3JournalAtEveryBoundary_IsMigratedUntouchedAndRecovered(Scenario scenario)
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
                RebuildAsVersion3(harness);
                Assert.Equal((3L, false, false), Schema(harness));

                using (var migrated = new SqliteInstallationStore(harness.Workspace))
                {
                    Assert.Equal((6L, true, true), Schema(harness));
                    var row = Assert.Single(migrated.LoadUnfinishedTransactions(harness.TargetId));
                    Assert.Equal(
                        (interrupted.Id, interrupted.ModId, interrupted.Kind, interrupted.FromVersion, interrupted.ToVersion, interrupted.State),
                        (row.Id, row.ModId, row.Kind, row.FromVersion, row.ToVersion, row.State));
                    Assert.Equal(InstallationTransaction.SingleFormat, row.Format);
                    Assert.Empty(row.BatchMods);
                    Assert.Equal(interrupted.Operations, row.Operations);
                    Assert.All(row.Operations, operation => Assert.Null(operation.ModId));
                }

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

    /// <summary>
    /// A batch killed before its commit, then its journal row damaged: recovery neither completes
    /// nor rolls it back. The row, its state and every file stay exactly as found.
    /// </summary>
    [Theory]
    [InlineData("DELETE FROM transaction_mods WHERE transaction_id = {0};")]
    [InlineData("UPDATE transaction_operations SET mod_id = 'gamma' WHERE transaction_id = {0} AND sequence = 1;")]
    [InlineData("UPDATE transaction_operations SET mod_id = NULL WHERE transaction_id = {0} AND sequence = 1;")]
    [InlineData("UPDATE transactions SET mod_id = 'alpha' WHERE id = {0};")]
    [InlineData("UPDATE transactions SET mod_id = '@cryostation:bepinex-loader' WHERE id = {0};")]
    [InlineData("UPDATE transactions SET format = 1 WHERE id = {0};")]
    [InlineData("UPDATE transactions SET format = 3 WHERE id = {0};")]
    [InlineData("UPDATE transactions SET kind = 'Install' WHERE id = {0};")]
    [InlineData("UPDATE transaction_mods SET release_absent = 1 WHERE transaction_id = {0} AND mod_id = 'alpha';")]
    // L1: values the store cannot read exactly are a malformed row, never an exception.
    [InlineData("UPDATE transaction_mods SET role = 'Uninstall' WHERE transaction_id = {0} AND mod_id = 'alpha';")]
    [InlineData("UPDATE transaction_mods SET role = 'install' WHERE transaction_id = {0} AND mod_id = 'alpha';")]
    [InlineData(RoleColumnWithoutNotNull + "UPDATE transaction_mods SET role = NULL WHERE transaction_id = {0} AND mod_id = 'alpha';")]
    [InlineData("UPDATE transaction_mods SET release_absent = 2 WHERE transaction_id = {0} AND mod_id = 'alpha';")]
    [InlineData("UPDATE transactions SET kind = '3' WHERE id = {0};")]
    [InlineData("UPDATE transactions SET kind = 'Bogus' WHERE id = {0};")]
    [InlineData("UPDATE transactions SET kind = 'Install,Uninstall' WHERE id = {0};")]
    [InlineData("UPDATE transactions SET kind = 'batch' WHERE id = {0};")]
    [InlineData("UPDATE transactions SET format = 'x' WHERE id = {0};")]
    [InlineData("UPDATE transaction_operations SET kind = '3' WHERE transaction_id = {0} AND sequence = 1;")]
    [InlineData("UPDATE transaction_operations SET status = 'Bogus' WHERE transaction_id = {0} AND sequence = 1;")]
    [InlineData("UPDATE transaction_operations SET size_bytes = 'big' WHERE transaction_id = {0} AND sequence = 1;")]
    // Security follow-up (c): a BLOB of the same characters is not text; a sequence past int.MaxValue is never truncated.
    [InlineData("UPDATE transactions SET mod_id = CAST(mod_id AS BLOB) WHERE id = {0};")]
    [InlineData("UPDATE transaction_mods SET mod_id = CAST(mod_id AS BLOB) WHERE transaction_id = {0} AND mod_id = 'alpha';")]
    [InlineData("UPDATE transaction_operations SET sequence = 2147483649 WHERE transaction_id = {0} AND sequence = 1;")]
    // L4: only the shape the store writes for a batch is acted on.
    [InlineData("UPDATE transaction_operations SET kind = 'RestoreOriginalFile' WHERE transaction_id = {0} AND sequence = 1;")]
    [InlineData("UPDATE transaction_operations SET retain_backup = 1 WHERE transaction_id = {0} AND sequence = 1;")]
    [InlineData("UPDATE transaction_operations SET source_transaction_id = {0} WHERE transaction_id = {0} AND sequence = 1;")]
    [InlineData("UPDATE transaction_operations SET source_workspace_name = 'b1.bak' WHERE transaction_id = {0} AND sequence = 1;")]
    [InlineData("UPDATE transaction_operations SET kind = 'BackupFile' WHERE transaction_id = {0} AND sequence = 1;")]
    [InlineData("UPDATE transaction_mods SET to_version = 'not a version' WHERE transaction_id = {0} AND mod_id = 'alpha';")]
    [InlineData("UPDATE transaction_mods SET from_version = '1.0.0', from_package_sha256 = to_package_sha256 WHERE transaction_id = {0} AND mod_id = 'alpha';")]
    public async Task AMalformedBatchRow_IsRecoveryRequiredAndKeptAsFound(string damage)
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.TwoAdds);
        await CrashHost.KillAtAsync(BatchFixtures.Arguments(harness, entries), "BeforeCommit", "BLOCKED BeforeCommit -1");
        var interrupted = Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
        BatchFixtures.ExecuteSql(harness, string.Format(CultureInfo.InvariantCulture, damage, interrupted.Id));
        var damaged = BatchFixtures.JournalDump(harness, interrupted.Id);
        var tree = harness.SnapshotGame();
        var workspace = InstallerHarness.Snapshot(BatchFixtures.TransactionDirectory(harness, interrupted.Id));

        var outcome = harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot).Outcome;
        var batch = BatchFixtures.Apply(harness, entries);

        Assert.Equal(InstallationOutcome.RecoveryRequired, outcome);
        Assert.Equal(InstallationOutcome.RecoveryRequired, batch.Outcome);
        Assert.Equal(InstallationOutcome.RecoveryRequired, BatchFixtures.Check(harness, entries).Outcome);
        // The read-only paths see an unfinished row as well, and none of them throws.
        var fileSystem = new WindowsInstallationFileSystem();
        Assert.Equal(
            VerificationStatus.RecoveryPending,
            new BepInExInstallationVerifier(fileSystem, harness.Store, harness.Store).VerifyMod(InstallerHarness.GameId, harness.GameRoot, "alpha", TestContext.Current.CancellationToken).Status);
        Assert.Equal(
            BepInExLoaderState.RecoveryRequired,
            new BepInExLoaderInstaller(fileSystem, harness.Store, harness.Store, TestWorkspace.Verify(harness.Workspace), BepInExLoaderArchitecture.X64).GetStatus(InstallerHarness.GameId, harness.GameRoot).State);
        Assert.Equal(InstallationOutcome.RecoveryRequired, harness.Installer().Uninstall(
            new ModUninstallationRequest(InstallerHarness.GameId, harness.GameRoot, "alpha"), TestContext.Current.CancellationToken).Outcome);
        var row = Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
        Assert.Equal(interrupted.Id, row.Id);
        Assert.Equal(InstallationTransactionState.Applying, row.State);
        Assert.Equal(tree, harness.SnapshotGame());
        Assert.Equal(workspace, InstallerHarness.Snapshot(BatchFixtures.TransactionDirectory(harness, interrupted.Id)));
        Assert.Empty(harness.Store.LoadTarget(harness.TargetId).Mods);
        Assert.Equal(damaged, BatchFixtures.JournalDump(harness, interrupted.Id));
    }

    /// <summary>Rebuilds <c>transaction_mods</c> without its NOT NULL on <c>role</c>, as a database written by something else could be.</summary>
    private const string RoleColumnWithoutNotNull =
        """
        CREATE TABLE loose_mods (
            transaction_id INTEGER NOT NULL REFERENCES transactions (id),
            mod_id TEXT NOT NULL,
            role TEXT NULL,
            from_version TEXT NULL,
            from_package_sha256 TEXT NULL,
            to_version TEXT NULL,
            to_package_sha256 TEXT NULL,
            release_absent INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (transaction_id, mod_id)
        );
        INSERT INTO loose_mods SELECT * FROM transaction_mods;
        DROP TABLE transaction_mods;
        ALTER TABLE loose_mods RENAME TO transaction_mods;
        """;

    [Fact]
    public void ASingleModRowWithBatchEvidence_IsRecoveryRequired()
    {
        using var harness = new InstallerHarness();
        var id = harness.Store.CreateTransaction(harness.TargetId, "alpha", InstallationTransactionKind.Install, null, "1.0.0", []);
        BatchFixtures.ExecuteSql(harness, string.Create(CultureInfo.InvariantCulture,
            $"INSERT INTO transaction_mods (transaction_id, mod_id, role, to_version, to_package_sha256) VALUES ({id}, 'alpha', 'Install', '1.0.0', '{new string('a', 64)}');"));

        Assert.Equal(InstallationOutcome.RecoveryRequired, harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot).Outcome);
        Assert.Equal(InstallationTransactionState.Preparing, Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId)).State);
    }

    /// <summary>
    /// Security follow-up (b): a format-1 row names a stable mod ID or the loader's owner ID. Any
    /// other owner (letter case, a path, an unknown reserved name, the batch owner) is a malformed
    /// row: recovery neither completes nor rolls it back, and every operation stays blocked.
    /// </summary>
    [Theory]
    [InlineData("Alpha")]
    [InlineData("alpha/../beta")]
    [InlineData("@cryostation:other")]
    [InlineData("@cryostation:batch")]
    [InlineData("")]
    public void AFormat1RowWhoseOwnerIsNotAStableIdOrTheLoader_IsRecoveryRequiredAndKeptAsFound(string owner)
    {
        using var harness = new InstallerHarness();
        var id = harness.Store.CreateTransaction(harness.TargetId, "alpha", InstallationTransactionKind.Install, null, "1.0.0", []);
        harness.Store.SetTransactionState(id, InstallationTransactionState.Applying);
        BatchFixtures.ExecuteSql(harness, string.Create(CultureInfo.InvariantCulture,
            $"UPDATE transactions SET mod_id = '{owner}' WHERE id = {id};"));
        var damaged = BatchFixtures.JournalDump(harness, id);
        var tree = harness.SnapshotGame();

        Assert.Equal(InstallationOutcome.RecoveryRequired, harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot).Outcome);
        Assert.Equal(InstallationOutcome.RecoveryRequired, harness.Installer().Uninstall(
            new ModUninstallationRequest(InstallerHarness.GameId, harness.GameRoot, "alpha"), TestContext.Current.CancellationToken).Outcome);
        var row = Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
        Assert.Equal((id, InstallationTransactionState.Applying), (row.Id, row.State));
        Assert.Equal(damaged, BatchFixtures.JournalDump(harness, id));
        Assert.Equal(tree, harness.SnapshotGame());
        Assert.Empty(harness.Store.LoadTarget(harness.TargetId).Mods);
    }

    /// <summary>The same row naming a stable mod ID is recovered (rolled back) as before.</summary>
    [Fact]
    public void AFormat1RowNamingAStableModId_IsRecovered()
    {
        using var harness = new InstallerHarness();
        var id = harness.Store.CreateTransaction(harness.TargetId, "alpha", InstallationTransactionKind.Install, null, "1.0.0", []);
        harness.Store.SetTransactionState(id, InstallationTransactionState.Applying);

        Assert.Equal(InstallationOutcome.Succeeded, harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot).Outcome);
        Assert.Empty(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
    }

    [Fact]
    public void ABatchRowRollsBackRelativeToThePluginFolderNeverTheGameRoot()
    {
        using var harness = new InstallerHarness();
        var entries = BatchFixtures.Prepare(harness, BatchScenario.TwoAdds);
        // A file at the game root with the same relative path as a placement must never be taken for it.
        Directory.CreateDirectory(Path.Combine(harness.GameRoot, "Alpha"));
        File.WriteAllBytes(Path.Combine(harness.GameRoot, "Alpha", "Alpha.dll"), BatchFixtures.AlphaV1);
        var before = BepInExInstallerTransactionTests.Capture(harness);

        var result = BatchFixtures.Apply(harness, entries, new CheckpointAction(InstallationCheckpointKind.BeforeCommit, _ => throw new IOException("Injected failure.")));

        Assert.Equal(InstallationOutcome.RolledBack, result.Outcome);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
        Assert.False(File.Exists(harness.PluginPath("Alpha/Alpha.dll")));
        Assert.True(File.Exists(Path.Combine(harness.GameRoot, "Alpha", "Alpha.dll")));
    }
}
