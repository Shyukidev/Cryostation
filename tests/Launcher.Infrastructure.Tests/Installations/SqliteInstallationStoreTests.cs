using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;
using Microsoft.Data.Sqlite;

namespace Launcher.Infrastructure.Tests.Installations;

public sealed class SqliteInstallationStoreTests : IDisposable
{
    private const string Target = "inscryption:0000000000000001:0000000000000000000000000000000a";
    private const string Sha = "0000000000000000000000000000000000000000000000000000000000000001";

    private readonly TemporaryDirectory temporary = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        temporary.Dispose();
    }

    [Fact]
    public void MissingDatabaseWithAnExpectedStoreMarkerFailsClosed()
    {
        var databaseDirectory = Directory.CreateDirectory(Path.Combine(temporary.Path, "database")).FullName;
        using (var store = new SqliteInstallationStore(databaseDirectory))
        {
            store.CreateTransaction(Target, "sample-mod", InstallationTransactionKind.Install, null, "1.0.0", []);
        }

        var databasePath = Path.Combine(databaseDirectory, SqliteInstallationStore.DatabaseFileName);
        File.Delete(databasePath);

        Assert.Throws<InstallationStoreMissingException>(() => new SqliteInstallationStore(databaseDirectory));
        Assert.True(File.Exists(Path.Combine(databaseDirectory, SqliteInstallationStore.StoreMarkerFileName)));
    }

    [Fact]
    public void LinkedWorkspaceMustBeRejectedWithoutWritingThroughIt()
    {
        var outside = Directory.CreateDirectory(Path.Combine(temporary.Path, "outside")).FullName;
        var sentinel = Path.Combine(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "unchanged");
        var workspace = Path.Combine(temporary.Path, "workspace-link");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(workspace, outside));

        var error = Record.Exception(() =>
        {
            using var store = new SqliteInstallationStore(workspace);
            using var targetLock = store.AcquireTargetLock(Target);
        });

        Assert.Equal("unchanged", File.ReadAllText(sentinel));
        Assert.Equal(["sentinel.txt"], Directory.GetFileSystemEntries(outside).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.IsType<InstallationFileSystemException>(error);
    }

    [Fact]
    public void ReparsePointInWorkspaceAncestorMustBeRejectedWithoutWritingThroughIt()
    {
        var outside = Directory.CreateDirectory(Path.Combine(temporary.Path, "outside")).FullName;
        var sentinel = Path.Combine(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "unchanged");
        var link = Path.Combine(temporary.Path, "workspace-parent-link");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(link, outside));

        var error = Record.Exception(() =>
        {
            using var store = new SqliteInstallationStore(Path.Combine(link, "workspace"));
        });

        Assert.IsType<InstallationFileSystemException>(error);
        Assert.Equal("unchanged", File.ReadAllText(sentinel));
        Assert.Equal(["sentinel.txt"], Directory.GetFileSystemEntries(outside).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(SqliteInstallationStore.DatabaseFileName)]
    [InlineData(SqliteInstallationStore.DatabaseFileName + "-journal")]
    public void HardLinkedDatabaseFilesMustBeRejectedWithoutChangingTheTarget(string fileName)
    {
        var sentinel = Path.Combine(temporary.Path, "sentinel.txt");
        File.WriteAllText(sentinel, "unchanged");
        var workspace = Directory.CreateDirectory(Path.Combine(temporary.Path, "workspace")).FullName;
        Assert.True(FileSystemLinks.TryCreateHardLink(Path.Combine(workspace, fileName), sentinel));

        var error = Record.Exception(() =>
        {
            using var store = new SqliteInstallationStore(workspace);
        });

        Assert.IsType<InstallationFileSystemException>(error);
        Assert.Equal("unchanged", File.ReadAllText(sentinel));
    }

    [Fact]
    public void ReparsePointLockDirectoryMustBeRejectedWithoutWritingThroughIt()
    {
        var outside = Directory.CreateDirectory(Path.Combine(temporary.Path, "outside")).FullName;
        var sentinel = Path.Combine(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "unchanged");
        var workspace = Directory.CreateDirectory(Path.Combine(temporary.Path, "workspace")).FullName;
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(Path.Combine(workspace, "locks"), outside));

        var error = Record.Exception(() =>
        {
            using var store = new SqliteInstallationStore(workspace);
        });

        Assert.IsType<InstallationFileSystemException>(error);
        Assert.Equal("unchanged", File.ReadAllText(sentinel));
        Assert.Equal(["sentinel.txt"], Directory.GetFileSystemEntries(outside).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void WorkspaceAncestorsAndDatabaseCannotBeSwappedWhileStoreIsOpen()
    {
        var parent = Directory.CreateDirectory(Path.Combine(temporary.Path, "workspace-parent")).FullName;
        var workspace = Directory.CreateDirectory(Path.Combine(parent, "workspace")).FullName;
        var store = new SqliteInstallationStore(workspace);

        AssertBlocked(() => Directory.Move(parent, parent + "-moved"));
        AssertBlocked(() => File.Move(
            Path.Combine(workspace, SqliteInstallationStore.DatabaseFileName),
            Path.Combine(workspace, "database-moved")));

        var transaction = store.CreateTransaction(
            Target, "sample-mod", InstallationTransactionKind.Install, null, "1.0.0", []);
        Assert.Single(store.LoadUnfinishedTransactions(Target));
        store.SetTransactionState(transaction, InstallationTransactionState.RolledBack);
        store.Dispose();

        Assert.True(Directory.Exists(workspace));
        Assert.True(File.Exists(Path.Combine(workspace, SqliteInstallationStore.DatabaseFileName)));
    }

    [Fact]
    public void JournalRoundTripsAndCommitRecordsOwnership()
    {
        using var store = new SqliteInstallationStore(temporary.Path);
        var id = store.CreateTransaction(
            Target,
            "sample-mod",
            InstallationTransactionKind.Install,
            null,
            "1.0.0",
            [
                new InstallationOperation(0, InstallationOperationKind.CreateDirectory, "SampleMod", null, null, null, 0, InstallationOperationStatus.Pending),
                new InstallationOperation(1, InstallationOperationKind.PlaceFile, "SampleMod/Sample.dll", "s1.stage", "obj-1", Sha, 4, InstallationOperationStatus.Pending),
                new InstallationOperation(
                    2,
                    InstallationOperationKind.BackupFile,
                    "winhttp.dll",
                    "b2.bak",
                    new FileSystemObjectId(1, 11).ToString(),
                    Sha,
                    4,
                    InstallationOperationStatus.Pending,
                    RetainBackup: true),
                new InstallationOperation(
                    3,
                    InstallationOperationKind.RestoreOriginalFile,
                    "winhttp.dll",
                    null,
                    new FileSystemObjectId(1, 12).ToString(),
                    Sha,
                    4,
                    InstallationOperationStatus.Pending,
                    SourceTransactionId: 99,
                    SourceWorkspaceName: "b3.bak")
            ]);

        store.SetTransactionState(id, InstallationTransactionState.Applying);
        store.SetOperation(id, 0, InstallationOperationStatus.Done, "dir-1");
        store.SetOperation(id, 1, InstallationOperationStatus.Started, null);
        var unfinished = Assert.Single(store.LoadUnfinishedTransactions(Target));

        Assert.Equal(id, unfinished.Id);
        Assert.Equal(InstallationTransactionState.Applying, unfinished.State);
        Assert.Equal("dir-1", unfinished.Operations[0].ObjectId);
        Assert.Equal(InstallationOperationStatus.Done, unfinished.Operations[0].Status);
        Assert.Equal("obj-1", unfinished.Operations[1].ObjectId);
        Assert.Equal(InstallationOperationStatus.Started, unfinished.Operations[1].Status);
        Assert.True(unfinished.Operations[2].RetainBackup);
        Assert.Equal(99, unfinished.Operations[3].SourceTransactionId);
        Assert.Equal("b3.bak", unfinished.Operations[3].SourceWorkspaceName);
        Assert.Empty(store.LoadUnfinishedTransactions("skul:other"));

        store.Commit(id, new InstallationCommit(
            new InstalledMod("sample-mod", "1.0.0", Sha),
            [new OwnedFile("SampleMod/Sample.dll", "sample-mod", Sha, 4, "obj-1")],
            [new CreatedDirectory("SampleMod", "dir-1")]));

        Assert.Equal(InstallationTransactionState.Committed, Assert.Single(store.LoadUnfinishedTransactions(Target)).State);
        store.SetTransactionState(id, InstallationTransactionState.Completed);
        Assert.Empty(store.LoadUnfinishedTransactions(Target));
        var state = store.LoadTarget(Target);
        Assert.Equal(new InstalledMod("sample-mod", "1.0.0", Sha), Assert.Single(state.Mods));
        Assert.Equal(new OwnedFile("SampleMod/Sample.dll", "sample-mod", Sha, 4, "obj-1"), Assert.Single(state.Files));
        Assert.Equal(new CreatedDirectory("SampleMod", "dir-1"), Assert.Single(state.Directories));

        store.RemoveCreatedDirectory(Target, "samplemod", InstallationPathBase.Plugins);
        Assert.Empty(store.LoadTarget(Target).Directories);
    }

    [Fact]
    public void CommitReplacesTheModsOwnershipAndUninstallRemovesIt()
    {
        using var store = new SqliteInstallationStore(temporary.Path);
        CommitInstall(store, "sample-mod", "1.0.0", "Sample/A.dll", "Sample/B.dll");
        CommitInstall(store, "other-mod", "1.0.0", "Other/C.dll");

        CommitInstall(store, "sample-mod", "2.0.0", "Sample/A.dll", "Sample/D.dll");

        var updated = store.LoadTarget(Target);
        Assert.Equal(new[] { "Other/C.dll", "Sample/A.dll", "Sample/D.dll" }, updated.Files.Select(file => file.Path));
        Assert.Equal("2.0.0", updated.Mods.Single(mod => mod.ModId == "sample-mod").Version);

        var uninstall = store.CreateTransaction(Target, "sample-mod", InstallationTransactionKind.Uninstall, "2.0.0", null, []);
        store.SetTransactionState(uninstall, InstallationTransactionState.Applying);
        store.Commit(uninstall, new InstallationCommit(null, [], []));

        var remaining = store.LoadTarget(Target);
        Assert.Equal("other-mod", Assert.Single(remaining.Mods).ModId);
        Assert.Equal("Other/C.dll", Assert.Single(remaining.Files).Path);
    }

    [Fact]
    public void CommitCannotClaimAPathOwnedByAnotherModOrCommitTwice()
    {
        using var store = new SqliteInstallationStore(temporary.Path);
        CommitInstall(store, "other-mod", "1.0.0", "Shared/Plugin.dll");
        var id = store.CreateTransaction(Target, "sample-mod", InstallationTransactionKind.Install, null, "1.0.0", []);

        Assert.Throws<InvalidOperationException>(() => store.Commit(id, new InstallationCommit(new InstalledMod("sample-mod", "1.0.0", Sha), [], [])));
        store.SetTransactionState(id, InstallationTransactionState.Applying);
        Assert.Throws<SqliteException>(() => store.Commit(id, new InstallationCommit(
            new InstalledMod("sample-mod", "1.0.0", Sha),
            [new OwnedFile("shared/PLUGIN.dll", "sample-mod", Sha, 1, "obj")],
            [])));
        Assert.Throws<InvalidOperationException>(() => store.Commit(id, new InstallationCommit(
            new InstalledMod("sample-mod", "1.0.0", Sha),
            [new OwnedFile("Sample/Plugin.dll", "other-mod", Sha, 1, "obj")],
            [])));

        var state = store.LoadTarget(Target);
        Assert.Equal("other-mod", Assert.Single(state.Mods).ModId);
        Assert.Equal("other-mod", Assert.Single(state.Files).ModId);
        Assert.Equal(InstallationTransactionState.Applying, store.LoadUnfinishedTransactions(Target).Single(transaction => transaction.Id == id).State);
    }

    [Fact]
    public void TargetLocksAreExclusiveAcrossStoreInstances()
    {
        using var first = new SqliteInstallationStore(temporary.Path);
        using var second = new SqliteInstallationStore(temporary.Path);

        using (first.AcquireTargetLock(Target))
        {
            Assert.Throws<InstallationTargetBusyException>(() => first.AcquireTargetLock(Target));
            Assert.Throws<InstallationTargetBusyException>(() => second.AcquireTargetLock(Target));
            using (second.AcquireTargetLock("skul:other"))
            {
            }
        }

        using (second.AcquireTargetLock(Target))
        {
        }
    }

    [Fact]
    public void DataPersistsAcrossInstancesAndNewerSchemasAreRejected()
    {
        using (var store = new SqliteInstallationStore(temporary.Path))
        {
            CommitInstall(store, "sample-mod", "1.0.0", "Sample/A.dll");
        }

        using (var reopened = new SqliteInstallationStore(temporary.Path))
        {
            Assert.Equal("Sample/A.dll", Assert.Single(reopened.LoadTarget(Target).Files).Path);
        }

        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(temporary.Path, SqliteInstallationStore.DatabaseFileName),
            Pooling = false
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version = 7;";
            command.ExecuteNonQuery();
        }

        Assert.Throws<InvalidOperationException>(() => new SqliteInstallationStore(temporary.Path).Dispose());
    }

    [Fact]
    public void SchemaV1MigratesAdditivelyAndLoaderOwnershipRemainsSeparateFromMods()
    {
        using (var store = new SqliteInstallationStore(temporary.Path))
        {
            CommitInstall(store, "sample-mod", "1.0.0", "Sample/A.dll");
        }

        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(temporary.Path, SqliteInstallationStore.DatabaseFileName),
            Pooling = false
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                DROP TABLE transaction_mods;
                ALTER TABLE transactions DROP COLUMN format;
                DROP TABLE loader_owned_files;
                DROP TABLE loader_installations;
                DROP TABLE transaction_operations;
                CREATE TABLE transaction_operations (
                    transaction_id INTEGER NOT NULL REFERENCES transactions (id),
                    sequence INTEGER NOT NULL,
                    kind TEXT NOT NULL,
                    path TEXT NOT NULL,
                    workspace_name TEXT NULL,
                    object_id TEXT NULL,
                    sha256 TEXT NULL,
                    size_bytes INTEGER NOT NULL,
                    status TEXT NOT NULL,
                    PRIMARY KEY (transaction_id, sequence)
                );
                PRAGMA user_version = 1;
                """;
            command.ExecuteNonQuery();
        }

        using var migrated = new SqliteInstallationStore(temporary.Path);
        Assert.Equal("Sample/A.dll", Assert.Single(migrated.LoadTarget(Target).Files).Path);
        Assert.Null(migrated.LoadLoaderInstallation(Target));

        var transactionId = migrated.CreateTransaction(
            Target,
            IBepInExLoaderStore.TransactionOwnerId,
            InstallationTransactionKind.Install,
            null,
            "5.4.23.6",
            []);
        migrated.SetTransactionState(transactionId, InstallationTransactionState.Applying);
        migrated.CommitLoader(
            transactionId,
            new BepInExLoaderInstallation(
                "5.4.23.6",
                Sha,
                [new BepInExLoaderOwnedFile(
                    "BepInEx/core/BepInEx.dll",
                    Sha,
                    4,
                    new FileSystemObjectId(1, 10).ToString(),
                    new BepInExLoaderOriginalFileBackup(
                        transactionId,
                        "b1.bak",
                        Sha,
                        4,
                        new FileSystemObjectId(1, 11).ToString()))]));

        Assert.Equal("sample-mod", Assert.Single(migrated.LoadTarget(Target).Mods).ModId);
        var ownedFile = Assert.Single(migrated.LoadLoaderInstallation(Target)!.Files);
        Assert.Equal("BepInEx/core/BepInEx.dll", ownedFile.Path);
        Assert.Equal(transactionId, ownedFile.OriginalBackup!.TransactionId);
        Assert.Equal("b1.bak", ownedFile.OriginalBackup.WorkspaceName);
    }

    private static void CommitInstall(SqliteInstallationStore store, string modId, string version, params string[] paths)
    {
        var id = store.CreateTransaction(Target, modId, InstallationTransactionKind.Install, null, version, []);
        store.SetTransactionState(id, InstallationTransactionState.Applying);
        store.Commit(id, new InstallationCommit(
            new InstalledMod(modId, version, Sha),
            paths.Select(path => new OwnedFile(path, modId, Sha, 1, "obj-" + path)).ToArray(),
            []));
        store.SetTransactionState(id, InstallationTransactionState.Completed);
    }

    private static void AssertBlocked(Action action)
    {
        var exception = Record.Exception(action);
        Assert.True(exception is IOException or UnauthorizedAccessException,
            $"Expected the operation to be blocked but it {(exception is null ? "succeeded" : "threw " + exception.GetType().Name)}.");
    }
}
