using System.Globalization;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;
using Microsoft.Data.Sqlite;

namespace Launcher.Infrastructure.Tests.Installations;

/// <summary>
/// Schema v5 of ADR 0015 (section 4): the <c>base</c> column, the v4 migration in one SQLite
/// transaction (which a new store continues to v6, see <see cref="SqliteInstallationStoreSchemaV6Tests"/>),
/// and the fail-closed reading of rows whose base is invalid.
/// </summary>
public sealed class SqliteInstallationStoreSchemaV5Tests : IDisposable
{
    /// <summary>
    /// Turns a v5 database back into the exact v4 layout (as a v4 launcher left it): the two
    /// rebuilt tables without <c>base</c> and the v4 primary keys, and no <c>base</c> operation column.
    /// Run with foreign keys off, outside the store.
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

    private const string Target = "0000000000000001:0000000000000000000000000000000a";
    private const string ShaA = "000000000000000000000000000000000000000000000000000000000000000a";
    private const string ShaB = "000000000000000000000000000000000000000000000000000000000000000b";

    private static readonly string[] MigratedTables = ["owned_files", "created_directories", "transaction_operations"];

    private readonly TemporaryDirectory temporary = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        temporary.Dispose();
    }

    [Fact]
    public void ANewDatabaseHasTheBaseInThePrimaryKeys()
    {
        using (var store = new SqliteInstallationStore(temporary.Path))
        {
            CommitInstall(store, "alpha", "Alpha/A.dll");
        }

        Assert.Equal(6L, Scalar("PRAGMA user_version;"));
        Assert.Equal(2L, Scalar("SELECT pk FROM pragma_table_info('owned_files') WHERE name = 'base';"));
        Assert.Equal(3L, Scalar("SELECT pk FROM pragma_table_info('owned_files') WHERE name = 'path_key';"));
        Assert.Equal(2L, Scalar("SELECT pk FROM pragma_table_info('created_directories') WHERE name = 'base';"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('transaction_operations') WHERE name = 'base';"));
        Assert.Equal("plugins", Text("SELECT base FROM owned_files;"));
        Assert.Equal("plugins", Text("SELECT base FROM created_directories;"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name LIKE '%_v5' OR name LIKE '%_v4';"));
    }

    /// <summary>
    /// A v4 database with installed mods and an unfinished single-mod, loader and batch transaction
    /// migrates with every value unchanged and every row in the plugins base, so each journal keeps
    /// its meaning for the recovery that follows.
    /// </summary>
    [Fact]
    public void Version4MigratesWithEveryRowKeepingItsMeaning()
    {
        InstallationTargetState target;
        IReadOnlyList<InstallationTransaction> unfinished;
        using (var store = new SqliteInstallationStore(temporary.Path))
        {
            CommitInstall(store, "alpha", "Alpha/A.dll", "Alpha/B.dll");
            CommitInstall(store, "beta", "patchers/Beta.dll");
            WriteUnfinishedTransactions(store);
            target = store.LoadTarget(Target);
            unfinished = store.LoadUnfinishedTransactions(Target);
        }

        Assert.Equal(3, unfinished.Count);
        RebuildAsVersion4();
        Assert.Equal(4L, Scalar("PRAGMA user_version;"));
        Assert.All(MigratedTables, table => Assert.Equal(0L, Scalar($"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = 'base';")));
        var before = MigratedTables.ToDictionary(table => table, table => Dump(table, withoutBase: false));

        using var migrated = new SqliteInstallationStore(temporary.Path);

        Assert.Equal(6L, Scalar("PRAGMA user_version;"));
        foreach (var table in MigratedTables)
        {
            Assert.Equal(before[table], Dump(table, withoutBase: true));
            Assert.Equal(0L, Scalar($"SELECT COUNT(*) FROM {table} WHERE base IS NOT 'plugins';"));
        }

        var state = migrated.LoadTarget(Target);
        Assert.Equal(target.Mods, state.Mods);
        Assert.Equal(target.Files, state.Files);
        Assert.Equal(target.Directories, state.Directories);
        var rows = migrated.LoadUnfinishedTransactions(Target);
        Assert.Equal(unfinished.Count, rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            Assert.Equal(
                (unfinished[i].Id, unfinished[i].ModId, unfinished[i].Kind, unfinished[i].FromVersion, unfinished[i].ToVersion, unfinished[i].State, unfinished[i].Format),
                (rows[i].Id, rows[i].ModId, rows[i].Kind, rows[i].FromVersion, rows[i].ToVersion, rows[i].State, rows[i].Format));
            Assert.Equal(unfinished[i].Operations, rows[i].Operations);
            Assert.Equal(unfinished[i].BatchMods, rows[i].BatchMods);
        }

        Assert.Contains(rows, row => row.Format == InstallationTransaction.BatchFormat);
        Assert.Contains(rows, row => row.ModId == IBepInExLoaderStore.TransactionOwnerId);
    }

    /// <summary>
    /// A failure inside the migration, after <c>owned_files</c> was already rebuilt, rolls the whole
    /// migration back: the database stays v4 with its exact schema and rows, and the store refuses to open.
    /// </summary>
    [Fact]
    public void AFailureInsideTheMigrationLeavesVersion4Intact()
    {
        using (var store = new SqliteInstallationStore(temporary.Path))
        {
            CommitInstall(store, "alpha", "Alpha/A.dll");
            WriteUnfinishedTransactions(store);
        }

        RebuildAsVersion4();
        // A table of that name makes the second CREATE TABLE of the migration fail.
        Execute("CREATE TABLE created_directories_v5 (unexpected INTEGER);");
        var schema = SchemaText();
        var rows = MigratedTables.ToDictionary(table => table, table => Dump(table, withoutBase: false));

        Assert.Throws<SqliteException>(() => new SqliteInstallationStore(temporary.Path).Dispose());

        Assert.Equal(4L, Scalar("PRAGMA user_version;"));
        Assert.Equal(schema, SchemaText());
        Assert.All(MigratedTables, table => Assert.Equal(rows[table], Dump(table, withoutBase: false)));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name = 'owned_files_v5';"));

        Execute("DROP TABLE created_directories_v5;");
        using var migrated = new SqliteInstallationStore(temporary.Path);
        Assert.Equal(6L, Scalar("PRAGMA user_version;"));
        Assert.Equal("Alpha/A.dll", Assert.Single(migrated.LoadTarget(Target).Files).Path);
    }

    [Fact]
    public void ADatabaseOfANewerVersionIsRefusedAndLeftAsItIs()
    {
        using (var store = new SqliteInstallationStore(temporary.Path))
        {
            CommitInstall(store, "alpha", "Alpha/A.dll");
        }

        Execute("PRAGMA user_version = 7;");
        var schema = SchemaText();

        var error = Assert.Throws<InvalidOperationException>(() => new SqliteInstallationStore(temporary.Path).Dispose());

        Assert.Equal("The installation database was created by a newer version.", error.Message);
        Assert.Equal(7L, Scalar("PRAGMA user_version;"));
        Assert.Equal(schema, SchemaText());
    }

    /// <summary>
    /// Ownership rows: an invalid base (unknown value, other case, another storage class, or a
    /// <c>bepinex</c> path that is not a patcher path of the row's mod, phase-1 review L1) is a damaged
    /// record and makes every read of the target's records fail closed, without a path in the message.
    /// A valid patcher row is read with the <see cref="InstallationPathBase.BepInEx"/> base (ADR 0015 phase 2).
    /// </summary>
    [Theory]
    [InlineData("owned_files", "'other'", "Alpha/A.dll", null)]
    [InlineData("owned_files", "'Plugins'", "Alpha/A.dll", null)]
    [InlineData("owned_files", "''", "Alpha/A.dll", null)]
    [InlineData("owned_files", "CAST('plugins' AS BLOB)", "Alpha/A.dll", null)]
    [InlineData("owned_files", "'plugins'", "../Alpha/A.dll", null)]
    [InlineData("owned_files", "'plugins'", "Alpha\\A.dll", null)]
    [InlineData("owned_files", "'bepinex'", "Alpha/A.dll", null)]
    [InlineData("owned_files", "'bepinex'", "plugins/Alpha/A.dll", null)]
    [InlineData("owned_files", "'bepinex'", "core/BepInEx.dll", null)]
    [InlineData("owned_files", "'bepinex'", "patchersx/alpha/A.dll", null)]
    [InlineData("owned_files", "'bepinex'", "patchers/../core/BepInEx.dll", null)]
    [InlineData("owned_files", "'bepinex'", "patchers/x.dll", null)]
    [InlineData("owned_files", "'bepinex'", "patcher\u017f/alpha/A.dll", null)]
    [InlineData("owned_files", "'bepinex'", "PATCHERS/alpha/A.dll", null)]
    [InlineData("owned_files", "'bepinex'", "Patchers/alpha/A.dll", null)]
    [InlineData("owned_files", "'bepinex'", "patchers/beta/A.dll", null)]
    [InlineData("owned_files", "'bepinex'", "patchers/ALPHA/A.dll", null)]
    [InlineData("owned_files", "'bepinex'", "patchers/alpha/A.txt", null)]
    [InlineData("owned_files", "'bepinex'", "patchers/alpha", null)]
    [InlineData("owned_files", "'bepinex'", "patchers", null)]
    [InlineData("owned_files", "'bepinex'", "patchers/alpha/A.dll", "patchers/alpha/A.dll")]
    [InlineData("owned_files", "'bepinex'", "patchers/alpha/sub/A.DLL", "patchers/alpha/sub/A.DLL")]
    [InlineData("created_directories", "'other'", "Alpha", null)]
    [InlineData("created_directories", "'bepinex'", "config", null)]
    [InlineData("created_directories", "'bepinex'", "patchers/", null)]
    [InlineData("created_directories", "'bepinex'", "patchers/../core", null)]
    [InlineData("created_directories", "'bepinex'", "PATCHERS", null)]
    [InlineData("created_directories", "'bepinex'", "patchers/Not An Id", null)]
    [InlineData("created_directories", "'bepinex'", "patchers", "patchers")]
    [InlineData("created_directories", "'bepinex'", "patchers/alpha", "patchers/alpha")]
    [InlineData("created_directories", "'bepinex'", "patchers/alpha/sub", "patchers/alpha/sub")]
    public void AnOwnershipRowIsReadOnlyWithAValidBaseForItsPath(string table, string baseSql, string path, string? readAs)
    {
        using var store = new SqliteInstallationStore(temporary.Path);
        CommitInstall(store, "alpha", "Alpha/A.dll");
        Execute(string.Create(
            CultureInfo.InvariantCulture,
            $"PRAGMA ignore_check_constraints = ON; UPDATE {table} SET base = {baseSql}, path = '{path}', path_key = upper('{path}');"));

        if (readAs is null)
        {
            var error = Assert.Throws<InvalidDataException>(() => store.LoadTarget(Target));
            Assert.Equal("An installation record has an invalid path base.", error.Message);
            Assert.DoesNotContain(path, error.Message, StringComparison.OrdinalIgnoreCase);
            return;
        }

        var state = store.LoadTarget(Target);
        if (table == "owned_files")
        {
            Assert.Equal((readAs, InstallationPathBase.BepInEx), (Assert.Single(state.Files).Path, state.Files[0].Base));
        }
        else
        {
            Assert.Equal((readAs, InstallationPathBase.BepInEx), (Assert.Single(state.Directories).Path, state.Directories[0].Base));
        }
    }

    /// <summary>
    /// Journal rows: an operation with an invalid base, or a patcher path that does not fit the
    /// operation's mod and kind, makes its transaction malformed, which the resolver keeps as found
    /// (RecoveryRequired) instead of completing or rolling it back. A valid patcher placement reads back.
    /// </summary>
    [Theory]
    [InlineData("'other'", null, false)]
    [InlineData("'Plugins'", null, false)]
    [InlineData("CAST('plugins' AS BLOB)", null, false)]
    [InlineData("NULL", null, false)]
    [InlineData("'bepinex'", null, false)]
    [InlineData("'bepinex'", "patchers/beta/A.dll", false)]
    [InlineData("'bepinex'", "patchers/x.dll", false)]
    [InlineData("'bepinex'", "patchers/../core/BepInEx.dll", false)]
    [InlineData("'bepinex'", "PATCHERS/alpha/A.dll", false)]
    [InlineData("'bepinex'", "patchers/alpha", false)]
    [InlineData("'bepinex'", "patchers/alpha/A.dll", true)]
    public void AJournalOperationIsReadOnlyWithAValidBaseForItsPathAndMod(string baseSql, string? path, bool readable)
    {
        using var store = new SqliteInstallationStore(temporary.Path);
        var id = store.CreateTransaction(Target, "alpha", InstallationTransactionKind.Install, null, "1.0.0",
        [
            new InstallationOperation(1, InstallationOperationKind.PlaceFile, "Alpha/A.dll", "s1.stage", null, ShaA, 1, InstallationOperationStatus.Pending)
        ]);
        Assert.Equal(InstallationTransaction.SingleFormat, Assert.Single(store.LoadUnfinishedTransactions(Target)).Format);
        var notNull = baseSql == "NULL" ? RebuildOperationsWithoutNotNullOnBase : string.Empty;
        Execute(string.Create(
            CultureInfo.InvariantCulture,
            $"PRAGMA ignore_check_constraints = ON; {notNull} UPDATE transaction_operations SET base = {baseSql}{(path is null ? string.Empty : $", path = '{path}'")} WHERE transaction_id = {id};"));

        var row = Assert.Single(store.LoadUnfinishedTransactions(Target));

        Assert.Equal(id, row.Id);
        Assert.Equal(readable ? InstallationTransaction.SingleFormat : InstallationTransaction.MalformedFormat, row.Format);
        if (readable)
        {
            Assert.Equal((path, InstallationPathBase.BepInEx), (Assert.Single(row.Operations).Path, row.Operations[0].Base));
        }
    }

    [Theory]
    [InlineData(null, null, nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.Invalid))]
    [InlineData("plugins", "Alpha/A.dll", nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.Plugins))]
    [InlineData("plugins", "patchers/Alpha.dll", nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.Plugins))]
    [InlineData("plugins", "../Alpha.dll", nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.Invalid))]
    [InlineData("plugins", "", nameof(StoredRowKind.Directory), null, nameof(StoredPathBase.Invalid))]
    [InlineData("plugins", "Alpha/./A.dll", nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.Invalid))]
    [InlineData("bepinex", "patchers", nameof(StoredRowKind.Directory), null, nameof(StoredPathBase.BepInExPatchers))]
    [InlineData("bepinex", "patchers", nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.Invalid))]
    [InlineData("bepinex", "patchers/alpha", nameof(StoredRowKind.Directory), null, nameof(StoredPathBase.BepInExPatchers))]
    [InlineData("bepinex", "patchers/alpha", nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.Invalid))]
    [InlineData("bepinex", "patchers/alpha/A.dll", nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.BepInExPatchers))]
    [InlineData("bepinex", "patchers/alpha/A.dll", nameof(StoredRowKind.File), "beta", nameof(StoredPathBase.Invalid))]
    [InlineData("bepinex", "patchers/alpha/A.dll", nameof(StoredRowKind.File), null, nameof(StoredPathBase.Invalid))]
    [InlineData("bepinex", "patchers/alpha/A.pdb", nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.Invalid))]
    [InlineData("bepinex", "patchers/x.dll", nameof(StoredRowKind.File), "x.dll", nameof(StoredPathBase.Invalid))]
    [InlineData("bepinex", "patchers/../core/BepInEx.dll", nameof(StoredRowKind.File), "..", nameof(StoredPathBase.Invalid))]
    [InlineData("bepinex", "Patchers/alpha/A.dll", nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.Invalid))]
    [InlineData("bepinex", "PATCHERS/alpha/A.dll", nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.Invalid))]
    [InlineData("bepinex", "plugins/Alpha/A.dll", nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.Invalid))]
    [InlineData("bepinex", "core/BepInEx.dll", nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.Invalid))]
    [InlineData("bepinex", "patchersx", nameof(StoredRowKind.Directory), null, nameof(StoredPathBase.Invalid))]
    [InlineData("bepinex", "patcher/alpha/A.dll", nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.Invalid))]
    [InlineData("bepinex", "patchers/Alpha", nameof(StoredRowKind.Directory), null, nameof(StoredPathBase.Invalid))]
    [InlineData("bepinex", "", nameof(StoredRowKind.Directory), null, nameof(StoredPathBase.Invalid))]
    [InlineData("bepinex", null, nameof(StoredRowKind.Directory), null, nameof(StoredPathBase.Invalid))]
    [InlineData("BepInEx", "patchers/alpha/A.dll", nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.Invalid))]
    [InlineData("Plugins", "Alpha/A.dll", nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.Invalid))]
    [InlineData("plugins ", "Alpha/A.dll", nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.Invalid))]
    [InlineData("", "Alpha/A.dll", nameof(StoredRowKind.File), "alpha", nameof(StoredPathBase.Invalid))]
    public void ClassifiesEveryStoredBase(string? baseText, string? path, string kind, string? modId, string expected) =>
        Assert.Equal(expected, SqliteInstallationStore.ClassifyBase(baseText, path, Enum.Parse<StoredRowKind>(kind), modId).ToString());

    /// <summary>The long-s component that ToUpperInvariant folds to "PATCHERS" is not the patchers folder (L1).</summary>
    [Fact]
    public void AComponentThatOnlyFoldsToPatchersIsNotThePatchersFolder() =>
        Assert.Equal(
            StoredPathBase.Invalid,
            SqliteInstallationStore.ClassifyBase("bepinex", "patcher\u017f/alpha/A.dll", StoredRowKind.File, "alpha"));

    /// <summary>
    /// The primary keys include the base, and removing a created directory of one base never removes a
    /// row of the same key in the other base.
    /// </summary>
    [Fact]
    public void RemovingACreatedDirectoryTouchesOnlyItsBase()
    {
        using var store = new SqliteInstallationStore(temporary.Path);
        var id = store.CreateTransaction(Target, "alpha", InstallationTransactionKind.Install, null, "1.0.0", []);
        store.SetTransactionState(id, InstallationTransactionState.Applying);
        store.Commit(id, new InstallationCommit(
            new InstalledMod("alpha", "1.0.0", ShaA),
            [
                new OwnedFile("patchers/A.dll", "alpha", ShaA, 1, "obj-a"),
                new OwnedFile("patchers/alpha/A.dll", "alpha", ShaB, 1, "obj-b", InstallationPathBase.BepInEx)
            ],
            [new CreatedDirectory("patchers", "dir-plugins"), new CreatedDirectory("patchers", "dir-bepinex", InstallationPathBase.BepInEx)]));

        store.RemoveCreatedDirectory(Target, "patchers", InstallationPathBase.Plugins);

        Assert.Equal("bepinex", Text("SELECT group_concat(base) FROM created_directories;"));
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM owned_files;"));

        store.RemoveCreatedDirectory(Target, "patchers", InstallationPathBase.BepInEx);

        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM created_directories;"));
        Assert.Equal(
            [("patchers/A.dll", InstallationPathBase.Plugins), ("patchers/alpha/A.dll", InstallationPathBase.BepInEx)],
            store.LoadTarget(Target).Files.Select(file => (file.Path, file.Base)).Order());
    }

    /// <summary>Rebuilds <c>transaction_operations</c> without NOT NULL on <c>base</c>, as a database written by something else could be.</summary>
    private const string RebuildOperationsWithoutNotNullOnBase =
        """
        CREATE TABLE loose_operations AS SELECT * FROM transaction_operations;
        DROP TABLE transaction_operations;
        ALTER TABLE loose_operations RENAME TO transaction_operations;
        """;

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

    /// <summary>An unfinished single-mod update, loader install and batch, at different checkpoints.</summary>
    private static void WriteUnfinishedTransactions(SqliteInstallationStore store)
    {
        var single = store.CreateTransaction(Target, "alpha", InstallationTransactionKind.Update, "1.0.0", "2.0.0",
        [
            new InstallationOperation(1, InstallationOperationKind.BackupFile, "Alpha/A.dll", "b1.bak", "obj-Alpha/A.dll", ShaA, 1, InstallationOperationStatus.Pending),
            new InstallationOperation(2, InstallationOperationKind.PlaceFile, "Alpha/A.dll", "s2.stage", "staged", ShaB, 1, InstallationOperationStatus.Pending)
        ]);
        store.SetTransactionState(single, InstallationTransactionState.Applying);
        store.SetOperation(single, 1, InstallationOperationStatus.Done, null);
        store.SetOperation(single, 2, InstallationOperationStatus.Started, null);

        var loader = store.CreateTransaction(Target, IBepInExLoaderStore.TransactionOwnerId, InstallationTransactionKind.Install, null, "5.4.23.6",
        [
            new InstallationOperation(1, InstallationOperationKind.CreateDirectory, "BepInEx", "d1.dir", null, null, 0, InstallationOperationStatus.Pending)
        ]);
        store.SetTransactionState(loader, InstallationTransactionState.Applying);
        store.SetOperation(loader, 1, InstallationOperationStatus.Done, "loader-dir");

        var batch = store.CreateBatchTransaction(
            Target,
            [new BatchTransactionMod("gamma", ModBatchEntryRole.Install, null, null, "1.0.0", ShaB, false)],
            [new InstallationOperation(1, InstallationOperationKind.PlaceFile, "Gamma/G.dll", "s1.stage", null, ShaB, 1, InstallationOperationStatus.Pending, ModId: "gamma")]);
        store.SetTransactionState(batch, InstallationTransactionState.Applying);
    }

    private void RebuildAsVersion4() => Execute("PRAGMA foreign_keys = OFF; BEGIN; " + RebuildAsVersion4Sql + " COMMIT;");

    /// <summary>Every row of a table with each value's storage class, optionally without the base column.</summary>
    private List<string> Dump(string table, bool withoutBase)
    {
        using var connection = Open(SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM {table} ORDER BY rowid;";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add(string.Join(" | ", Enumerable.Range(0, reader.FieldCount)
                .Where(index => !(withoutBase && reader.GetName(index) == "base"))
                .Select(index => $"{reader.GetName(index)}={reader.GetValue(index).GetType().Name}:{Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture)}")));
        }

        rows.Sort(StringComparer.Ordinal);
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
