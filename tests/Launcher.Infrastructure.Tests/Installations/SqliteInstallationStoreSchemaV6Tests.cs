using System.Globalization;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;
using Microsoft.Data.Sqlite;

namespace Launcher.Infrastructure.Tests.Installations;

/// <summary>
/// Schema v6 of ADR 0015 phase 2 (phase-1 security review L3): the v5 layout, entered in one SQLite
/// transaction, refused by a launcher limited to v5, and the store's refusal to write any record it
/// would refuse to read back (L1).
/// </summary>
public sealed class SqliteInstallationStoreSchemaV6Tests : IDisposable
{
    private const string Target = "0000000000000001:0000000000000000000000000000000a";
    private const string ShaA = "000000000000000000000000000000000000000000000000000000000000000a";
    private const string ShaB = "000000000000000000000000000000000000000000000000000000000000000b";

    private static readonly string[] Tables =
        ["installed_mods", "owned_files", "created_directories", "transactions", "transaction_operations", "transaction_mods"];

    private readonly TemporaryDirectory temporary = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        temporary.Dispose();
    }

    [Fact]
    public void ANewDatabaseIsCreatedAtVersion6()
    {
        using (new SqliteInstallationStore(temporary.Path))
        {
        }

        Assert.Equal(6L, Scalar("PRAGMA user_version;"));
        Assert.Equal(6, SqliteInstallationStore.CurrentSchemaVersion);
    }

    /// <summary>
    /// A v5 database (the layout is unchanged, so it is this build's database marked v5) with installed
    /// mods and an unfinished single-mod, loader and batch transaction becomes v6 with every row and
    /// every journal unchanged.
    /// </summary>
    [Fact]
    public void Version5MigratesWithEveryRowUnchanged()
    {
        InstallationTargetState target;
        IReadOnlyList<InstallationTransaction> unfinished;
        using (var store = new SqliteInstallationStore(temporary.Path))
        {
            CommitInstall(store, "alpha", "Alpha/A.dll", "Alpha/B.dll");
            WriteUnfinishedTransactions(store);
            target = store.LoadTarget(Target);
            unfinished = store.LoadUnfinishedTransactions(Target);
        }

        Execute("PRAGMA user_version = 5;");
        var schema = SchemaText();
        var rows = Tables.ToDictionary(table => table, Dump);

        using var migrated = new SqliteInstallationStore(temporary.Path);

        Assert.Equal(6L, Scalar("PRAGMA user_version;"));
        Assert.Equal(schema, SchemaText());
        Assert.All(Tables, table => Assert.Equal(rows[table], Dump(table)));
        var state = migrated.LoadTarget(Target);
        Assert.Equal(target.Files, state.Files);
        Assert.Equal(target.Directories, state.Directories);
        var after = migrated.LoadUnfinishedTransactions(Target);
        Assert.Equal(3, after.Count);
        for (var i = 0; i < after.Count; i++)
        {
            Assert.Equal(unfinished[i].Format, after[i].Format);
            Assert.Equal(unfinished[i].Operations, after[i].Operations);
            Assert.Equal(unfinished[i].BatchMods, after[i].BatchMods);
        }
    }

    /// <summary>
    /// A phase-1 launcher never wrote a <c>bepinex</c> row. A v5 database that has one is refused
    /// inside the migration's transaction, which leaves the database at v5 exactly as it was.
    /// </summary>
    [Theory]
    [InlineData("owned_files")]
    [InlineData("created_directories")]
    [InlineData("transaction_operations")]
    public void AVersion5DatabaseWithABepInExRowIsRefusedAndLeftAtVersion5(string table)
    {
        using (var store = new SqliteInstallationStore(temporary.Path))
        {
            CommitInstall(store, "alpha", "Alpha/A.dll");
            WriteUnfinishedTransactions(store);
        }

        Execute(string.Create(
            CultureInfo.InvariantCulture,
            $"PRAGMA user_version = 5; UPDATE {table} SET base = 'bepinex' WHERE rowid = (SELECT MIN(rowid) FROM {table});"));
        var schema = SchemaText();
        var rows = Tables.ToDictionary(item => item, Dump);

        var error = Assert.Throws<InvalidOperationException>(() => new SqliteInstallationStore(temporary.Path).Dispose());

        Assert.Equal("The installation database has records that its version could not have written.", error.Message);
        Assert.Equal(5L, Scalar("PRAGMA user_version;"));
        Assert.Equal(schema, SchemaText());
        Assert.All(Tables, item => Assert.Equal(rows[item], Dump(item)));
    }

    /// <summary>
    /// The refusal rule of a launcher limited to v5 (ADR 0015 phase 1: <c>schemaVersion &gt; 5</c> is
    /// "created by a newer version") applied to the database this build writes: it is refused. This
    /// build reads v6 and refuses v7.
    /// </summary>
    [Fact]
    public void ALauncherLimitedToVersion5RefusesTheDatabaseThisBuildWrites()
    {
        using (var store = new SqliteInstallationStore(temporary.Path))
        {
            CommitPatcher(store);
        }

        var written = checked((int)Scalar("PRAGMA user_version;"));

        var phase1 = Assert.Throws<InvalidOperationException>(() => SqliteInstallationStore.RequireReadableSchemaVersion(written, 5));
        Assert.Equal("The installation database was created by a newer version.", phase1.Message);
        SqliteInstallationStore.RequireReadableSchemaVersion(written, SqliteInstallationStore.CurrentSchemaVersion);
        Assert.Throws<InvalidOperationException>(() => SqliteInstallationStore.RequireReadableSchemaVersion(7, SqliteInstallationStore.CurrentSchemaVersion));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM owned_files WHERE base = 'bepinex';"));
    }

    /// <summary>The canonical store writes the base and the lowercase <c>patchers</c> form, and reads both back.</summary>
    [Fact]
    public void PatcherRecordsAreWrittenAndReadWithTheirBase()
    {
        using var store = new SqliteInstallationStore(temporary.Path);

        CommitPatcher(store);

        var state = store.LoadTarget(Target);
        Assert.Equal(
            [("Alpha/A.dll", InstallationPathBase.Plugins), ("patchers/alpha/A.Preloader.dll", InstallationPathBase.BepInEx)],
            state.Files.Select(file => (file.Path, file.Base)).Order());
        Assert.Equal(
            [("Alpha", InstallationPathBase.Plugins), ("patchers", InstallationPathBase.BepInEx), ("patchers/alpha", InstallationPathBase.BepInEx)],
            state.Directories.Select(directory => (directory.Path, directory.Base)).Order());
        Assert.Equal("bepinex|PATCHERS/ALPHA/A.PRELOADER.DLL|patchers/alpha/A.Preloader.dll", Text("SELECT base || '|' || path_key || '|' || path FROM owned_files WHERE base = 'bepinex';"));
    }

    /// <summary>
    /// Nothing is written that this store would refuse to read back (L1): commits and journals with a
    /// patcher path of another mod, outside <c>patchers</c>, in another letter case, not a DLL, or a
    /// patcher row in the loader's journal are refused and change nothing.
    /// </summary>
    [Theory]
    [InlineData("patchers/beta/A.dll", false)]
    [InlineData("patchers/x.dll", false)]
    [InlineData("PATCHERS/alpha/A.dll", false)]
    [InlineData("patchers/alpha/A.txt", false)]
    [InlineData("core/BepInEx.dll", false)]
    [InlineData("patchers/../core", true)]
    [InlineData("config", true)]
    [InlineData("patchers/Alpha", true)]
    public void ARecordThisStoreCouldNotReadBackIsNeverWritten(string path, bool directory)
    {
        using var store = new SqliteInstallationStore(temporary.Path);
        var id = store.CreateTransaction(Target, "alpha", InstallationTransactionKind.Install, null, "1.0.0", []);
        store.SetTransactionState(id, InstallationTransactionState.Applying);
        var before = Tables.ToDictionary(table => table, Dump);
        var commit = directory
            ? new InstallationCommit(new InstalledMod("alpha", "1.0.0", ShaA), [], [new CreatedDirectory(path, "dir", InstallationPathBase.BepInEx)])
            : new InstallationCommit(new InstalledMod("alpha", "1.0.0", ShaA), [new OwnedFile(path, "alpha", ShaA, 1, "obj", InstallationPathBase.BepInEx)], []);
        var operation = new InstallationOperation(
            1,
            directory ? InstallationOperationKind.CreateDirectory : InstallationOperationKind.PlaceFile,
            path,
            directory ? "d1.dir" : "s1.stage",
            null,
            directory ? null : ShaA,
            directory ? 0 : 1,
            InstallationOperationStatus.Pending,
            Base: InstallationPathBase.BepInEx);

        Assert.Throws<InvalidOperationException>(() => store.Commit(id, commit));
        Assert.Throws<InvalidOperationException>(() => store.CreateTransaction(Target, "alpha", InstallationTransactionKind.Install, null, "1.0.0", [operation]));
        Assert.Throws<InvalidOperationException>(() => store.CreateBatchTransaction(
            Target,
            [new BatchTransactionMod("alpha", ModBatchEntryRole.Install, null, null, "1.0.0", ShaA, false)],
            [operation with { ModId = "alpha" }]));

        Assert.All(Tables, table => Assert.Equal(before[table], Dump(table)));
    }

    [Fact]
    public void TheLoaderJournalNeverHoldsAPatcherOperation()
    {
        using var store = new SqliteInstallationStore(temporary.Path);
        var operation = new InstallationOperation(
            1, InstallationOperationKind.CreateDirectory, "patchers", "d1.dir", null, null, 0, InstallationOperationStatus.Pending, Base: InstallationPathBase.BepInEx);

        Assert.Throws<InvalidOperationException>(() => store.CreateTransaction(Target, IBepInExLoaderStore.TransactionOwnerId, InstallationTransactionKind.Install, null, "5.4.23", [operation]));

        var id = store.CreateTransaction(Target, IBepInExLoaderStore.TransactionOwnerId, InstallationTransactionKind.Install, null, "5.4.23",
            [operation with { Base = InstallationPathBase.Plugins, Path = "BepInEx" }]);
        Execute(string.Create(CultureInfo.InvariantCulture, $"UPDATE transaction_operations SET base = 'bepinex', path = 'patchers' WHERE transaction_id = {id};"));

        Assert.Equal(InstallationTransaction.MalformedFormat, Assert.Single(store.LoadUnfinishedTransactions(Target)).Format);
    }

    private static void CommitPatcher(SqliteInstallationStore store)
    {
        var id = store.CreateTransaction(Target, "alpha", InstallationTransactionKind.Install, null, "1.0.0",
        [
            new InstallationOperation(1, InstallationOperationKind.CreateDirectory, "patchers", "d1.dir", null, null, 0, InstallationOperationStatus.Pending, Base: InstallationPathBase.BepInEx),
            new InstallationOperation(2, InstallationOperationKind.CreateDirectory, "patchers/alpha", "d2.dir", null, null, 0, InstallationOperationStatus.Pending, Base: InstallationPathBase.BepInEx),
            new InstallationOperation(3, InstallationOperationKind.PlaceFile, "patchers/alpha/A.Preloader.dll", "s3.stage", null, ShaB, 1, InstallationOperationStatus.Pending, Base: InstallationPathBase.BepInEx)
        ]);
        store.SetTransactionState(id, InstallationTransactionState.Applying);
        store.Commit(id, new InstallationCommit(
            new InstalledMod("alpha", "1.0.0", ShaA),
            [
                new OwnedFile("Alpha/A.dll", "alpha", ShaA, 1, "obj-a"),
                new OwnedFile("patchers/alpha/A.Preloader.dll", "alpha", ShaB, 1, "obj-p", InstallationPathBase.BepInEx)
            ],
            [
                new CreatedDirectory("Alpha", "dir-a"),
                new CreatedDirectory("patchers", "dir-p", InstallationPathBase.BepInEx),
                new CreatedDirectory("patchers/alpha", "dir-pa", InstallationPathBase.BepInEx)
            ]));
        store.SetTransactionState(id, InstallationTransactionState.Completed);
    }

    private static void CommitInstall(SqliteInstallationStore store, string modId, params string[] paths)
    {
        var id = store.CreateTransaction(Target, modId, InstallationTransactionKind.Install, null, "1.0.0", []);
        store.SetTransactionState(id, InstallationTransactionState.Applying);
        store.Commit(id, new InstallationCommit(
            new InstalledMod(modId, "1.0.0", ShaA),
            paths.Select(path => new OwnedFile(path, modId, ShaA, 1, "obj-" + path)).ToArray(),
            [new CreatedDirectory(paths[0].Split('/')[0], "dir-" + modId)]));
        store.SetTransactionState(id, InstallationTransactionState.Completed);
    }

    private static void WriteUnfinishedTransactions(SqliteInstallationStore store)
    {
        var single = store.CreateTransaction(Target, "alpha", InstallationTransactionKind.Update, "1.0.0", "2.0.0",
        [
            new InstallationOperation(1, InstallationOperationKind.BackupFile, "Alpha/A.dll", "b1.bak", "obj-Alpha/A.dll", ShaA, 1, InstallationOperationStatus.Pending),
            new InstallationOperation(2, InstallationOperationKind.PlaceFile, "Alpha/A.dll", "s2.stage", "staged", ShaB, 1, InstallationOperationStatus.Pending)
        ]);
        store.SetTransactionState(single, InstallationTransactionState.Applying);
        store.SetOperation(single, 1, InstallationOperationStatus.Done, null);

        var loader = store.CreateTransaction(Target, IBepInExLoaderStore.TransactionOwnerId, InstallationTransactionKind.Install, null, "5.4.23.6",
        [
            new InstallationOperation(1, InstallationOperationKind.CreateDirectory, "BepInEx", "d1.dir", null, null, 0, InstallationOperationStatus.Pending)
        ]);
        store.SetTransactionState(loader, InstallationTransactionState.Applying);

        var batch = store.CreateBatchTransaction(
            Target,
            [new BatchTransactionMod("gamma", ModBatchEntryRole.Install, null, null, "1.0.0", ShaB, false)],
            [new InstallationOperation(1, InstallationOperationKind.PlaceFile, "Gamma/G.dll", "s1.stage", null, ShaB, 1, InstallationOperationStatus.Pending, ModId: "gamma")]);
        store.SetTransactionState(batch, InstallationTransactionState.Applying);
    }

    private List<string> Dump(string table)
    {
        using var connection = Open(SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM {table} ORDER BY rowid;";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add(string.Join(" | ", Enumerable.Range(0, reader.FieldCount)
                .Select(index => $"{reader.GetName(index)}={reader.GetValue(index).GetType().Name}:{Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture)}")));
        }

        return rows;
    }

    private string SchemaText()
    {
        using var connection = Open(SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT group_concat(type || ':' || name || ':' || coalesce(sql, ''), char(10)) FROM (SELECT * FROM sqlite_master ORDER BY type, name);";
        return (string)command.ExecuteScalar()!;
    }

    private SqliteConnection Open(SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(temporary.Path, SqliteInstallationStore.DatabaseFileName),
            Mode = mode,
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private void Execute(string sql)
    {
        using var connection = Open(SqliteOpenMode.ReadWrite);
        using (var mode = connection.CreateCommand())
        {
            mode.CommandText = "PRAGMA journal_mode = TRUNCATE;";
            mode.ExecuteScalar();
        }

        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private long Scalar(string sql)
    {
        using var connection = Open(SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private string? Text(string sql)
    {
        using var connection = Open(SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() as string;
    }
}
