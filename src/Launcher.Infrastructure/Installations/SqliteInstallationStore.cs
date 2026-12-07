using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Launcher.Catalog;
using Launcher.Core.Catalog;
using Launcher.Core.Installations;
using Microsoft.Data.Sqlite;

namespace Launcher.Infrastructure.Installations;

/// <summary>
/// Ownership records and the installation journal in a stable launcher-owned database directory.
/// Every write is a fully synchronous SQLite transaction.
/// </summary>
public sealed class SqliteInstallationStore : IInstallationStore, IBepInExLoaderStore, IDisposable
{
    public const string DatabaseFileName = "installations.db";
    public const string StoreMarkerFileName = "installations.db.expected";

    /// <summary>
    /// Schema v6 (ADR 0015 phase 2): the layout of v5, and rows in the <see cref="BepInExBase"/> base may
    /// exist. A phase-1 launcher (v5) therefore refuses the whole database as newer instead of
    /// reading it row by row.
    /// </summary>
    internal const int CurrentSchemaVersion = 6;

    /// <summary>
    /// Schema v5 (ADR 0015, section 4): a mod path in <c>owned_files</c>, <c>created_directories</c> and
    /// <c>transaction_operations</c> is relative to <c>BepInEx\plugins</c> (<see cref="PluginsBase"/>) or
    /// to the <c>BepInEx</c> folder (<see cref="BepInExBase"/>, first component <c>patchers</c>).
    /// </summary>
    internal const string PluginsBase = "plugins";

    /// <inheritdoc cref="PluginsBase"/>
    internal const string BepInExBase = "bepinex";

    private const string PatchersComponent = "patchers";
    private const string InvalidBaseMessage = "An installation record has an invalid path base.";
    private const string InvalidWriteMessage = "An installation record to be written has an invalid path or base.";
    private const int SharingViolation = 32;
    private const int LockViolation = 33;

    private readonly SqliteConnection _connection;
    private readonly DatabaseGuards _database;
    private readonly Lock _gate = new();
    private bool _disposed;

    public SqliteInstallationStore(string databaseDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(databaseDirectory);
        if (!Path.IsPathFullyQualified(databaseDirectory))
        {
            throw new ArgumentException("The database directory must be a fully qualified path.", nameof(databaseDirectory));
        }

        var fullDatabasePath = Path.GetFullPath(databaseDirectory);
        _database = DatabaseGuards.Open(fullDatabasePath);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(fullDatabasePath, DatabaseFileName),
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5,
            Pooling = false
        }.ToString();
        _connection = new SqliteConnection(connectionString);
        try
        {
            _connection.Open();

            // A process killed inside a write transaction leaves a hot journal. SQLite rolls it back
            // on the first read, before journal_mode can take effect, and in the default delete mode
            // it would then delete the journal, which the held guard (no delete sharing) refuses:
            // every start would fail. In exclusive locking mode SQLite finishes a rolled-back journal
            // in place (zeroed header) instead, so recovery happens while every guard stays held.
            // This must be the first statement: any other statement may read the database first.
            if (!string.Equals(ExecuteScalar("PRAGMA locking_mode = EXCLUSIVE;"), "exclusive", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The installation database could not recover its journal in place.");
            }

            // The first read, still in exclusive mode: a hot journal is rolled back here, never later.
            ExecuteScalar("PRAGMA schema_version;");

            Execute("PRAGMA foreign_keys = ON; PRAGMA synchronous = FULL;");
            var journalMode = ExecuteScalar("PRAGMA journal_mode = TRUNCATE;");
            if (!string.Equals(journalMode, "truncate", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The installation database could not use its guarded truncate journal.");
            }

            // Back to normal locking; the next access (the schema check below) releases the lock.
            if (!string.Equals(ExecuteScalar("PRAGMA locking_mode = NORMAL;"), "normal", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The installation database could not leave exclusive locking.");
            }

            InitializeSchema();
            _database.EnsureExpectedMarker();
        }
        catch
        {
            _connection.Dispose();
            _database.Dispose();
            throw;
        }
    }

    public IDisposable AcquireTargetLock(string targetId)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetId);
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(targetId))) + ".lock";
        try
        {
            return _database.Locks.OpenOrCreateExclusiveFile(name);
        }
        catch (InstallationFileSystemException exception) when (exception.Kind == FileSystemErrorKind.InUse)
        {
            throw new InstallationTargetBusyException("Another installation operation is using this target.", exception);
        }
        catch (IOException exception) when ((exception.HResult & 0xFFFF) is SharingViolation or LockViolation)
        {
            throw new InstallationTargetBusyException("Another installation operation is using this target.", exception);
        }
    }

    public InstallationTargetState LoadTarget(string targetId)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetId);
        lock (_gate)
        {
            ThrowIfDisposed();
            var mods = new List<InstalledMod>();
            using (var command = Command(
                "SELECT mod_id, version, package_sha256 FROM installed_mods WHERE target_id = $target ORDER BY mod_id;",
                ("$target", targetId)))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    mods.Add(new InstalledMod(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
                }
            }

            var files = new List<OwnedFile>();
            using (var command = Command(
                "SELECT path, mod_id, sha256, size_bytes, object_id, base FROM owned_files WHERE target_id = $target ORDER BY base, path_key;",
                ("$target", targetId)))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    TryText(reader, 1, nullable: false, out var owner);
                    var pathBase = RequireReadableBase(reader, 5, 0, StoredRowKind.File, owner);
                    files.Add(new OwnedFile(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4), pathBase));
                }
            }

            var directories = new List<CreatedDirectory>();
            using (var command = Command(
                "SELECT path, object_id, base FROM created_directories WHERE target_id = $target ORDER BY base, path_key;",
                ("$target", targetId)))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    var pathBase = RequireReadableBase(reader, 2, 0, StoredRowKind.Directory, null);
                    directories.Add(new CreatedDirectory(reader.GetString(0), reader.GetString(1), pathBase));
                }
            }

            return new InstallationTargetState(mods.AsReadOnly(), files.AsReadOnly(), directories.AsReadOnly());
        }
    }

    public BepInExLoaderInstallation? LoadLoaderInstallation(string targetId)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetId);
        lock (_gate)
        {
            ThrowIfDisposed();
            string version;
            string packageSha256;
            using (var command = Command(
                "SELECT version, package_sha256 FROM loader_installations WHERE target_id = $target;",
                ("$target", targetId)))
            using (var reader = command.ExecuteReader())
            {
                if (!reader.Read())
                {
                    return null;
                }

                version = reader.GetString(0);
                packageSha256 = reader.GetString(1);
            }

            var files = new List<BepInExLoaderOwnedFile>();
            using (var command = Command(
                """
                SELECT path, sha256, size_bytes, object_id,
                       original_backup_transaction_id, original_backup_workspace_name,
                       original_sha256, original_size_bytes, original_object_id
                FROM loader_owned_files WHERE target_id = $target ORDER BY path_key;
                """,
                ("$target", targetId)))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    BepInExLoaderOriginalFileBackup? originalBackup = null;
                    var backupFields = Enumerable.Range(4, 5).Select(reader.IsDBNull).ToArray();
                    if (backupFields.Any(isNull => !isNull) && backupFields.Any(isNull => isNull))
                    {
                        throw new InvalidDataException("A BepInEx loader backup record is incomplete.");
                    }

                    if (backupFields.All(isNull => !isNull))
                    {
                        originalBackup = new BepInExLoaderOriginalFileBackup(
                            reader.GetInt64(4),
                            reader.GetString(5),
                            reader.GetString(6),
                            reader.GetInt64(7),
                            reader.GetString(8));
                    }

                    files.Add(new BepInExLoaderOwnedFile(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetInt64(2),
                        reader.GetString(3),
                        originalBackup));
                }
            }

            return new BepInExLoaderInstallation(version, packageSha256, files.AsReadOnly());
        }
    }

    public void CommitLoader(long transactionId, BepInExLoaderInstallation? installation)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var transaction = _connection.BeginTransaction();
            string targetId;
            using (var command = Command(
                "SELECT target_id, mod_id, state, format FROM transactions WHERE id = $id;",
                ("$id", transactionId)))
            {
                command.Transaction = transaction;
                using var reader = command.ExecuteReader();
                if (!reader.Read())
                {
                    throw new InvalidOperationException("Only an applying BepInEx loader transaction can be committed.");
                }

                // Every stored value is read by its storage class: a value of another class (a BLOB,
                // a number) is a malformed row that is refused, never an exception of another type.
                if (!(TryText(reader, 0, nullable: false, out var storedTarget)
                        & TryText(reader, 1, nullable: false, out var owner)
                        & TryText(reader, 2, nullable: false, out var state)))
                {
                    throw new InvalidOperationException(MalformedRowMessage);
                }

                if (owner != IBepInExLoaderStore.TransactionOwnerId
                    || state != nameof(InstallationTransactionState.Applying)
                    || !IsFormat(reader, 3, InstallationTransaction.SingleFormat))
                {
                    throw new InvalidOperationException("Only an applying BepInEx loader transaction can be committed.");
                }

                targetId = storedTarget!;
            }

            ExecuteIn(transaction, "DELETE FROM loader_owned_files WHERE target_id = $target;", ("$target", targetId));
            ExecuteIn(transaction, "DELETE FROM loader_installations WHERE target_id = $target;", ("$target", targetId));
            if (installation is not null)
            {
                if (string.IsNullOrWhiteSpace(installation.Version)
                    || installation.PackageSha256 is not { Length: 64 }
                    || !installation.PackageSha256.All(char.IsAsciiHexDigitLower)
                    || installation.Files.Count == 0)
                {
                    throw new InvalidDataException("The BepInEx loader ownership record is invalid.");
                }

                ExecuteIn(
                    transaction,
                    "INSERT INTO loader_installations (target_id, version, package_sha256) VALUES ($target, $version, $sha256);",
                    ("$target", targetId),
                    ("$version", installation.Version),
                    ("$sha256", installation.PackageSha256));

                foreach (var file in installation.Files)
                {
                    if (string.IsNullOrWhiteSpace(file.Path)
                        || file.Sha256 is not { Length: 64 }
                        || !file.Sha256.All(char.IsAsciiHexDigitLower)
                        || file.SizeBytes < 0
                        || string.IsNullOrWhiteSpace(file.ObjectId)
                        || file.OriginalBackup is { } backup
                            && (backup.TransactionId <= 0
                                || string.IsNullOrWhiteSpace(backup.WorkspaceName)
                                || backup.WorkspaceName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                                || backup.Sha256 is not { Length: 64 }
                                || !backup.Sha256.All(char.IsAsciiHexDigitLower)
                                || backup.SizeBytes < 0
                                || string.IsNullOrWhiteSpace(backup.ObjectId)))
                    {
                        throw new InvalidDataException("A BepInEx loader owned-file record is invalid.");
                    }

                    ExecuteIn(
                        transaction,
                        """
                        INSERT INTO loader_owned_files
                            (target_id, path_key, path, sha256, size_bytes, object_id,
                             original_backup_transaction_id, original_backup_workspace_name,
                             original_sha256, original_size_bytes, original_object_id)
                        VALUES ($target, $key, $path, $sha256, $size, $object,
                                $backup_transaction, $backup_workspace,
                                $original_sha256, $original_size, $original_object);
                        """,
                        ("$target", targetId),
                        ("$key", PackagePath.CollisionKey(file.Path)),
                        ("$path", file.Path),
                        ("$sha256", file.Sha256),
                        ("$size", file.SizeBytes),
                        ("$object", file.ObjectId),
                        ("$backup_transaction", file.OriginalBackup?.TransactionId),
                        ("$backup_workspace", file.OriginalBackup?.WorkspaceName),
                        ("$original_sha256", file.OriginalBackup?.Sha256),
                        ("$original_size", file.OriginalBackup?.SizeBytes),
                        ("$original_object", file.OriginalBackup?.ObjectId));
                }
            }

            ExecuteIn(
                transaction,
                "UPDATE transactions SET state = $state WHERE id = $id;",
                ("$state", nameof(InstallationTransactionState.Committed)),
                ("$id", transactionId));
            transaction.Commit();
        }
    }

    public IReadOnlyList<InstallationTransaction> LoadUnfinishedTransactions(string targetId)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetId);
        lock (_gate)
        {
            ThrowIfDisposed();
            // Every value is read as stored and parsed exactly: a row that something else wrote or
            // damaged is returned marked MalformedFormat instead of throwing, so the resolver keeps
            // it as found (recovery required) and every other caller sees it as unfinished.
            var headers = new List<(long Id, string? ModId, InstallationTransactionKind? Kind, string? From, string? To,
                InstallationTransactionState? State, int Format, bool Readable)>();
            using (var command = Command(
                """
                SELECT id, mod_id, kind, from_version, to_version, state, format FROM transactions
                WHERE target_id = $target AND state NOT IN ('Completed', 'RolledBack')
                ORDER BY id;
                """,
                ("$target", targetId)))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    var readable = TryText(reader, 1, nullable: false, out var modId)
                        & TryText(reader, 2, nullable: false, out var kindText)
                        & TryText(reader, 3, nullable: true, out var from)
                        & TryText(reader, 4, nullable: true, out var to)
                        & TryText(reader, 5, nullable: false, out var stateText)
                        & TryInteger(reader, 6, nullable: false, out var format);
                    var kind = TryParseExact<InstallationTransactionKind>(kindText, out var parsedKind) ? parsedKind : (InstallationTransactionKind?)null;
                    var state = TryParseExact<InstallationTransactionState>(stateText, out var parsedState) ? parsedState : (InstallationTransactionState?)null;
                    var knownFormat = format is InstallationTransaction.SingleFormat or InstallationTransaction.BatchFormat
                        ? (int)format.Value
                        : InstallationTransaction.MalformedFormat;
                    headers.Add((reader.GetInt64(0), modId, kind, from, to, state, knownFormat,
                        readable && kind is not null && state is not null && knownFormat != InstallationTransaction.MalformedFormat));
                }
            }

            var transactions = new List<InstallationTransaction>(headers.Count);
            foreach (var header in headers)
            {
                // The batch rows are loaded for every format, so that the resolver can refuse a
                // format-1 row that has them (fail closed) instead of never seeing them.
                var (operations, operationsReadable) = LoadOperations(header.Id, header.ModId);
                var (mods, modsReadable) = LoadBatchMods(header.Id);
                var wellRead = header.Readable && operationsReadable && modsReadable;
                transactions.Add(new InstallationTransaction(
                    header.Id,
                    targetId,
                    header.ModId ?? string.Empty,
                    header.Kind ?? InstallationTransactionKind.Batch,
                    header.From,
                    header.To,
                    header.State ?? InstallationTransactionState.RecoveryRequired,
                    operations,
                    wellRead ? header.Format : InstallationTransaction.MalformedFormat,
                    mods));
            }

            return transactions.AsReadOnly();
        }
    }

    public long CreateTransaction(
        string targetId,
        string modId,
        InstallationTransactionKind kind,
        string? fromVersion,
        string? toVersion,
        IReadOnlyList<InstallationOperation> operations)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetId);
        ArgumentException.ThrowIfNullOrEmpty(modId);
        ArgumentNullException.ThrowIfNull(operations);
        if (kind == InstallationTransactionKind.Batch
            || modId == IInstallationStore.BatchTransactionOwnerId
            || operations.Any(operation => operation.ModId is not null))
        {
            throw new InvalidOperationException("A batch transaction can only be created as a batch.");
        }

        // A mod transaction names a mod by its stable ID; the loader's own owner ID is the only other owner.
        if (!StableId.IsValid(modId) && modId != IBepInExLoaderStore.TransactionOwnerId)
        {
            throw new InvalidOperationException("A transaction must name a mod by its stable ID.");
        }

        // Nothing is journaled that this store would refuse to read back (ADR 0015).
        if (operations.Any(operation => ClassifyOperation(operation, modId) == StoredPathBase.Invalid))
        {
            throw new InvalidOperationException(InvalidWriteMessage);
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            using var transaction = _connection.BeginTransaction();
            long id;
            using (var command = Command(
                """
                INSERT INTO transactions (target_id, mod_id, kind, from_version, to_version, state)
                VALUES ($target, $mod, $kind, $from, $to, $state);
                SELECT last_insert_rowid();
                """,
                ("$target", targetId),
                ("$mod", modId),
                ("$kind", kind.ToString()),
                ("$from", fromVersion),
                ("$to", toVersion),
                ("$state", nameof(InstallationTransactionState.Preparing))))
            {
                command.Transaction = transaction;
                id = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            foreach (var operation in operations)
            {
                using var command = Command(
                    """
                    INSERT INTO transaction_operations
                        (transaction_id, sequence, kind, base, path, workspace_name, object_id, sha256, size_bytes, status,
                         retain_backup, source_transaction_id, source_workspace_name)
                    VALUES ($id, $sequence, $kind, $base, $path, $workspace, $object, $sha256, $size, $status,
                           $retain_backup, $source_transaction, $source_workspace);
                    """,
                    ("$base", BaseText(operation.Base)),
                    ("$id", id),
                    ("$sequence", operation.Sequence),
                    ("$kind", operation.Kind.ToString()),
                    ("$path", operation.Path),
                    ("$workspace", operation.WorkspaceName),
                    ("$object", operation.ObjectId),
                    ("$sha256", operation.Sha256),
                    ("$size", operation.SizeBytes),
                    ("$status", operation.Status.ToString()),
                    ("$retain_backup", operation.RetainBackup),
                    ("$source_transaction", operation.SourceTransactionId),
                    ("$source_workspace", operation.SourceWorkspaceName));
                command.Transaction = transaction;
                command.ExecuteNonQuery();
            }

            transaction.Commit();
            return id;
        }
    }

    public void SetTransactionState(long transactionId, InstallationTransactionState state)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var command = Command(
                "UPDATE transactions SET state = $state WHERE id = $id;",
                ("$state", state.ToString()),
                ("$id", transactionId));
            RequireOneRow(command.ExecuteNonQuery());
        }
    }

    public void SetOperation(long transactionId, int sequence, InstallationOperationStatus status, string? objectId)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            using var command = Command(
                """
                UPDATE transaction_operations SET status = $status, object_id = COALESCE($object, object_id)
                WHERE transaction_id = $id AND sequence = $sequence;
                """,
                ("$status", status.ToString()),
                ("$object", objectId),
                ("$id", transactionId),
                ("$sequence", sequence));
            RequireOneRow(command.ExecuteNonQuery());
        }
    }

    public void Commit(long transactionId, InstallationCommit commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        lock (_gate)
        {
            ThrowIfDisposed();
            using var transaction = _connection.BeginTransaction();
            string targetId;
            string modId;
            using (var command = Command("SELECT target_id, mod_id, state, format, kind FROM transactions WHERE id = $id;", ("$id", transactionId)))
            {
                command.Transaction = transaction;
                using var reader = command.ExecuteReader();
                if (!reader.Read())
                {
                    throw new InvalidOperationException("The installation transaction does not exist.");
                }

                if (!(TryText(reader, 0, nullable: false, out var storedTarget)
                        & TryText(reader, 1, nullable: false, out var storedMod)
                        & TryText(reader, 2, nullable: false, out var state)))
                {
                    throw new InvalidOperationException(MalformedRowMessage);
                }

                targetId = storedTarget!;
                modId = storedMod!;
                if (state != nameof(InstallationTransactionState.Applying))
                {
                    throw new InvalidOperationException("Only an applying installation transaction can be committed.");
                }

                // A batch is committed only through CommitBatch, which checks every journaled mod.
                if (!IsFormat(reader, 3, InstallationTransaction.SingleFormat)
                    || reader.GetValue(4) is not string kind
                    || kind == nameof(InstallationTransactionKind.Batch)
                    || modId == IInstallationStore.BatchTransactionOwnerId)
                {
                    throw new InvalidOperationException("A batch transaction cannot be committed as a single-mod transaction.");
                }

                // The loader's rows are committed only through CommitLoader, into the loader tables.
                if (modId == IBepInExLoaderStore.TransactionOwnerId)
                {
                    throw new InvalidOperationException("A BepInEx loader transaction cannot be committed as a mod transaction.");
                }
            }

            if ((commit.Mod is not null && commit.Mod.ModId != modId) || commit.Files.Any(file => file.ModId != modId))
            {
                throw new InvalidOperationException("A commit can only change the transaction's own mod.");
            }

            RequireWritableRecords(commit.Files, commit.CreatedDirectories);

            ExecuteIn(transaction, "DELETE FROM owned_files WHERE target_id = $target AND mod_id = $mod;", ("$target", targetId), ("$mod", modId));
            ExecuteIn(transaction, "DELETE FROM installed_mods WHERE target_id = $target AND mod_id = $mod;", ("$target", targetId), ("$mod", modId));
            if (commit.Mod is { } mod)
            {
                ExecuteIn(
                    transaction,
                    "INSERT INTO installed_mods (target_id, mod_id, version, package_sha256) VALUES ($target, $mod, $version, $sha256);",
                    ("$target", targetId),
                    ("$mod", modId),
                    ("$version", mod.Version),
                    ("$sha256", mod.PackageSha256));
            }

            foreach (var file in commit.Files)
            {
                ExecuteIn(
                    transaction,
                    """
                    INSERT INTO owned_files (target_id, base, path_key, path, mod_id, sha256, size_bytes, object_id)
                    VALUES ($target, $base, $key, $path, $mod, $sha256, $size, $object);
                    """,
                    ("$base", BaseText(file.Base)),
                    ("$target", targetId),
                    ("$key", PackagePath.CollisionKey(file.Path)),
                    ("$path", file.Path),
                    ("$mod", modId),
                    ("$sha256", file.Sha256),
                    ("$size", file.SizeBytes),
                    ("$object", file.ObjectId));
            }

            foreach (var directory in commit.CreatedDirectories)
            {
                ExecuteIn(
                    transaction,
                    """
                    INSERT INTO created_directories (target_id, base, path_key, path, object_id)
                    VALUES ($target, $base, $key, $path, $object)
                    ON CONFLICT (target_id, base, path_key) DO UPDATE SET path = excluded.path, object_id = excluded.object_id;
                    """,
                    ("$base", BaseText(directory.Base)),
                    ("$target", targetId),
                    ("$key", PackagePath.CollisionKey(directory.Path)),
                    ("$path", directory.Path),
                    ("$object", directory.ObjectId));
            }

            ExecuteIn(
                transaction,
                "UPDATE transactions SET state = $state WHERE id = $id;",
                ("$state", nameof(InstallationTransactionState.Committed)),
                ("$id", transactionId));
            transaction.Commit();
        }
    }

    public long CreateBatchTransaction(
        string targetId,
        IReadOnlyList<BatchTransactionMod> mods,
        IReadOnlyList<InstallationOperation> operations)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetId);
        ArgumentNullException.ThrowIfNull(mods);
        ArgumentNullException.ThrowIfNull(operations);
        ValidateBatchMods(mods);
        if (!BatchJournalShape.AreValidOperations(mods, operations))
        {
            throw new InvalidOperationException(
                "Every batch operation must have its own sequence, name one of the batch's mods, and be a directory creation, "
                + "a backup that is not retained or a placement that the mod's role has.");
        }

        if (operations.Any(operation => ClassifyOperation(operation, operation.ModId) == StoredPathBase.Invalid))
        {
            throw new InvalidOperationException(InvalidWriteMessage);
        }

        lock (_gate)
        {
            ThrowIfDisposed();
            using var transaction = _connection.BeginTransaction();
            long id;
            using (var command = Command(
                """
                INSERT INTO transactions (target_id, mod_id, kind, from_version, to_version, state, format)
                VALUES ($target, $owner, $kind, NULL, NULL, $state, $format);
                SELECT last_insert_rowid();
                """,
                ("$target", targetId),
                ("$owner", IInstallationStore.BatchTransactionOwnerId),
                ("$kind", nameof(InstallationTransactionKind.Batch)),
                ("$state", nameof(InstallationTransactionState.Preparing)),
                ("$format", InstallationTransaction.BatchFormat)))
            {
                command.Transaction = transaction;
                id = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            foreach (var mod in mods)
            {
                ExecuteIn(
                    transaction,
                    """
                    INSERT INTO transaction_mods
                        (transaction_id, mod_id, role, from_version, from_package_sha256, to_version, to_package_sha256, release_absent)
                    VALUES ($id, $mod, $role, $from, $from_sha256, $to, $to_sha256, $release_absent);
                    """,
                    ("$id", id),
                    ("$mod", mod.ModId),
                    ("$role", mod.Role.ToString()),
                    ("$from", mod.FromVersion),
                    ("$from_sha256", mod.FromPackageSha256),
                    ("$to", mod.ToVersion),
                    ("$to_sha256", mod.ToPackageSha256),
                    ("$release_absent", mod.ReleaseAbsent));
            }

            foreach (var operation in operations)
            {
                ExecuteIn(
                    transaction,
                    """
                    INSERT INTO transaction_operations
                        (transaction_id, sequence, kind, base, path, workspace_name, object_id, sha256, size_bytes, status,
                         retain_backup, source_transaction_id, source_workspace_name, mod_id)
                    VALUES ($id, $sequence, $kind, $base, $path, $workspace, $object, $sha256, $size, $status,
                           $retain_backup, $source_transaction, $source_workspace, $mod);
                    """,
                    ("$base", BaseText(operation.Base)),
                    ("$id", id),
                    ("$sequence", operation.Sequence),
                    ("$kind", operation.Kind.ToString()),
                    ("$path", operation.Path),
                    ("$workspace", operation.WorkspaceName),
                    ("$object", operation.ObjectId),
                    ("$sha256", operation.Sha256),
                    ("$size", operation.SizeBytes),
                    ("$status", operation.Status.ToString()),
                    ("$retain_backup", operation.RetainBackup),
                    ("$source_transaction", operation.SourceTransactionId),
                    ("$source_workspace", operation.SourceWorkspaceName),
                    ("$mod", operation.ModId));
            }

            transaction.Commit();
            return id;
        }
    }

    public void CommitBatch(long transactionId, BatchCommit commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        lock (_gate)
        {
            ThrowIfDisposed();
            using var transaction = _connection.BeginTransaction();
            string targetId;
            using (var command = Command(
                "SELECT target_id, mod_id, kind, state, format FROM transactions WHERE id = $id;",
                ("$id", transactionId)))
            {
                command.Transaction = transaction;
                using var reader = command.ExecuteReader();
                if (!reader.Read())
                {
                    throw new InvalidOperationException("Only an applying batch transaction can be committed as a batch.");
                }

                if (!(TryText(reader, 0, nullable: false, out var storedTarget)
                        & TryText(reader, 1, nullable: false, out var owner)
                        & TryText(reader, 2, nullable: false, out var kind)
                        & TryText(reader, 3, nullable: false, out var state)))
                {
                    throw new InvalidOperationException(MalformedRowMessage);
                }

                if (owner != IInstallationStore.BatchTransactionOwnerId
                    || kind != nameof(InstallationTransactionKind.Batch)
                    || state != nameof(InstallationTransactionState.Applying)
                    || !IsFormat(reader, 4, InstallationTransaction.BatchFormat))
                {
                    throw new InvalidOperationException("Only an applying batch transaction can be committed as a batch.");
                }

                targetId = storedTarget!;
            }

            // The journal row is committed only while every stored value of it reads exactly and has
            // the batch shape, the same shape the resolver requires before it acts on a batch row.
            var (journaled, readable) = LoadBatchMods(transactionId, transaction);
            var (operations, operationsReadable) = LoadOperations(transactionId, IInstallationStore.BatchTransactionOwnerId, transaction);
            if (!readable || !operationsReadable || !BatchJournalShape.AreValidOperations(journaled, operations))
            {
                throw new InvalidOperationException("A batch journal row is invalid.");
            }

            ValidateBatchMods(journaled);
            var byMod = commit.Mods.GroupBy(mod => mod.ModId, StringComparer.Ordinal).ToList();
            if (byMod.Any(group => group.Count() != 1)
                || byMod.Count != journaled.Count
                || journaled.Any(mod => byMod.All(group => group.Key != mod.ModId)))
            {
                throw new InvalidOperationException("A batch commit must change exactly the batch's journaled mods, each once.");
            }

            var installed = new Dictionary<string, (string Version, string Sha256)>(StringComparer.Ordinal);
            using (var command = Command(
                "SELECT mod_id, version, package_sha256 FROM installed_mods WHERE target_id = $target;",
                ("$target", targetId)))
            {
                command.Transaction = transaction;
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    installed[reader.GetString(0)] = (reader.GetString(1), reader.GetString(2));
                }
            }

            foreach (var mod in journaled)
            {
                var change = commit.Mods.Single(item => item.ModId == mod.ModId);
                RequireBatchChange(mod, change, installed);
            }

            RequireWritableRecords(commit.Mods.SelectMany(change => change.Files).ToList(), commit.CreatedDirectories);

            // Every journaled mod's old rows go first, so that a path freed by one mod can be
            // recorded for another in the same commit.
            foreach (var mod in journaled)
            {
                ExecuteIn(transaction, "DELETE FROM owned_files WHERE target_id = $target AND mod_id = $mod;", ("$target", targetId), ("$mod", mod.ModId));
                ExecuteIn(transaction, "DELETE FROM installed_mods WHERE target_id = $target AND mod_id = $mod;", ("$target", targetId), ("$mod", mod.ModId));
            }

            foreach (var change in commit.Mods.Where(change => change.Mod is not null))
            {
                ExecuteIn(
                    transaction,
                    "INSERT INTO installed_mods (target_id, mod_id, version, package_sha256) VALUES ($target, $mod, $version, $sha256);",
                    ("$target", targetId),
                    ("$mod", change.ModId),
                    ("$version", change.Mod!.Version),
                    ("$sha256", change.Mod.PackageSha256));
                foreach (var file in change.Files)
                {
                    ExecuteIn(
                        transaction,
                        """
                        INSERT INTO owned_files (target_id, base, path_key, path, mod_id, sha256, size_bytes, object_id)
                        VALUES ($target, $base, $key, $path, $mod, $sha256, $size, $object);
                        """,
                        ("$base", BaseText(file.Base)),
                        ("$target", targetId),
                        ("$key", PackagePath.CollisionKey(file.Path)),
                        ("$path", file.Path),
                        ("$mod", change.ModId),
                        ("$sha256", file.Sha256),
                        ("$size", file.SizeBytes),
                        ("$object", file.ObjectId));
                }
            }

            foreach (var directory in commit.CreatedDirectories)
            {
                ExecuteIn(
                    transaction,
                    """
                    INSERT INTO created_directories (target_id, base, path_key, path, object_id)
                    VALUES ($target, $base, $key, $path, $object)
                    ON CONFLICT (target_id, base, path_key) DO UPDATE SET path = excluded.path, object_id = excluded.object_id;
                    """,
                    ("$base", BaseText(directory.Base)),
                    ("$target", targetId),
                    ("$key", PackagePath.CollisionKey(directory.Path)),
                    ("$path", directory.Path),
                    ("$object", directory.ObjectId));
            }

            ExecuteIn(
                transaction,
                "UPDATE transactions SET state = $state WHERE id = $id;",
                ("$state", nameof(InstallationTransactionState.Committed)),
                ("$id", transactionId));
            transaction.Commit();
        }
    }

    public void RemoveCreatedDirectory(string targetId, string path, InstallationPathBase pathBase)
    {
        ArgumentException.ThrowIfNullOrEmpty(targetId);
        ArgumentException.ThrowIfNullOrEmpty(path);
        var baseText = BaseText(pathBase);
        lock (_gate)
        {
            ThrowIfDisposed();
            using var command = Command(
                "DELETE FROM created_directories WHERE target_id = $target AND base = $base AND path_key = $key;",
                ("$target", targetId),
                ("$base", baseText),
                ("$key", PackagePath.CollisionKey(path)));
            command.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _connection.Dispose();
            _database.Dispose();
            _disposed = true;
        }
    }

    /// <summary>
    /// The operations of a journal row; <c>Readable</c> is false when any stored value does not parse
    /// exactly, or when a base and path do not fit together for the operation's owner (ADR 0015:
    /// <paramref name="owner"/> is the row's mod ID; a batch operation names its own).
    /// </summary>
    private (List<InstallationOperation> Operations, bool Readable) LoadOperations(
        long transactionId,
        string? owner,
        SqliteTransaction? transaction = null)
    {
        using var command = Command(
            """
            SELECT sequence, kind, path, workspace_name, object_id, sha256, size_bytes, status,
                   retain_backup, source_transaction_id, source_workspace_name, mod_id, base
            FROM transaction_operations WHERE transaction_id = $id ORDER BY sequence;
            """,
            ("$id", transactionId));
        command.Transaction = transaction;
        using var reader = command.ExecuteReader();
        var operations = new List<InstallationOperation>();
        var readable = true;
        while (reader.Read())
        {
            var stored = TryInteger(reader, 0, nullable: false, out var sequence)
                & TryText(reader, 1, nullable: false, out var kindText)
                & TryText(reader, 2, nullable: false, out var path)
                & TryText(reader, 3, nullable: true, out var workspaceName)
                & TryText(reader, 4, nullable: true, out var objectId)
                & TryText(reader, 5, nullable: true, out var sha256)
                & TryInteger(reader, 6, nullable: false, out var size)
                & TryText(reader, 7, nullable: false, out var statusText)
                & TryInteger(reader, 8, nullable: false, out var retainBackup)
                & TryInteger(reader, 9, nullable: true, out var sourceTransactionId)
                & TryText(reader, 10, nullable: true, out var sourceWorkspaceName)
                & TryText(reader, 11, nullable: true, out var modId)
                & TryText(reader, 12, nullable: false, out var baseText);
            var kindParsed = TryParseExact<InstallationOperationKind>(kindText, out var kind);
            var statusParsed = TryParseExact<InstallationOperationStatus>(statusText, out var status);
            // ADR 0015: an invalid base, or a patchers path that does not fit the operation and its
            // mod, makes the row unreadable, so the resolver keeps it as found (RecoveryRequired).
            var classified = stored && kindParsed
                ? ClassifyJournalOperation(baseText, path, kind, modId, owner)
                : StoredPathBase.Invalid;

            if (stored
                && classified != StoredPathBase.Invalid
                && kindParsed
                && statusParsed
                && sequence is >= int.MinValue and <= int.MaxValue
                && retainBackup is 0 or 1)
            {
                operations.Add(new InstallationOperation(
                    (int)sequence!.Value,
                    kind,
                    path!,
                    workspaceName,
                    objectId,
                    sha256,
                    size!.Value,
                    status,
                    retainBackup == 1,
                    sourceTransactionId,
                    sourceWorkspaceName,
                    modId,
                    classified == StoredPathBase.BepInExPatchers ? InstallationPathBase.BepInEx : InstallationPathBase.Plugins));
            }
            else
            {
                readable = false;
            }
        }

        return (operations, readable);
    }

    /// <summary>The journaled mods of a row; <c>Readable</c> is false when any stored value does not parse exactly.</summary>
    private (List<BatchTransactionMod> Mods, bool Readable) LoadBatchMods(long transactionId, SqliteTransaction? transaction = null)
    {
        using var command = Command(
            """
            SELECT mod_id, role, from_version, from_package_sha256, to_version, to_package_sha256, release_absent
            FROM transaction_mods WHERE transaction_id = $id ORDER BY mod_id;
            """,
            ("$id", transactionId));
        command.Transaction = transaction;
        using var reader = command.ExecuteReader();
        var mods = new List<BatchTransactionMod>();
        var readable = true;
        while (reader.Read())
        {
            var stored = TryText(reader, 0, nullable: false, out var modId)
                & TryText(reader, 1, nullable: false, out var roleText)
                & TryText(reader, 2, nullable: true, out var fromVersion)
                & TryText(reader, 3, nullable: true, out var fromSha256)
                & TryText(reader, 4, nullable: true, out var toVersion)
                & TryText(reader, 5, nullable: true, out var toSha256)
                & TryInteger(reader, 6, nullable: false, out var releaseAbsent);
            if (stored && TryParseExact<ModBatchEntryRole>(roleText, out var role) && releaseAbsent is 0 or 1)
            {
                mods.Add(new BatchTransactionMod(modId!, role, fromVersion, fromSha256, toVersion, toSha256, releaseAbsent == 1));
            }
            else
            {
                readable = false;
            }
        }

        return (mods, readable);
    }

    /// <summary>
    /// The refusal of a commit whose transaction row has a stored value of another storage class
    /// than written (for example a BLOB in <c>target_id</c>, <c>mod_id</c> or <c>state</c>).
    /// </summary>
    private const string MalformedRowMessage = "The installation transaction row is malformed and cannot be committed.";

    /// <summary>A stored text value; false for any other storage class, and for NULL unless <paramref name="nullable"/>.</summary>
    private static bool TryText(SqliteDataReader reader, int ordinal, bool nullable, out string? value)
    {
        var raw = reader.GetValue(ordinal);
        value = raw as string;
        return value is not null || (nullable && raw is DBNull);
    }

    /// <summary>A stored integer value; false for any other storage class, and for NULL unless <paramref name="nullable"/>.</summary>
    private static bool TryInteger(SqliteDataReader reader, int ordinal, bool nullable, out long? value)
    {
        var raw = reader.GetValue(ordinal);
        value = raw is long integer ? integer : null;
        return value is not null || (nullable && raw is DBNull);
    }

    /// <summary>
    /// Only a defined member written exactly as its name: "3", "Install,Uninstall", " Install" and
    /// "install" are refused although <see cref="Enum.Parse{TEnum}(string)"/> accepts them.
    /// </summary>
    private static bool TryParseExact<TEnum>(string? text, out TEnum value)
        where TEnum : struct, Enum =>
        Enum.TryParse(text, ignoreCase: false, out value)
        && Enum.IsDefined(value)
        && string.Equals(text, value.ToString(), StringComparison.Ordinal);

    /// <summary>
    /// The meaning of a stored <c>base</c> with its path (ADR 0015, section 4; phase-1 review L1). For
    /// both bases the path must be a valid package path (<see cref="PackagePath.Validate"/>), except
    /// that a <see cref="BepInExBase"/> path is checked after its <c>patchers</c> component, because a
    /// patcher destination of the full package length is one component longer there.
    /// <see cref="PluginsBase"/> is relative to <c>BepInEx\plugins</c>. <see cref="BepInExBase"/> is relative
    /// to <c>BepInEx</c>; its first component is exactly <c>patchers</c> (ordinal: the store writes only
    /// that form). A file (<see cref="StoredRowKind.File"/>: an owned file, or a backup or placement)
    /// then has at least three components, the second equal to <paramref name="modId"/> (ordinal), and
    /// a name ending in <c>.dll</c>; a directory is <c>patchers</c> or <c>patchers/&lt;stable ID&gt;[/...]</c>.
    /// Anything else, including a value of another storage class, is <see cref="StoredPathBase.Invalid"/>.
    /// </summary>
    internal static StoredPathBase ClassifyBase(string? baseText, string? path, StoredRowKind kind, string? modId)
    {
        if (string.Equals(baseText, PluginsBase, StringComparison.Ordinal))
        {
            return PackagePath.Validate(path) is null ? StoredPathBase.Plugins : StoredPathBase.Invalid;
        }

        if (!string.Equals(baseText, BepInExBase, StringComparison.Ordinal) || path is null)
        {
            return StoredPathBase.Invalid;
        }

        if (string.Equals(path, PatchersComponent, StringComparison.Ordinal))
        {
            return kind == StoredRowKind.Directory ? StoredPathBase.BepInExPatchers : StoredPathBase.Invalid;
        }

        if (!path.StartsWith(PatchersComponent + "/", StringComparison.Ordinal))
        {
            return StoredPathBase.Invalid;
        }

        var rest = path[(PatchersComponent.Length + 1)..];
        if (PackagePath.Validate(rest) is not null)
        {
            return StoredPathBase.Invalid;
        }

        var components = rest.Split('/');
        return kind switch
        {
            StoredRowKind.Directory when StableId.IsValid(components[0]) => StoredPathBase.BepInExPatchers,
            StoredRowKind.File when components.Length >= 2
                && modId is not null
                && string.Equals(components[0], modId, StringComparison.Ordinal)
                && components[^1].EndsWith(".dll", StringComparison.OrdinalIgnoreCase) => StoredPathBase.BepInExPatchers,
            _ => StoredPathBase.Invalid
        };
    }

    /// <summary>The classification of a journal operation that is about to be written.</summary>
    private static StoredPathBase ClassifyOperation(InstallationOperation operation, string? owner) =>
        ClassifyJournalOperation(
            Enum.IsDefined(operation.Base) ? BaseText(operation.Base) : null,
            operation.Path,
            operation.Kind,
            operation.ModId,
            owner);

    /// <summary>
    /// A journal operation, written or read, by the same rule. The loader's journal is relative to the
    /// game root and keeps the default base (its paths are bounded by the loader's own allowlist, not
    /// by the package path rules); it never has a <see cref="BepInExBase"/> row. A mod operation is
    /// classified by <see cref="ClassifyBase"/> with its own mod (a batch operation names it, a single
    /// row's owner is the mod); a restoration of a retained original is never a patcher operation.
    /// </summary>
    private static StoredPathBase ClassifyJournalOperation(
        string? baseText,
        string? path,
        InstallationOperationKind kind,
        string? operationModId,
        string? owner)
    {
        if (owner == IBepInExLoaderStore.TransactionOwnerId)
        {
            return string.Equals(baseText, PluginsBase, StringComparison.Ordinal) && !string.IsNullOrEmpty(path)
                ? StoredPathBase.Plugins
                : StoredPathBase.Invalid;
        }

        var classified = ClassifyBase(
            baseText,
            path,
            kind == InstallationOperationKind.CreateDirectory ? StoredRowKind.Directory : StoredRowKind.File,
            operationModId ?? owner);
        return classified == StoredPathBase.BepInExPatchers && kind == InstallationOperationKind.RestoreOriginalFile
            ? StoredPathBase.Invalid
            : classified;
    }

    /// <summary>Refuses a commit whose records this store would refuse to read back.</summary>
    private static void RequireWritableRecords(IReadOnlyList<OwnedFile> files, IReadOnlyList<CreatedDirectory> directories)
    {
        if (files.Any(file => !Enum.IsDefined(file.Base)
                || ClassifyBase(BaseText(file.Base), file.Path, StoredRowKind.File, file.ModId) == StoredPathBase.Invalid)
            || directories.Any(directory => !Enum.IsDefined(directory.Base)
                || ClassifyBase(BaseText(directory.Base), directory.Path, StoredRowKind.Directory, null) == StoredPathBase.Invalid))
        {
            throw new InvalidOperationException(InvalidWriteMessage);
        }
    }

    internal static string BaseText(InstallationPathBase pathBase) => pathBase switch
    {
        InstallationPathBase.Plugins => PluginsBase,
        InstallationPathBase.BepInEx => BepInExBase,
        _ => throw new InvalidOperationException(InvalidWriteMessage)
    };

    /// <summary>
    /// An ownership row is read only with a valid base for its kind and mod (<see cref="ClassifyBase"/>);
    /// an invalid one is a damaged row and fails closed (<see cref="InvalidDataException"/>, which
    /// every reader of the records already treats as unavailable records). No path is in the message.
    /// </summary>
    private static InstallationPathBase RequireReadableBase(SqliteDataReader reader, int baseOrdinal, int pathOrdinal, StoredRowKind kind, string? modId)
    {
        TryText(reader, baseOrdinal, nullable: false, out var baseText);
        TryText(reader, pathOrdinal, nullable: false, out var path);
        return ClassifyBase(baseText, path, kind, modId) switch
        {
            StoredPathBase.Plugins => InstallationPathBase.Plugins,
            StoredPathBase.BepInExPatchers => InstallationPathBase.BepInEx,
            _ => throw new InvalidDataException(InvalidBaseMessage)
        };
    }

    private static bool IsFormat(SqliteDataReader reader, int ordinal, int format) =>
        reader.GetValue(ordinal) is long value && value == format;

    /// <summary>The journaled shape of a batch's mods; anything else is refused (fail closed).</summary>
    private static void ValidateBatchMods(IReadOnlyList<BatchTransactionMod> mods)
    {
        if (!BatchJournalShape.AreValidMods(mods))
        {
            throw new InvalidOperationException("A batch mod record is invalid.");
        }
    }

    /// <summary>
    /// One mod's commit: the records still say what the batch found under its lock, and the new
    /// rows are exactly the journaled release of that mod (none for a removal).
    /// </summary>
    private static void RequireBatchChange(
        BatchTransactionMod mod,
        BatchModCommit change,
        IReadOnlyDictionary<string, (string Version, string Sha256)> installed)
    {
        var found = installed.TryGetValue(mod.ModId, out var current);
        var asJournaled = mod.Role == ModBatchEntryRole.Install
            ? !found
            : found && current.Version == mod.FromVersion && current.Sha256 == mod.FromPackageSha256;
        if (!asJournaled)
        {
            throw new InvalidOperationException("The records changed since the batch was journaled.");
        }

        if (mod.Role == ModBatchEntryRole.Remove)
        {
            if (change.Mod is not null || change.Files.Count > 0)
            {
                throw new InvalidOperationException("A removal in a batch must leave no records of its mod.");
            }

            return;
        }

        if (change.Mod is not { } installedMod
            || installedMod.ModId != mod.ModId
            || installedMod.Version != mod.ToVersion
            || installedMod.PackageSha256 != mod.ToPackageSha256
            || change.Files.Any(file => file.ModId != mod.ModId))
        {
            throw new InvalidOperationException("A batch commit must record exactly the journaled release of each mod.");
        }
    }

    private void InitializeSchema()
    {
        using var versionCommand = Command("PRAGMA user_version;");
        var schemaVersion = Convert.ToInt32(versionCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
        RequireReadableSchemaVersion(schemaVersion, CurrentSchemaVersion);

        if (schemaVersion == CurrentSchemaVersion)
        {
            return;
        }

        if (schemaVersion == 0)
        {
            using var transaction = _connection.BeginTransaction();
            ExecuteIn(
                transaction,
                """
            CREATE TABLE installed_mods (
                target_id TEXT NOT NULL,
                mod_id TEXT NOT NULL,
                version TEXT NOT NULL,
                package_sha256 TEXT NOT NULL,
                PRIMARY KEY (target_id, mod_id)
            );
            CREATE TABLE owned_files (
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
            CREATE TABLE created_directories (
                target_id TEXT NOT NULL,
                path_key TEXT NOT NULL,
                path TEXT NOT NULL,
                object_id TEXT NOT NULL,
                PRIMARY KEY (target_id, path_key)
            );
            CREATE TABLE transactions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                target_id TEXT NOT NULL,
                mod_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                from_version TEXT NULL,
                to_version TEXT NULL,
                state TEXT NOT NULL
            );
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
            """);
            transaction.Commit();
            schemaVersion = 1;
        }

        if (schemaVersion == 1)
        {
            using var transaction = _connection.BeginTransaction();
            ExecuteIn(
                transaction,
                """
                CREATE TABLE loader_installations (
                    target_id TEXT PRIMARY KEY,
                    version TEXT NOT NULL,
                    package_sha256 TEXT NOT NULL
                );
                CREATE TABLE loader_owned_files (
                    target_id TEXT NOT NULL REFERENCES loader_installations (target_id),
                    path_key TEXT NOT NULL,
                    path TEXT NOT NULL,
                    sha256 TEXT NOT NULL,
                    size_bytes INTEGER NOT NULL,
                    object_id TEXT NOT NULL,
                    PRIMARY KEY (target_id, path_key)
                );
                PRAGMA user_version = 2;
                """);
            transaction.Commit();
            schemaVersion = 2;
        }

        if (schemaVersion == 2)
        {
            using var transaction = _connection.BeginTransaction();
            ExecuteIn(
                transaction,
                """
                ALTER TABLE transaction_operations ADD COLUMN retain_backup INTEGER NOT NULL DEFAULT 0;
                ALTER TABLE transaction_operations ADD COLUMN source_transaction_id INTEGER NULL;
                ALTER TABLE transaction_operations ADD COLUMN source_workspace_name TEXT NULL;
                ALTER TABLE loader_owned_files ADD COLUMN original_backup_transaction_id INTEGER NULL;
                ALTER TABLE loader_owned_files ADD COLUMN original_backup_workspace_name TEXT NULL;
                ALTER TABLE loader_owned_files ADD COLUMN original_sha256 TEXT NULL;
                ALTER TABLE loader_owned_files ADD COLUMN original_size_bytes INTEGER NULL;
                ALTER TABLE loader_owned_files ADD COLUMN original_object_id TEXT NULL;
                PRAGMA user_version = 3;
                """);
            transaction.Commit();
            schemaVersion = 3;
        }

        if (schemaVersion == 3)
        {
            // ADR 0013: additive; no existing row is rewritten. Every earlier row is format 1 and is
            // recovered by the unchanged resolver. One SQLite transaction, so a failure leaves v3.
            using var transaction = _connection.BeginTransaction();
            ExecuteIn(
                transaction,
                """
                ALTER TABLE transactions ADD COLUMN format INTEGER NOT NULL DEFAULT 1;
                ALTER TABLE transaction_operations ADD COLUMN mod_id TEXT NULL;
                CREATE TABLE transaction_mods (
                    transaction_id INTEGER NOT NULL REFERENCES transactions (id),
                    mod_id TEXT NOT NULL,
                    role TEXT NOT NULL,
                    from_version TEXT NULL,
                    from_package_sha256 TEXT NULL,
                    to_version TEXT NULL,
                    to_package_sha256 TEXT NULL,
                    release_absent INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (transaction_id, mod_id)
                );
                PRAGMA user_version = 4;
                """);
            transaction.Commit();
            schemaVersion = 4;
        }

        if (schemaVersion == 4)
        {
            // ADR 0015, section 4: every existing row is relative to BepInEx\plugins and keeps that
            // meaning (base = 'plugins'), including the operations of an unfinished single-mod, loader
            // or batch transaction. SQLite cannot change a primary key, so owned_files and
            // created_directories are rebuilt with every value copied unchanged. One SQLite
            // transaction: a failure anywhere leaves v4 exactly as it was.
            using var transaction = _connection.BeginTransaction();
            ExecuteIn(
                transaction,
                """
                CREATE TABLE owned_files_v5 (
                    target_id TEXT NOT NULL,
                    base TEXT NOT NULL DEFAULT 'plugins' CHECK (base IN ('plugins', 'bepinex')),
                    path_key TEXT NOT NULL,
                    path TEXT NOT NULL,
                    mod_id TEXT NOT NULL,
                    sha256 TEXT NOT NULL,
                    size_bytes INTEGER NOT NULL,
                    object_id TEXT NOT NULL,
                    PRIMARY KEY (target_id, base, path_key),
                    FOREIGN KEY (target_id, mod_id) REFERENCES installed_mods (target_id, mod_id)
                );
                INSERT INTO owned_files_v5 (target_id, base, path_key, path, mod_id, sha256, size_bytes, object_id)
                    SELECT target_id, 'plugins', path_key, path, mod_id, sha256, size_bytes, object_id FROM owned_files;
                DROP TABLE owned_files;
                ALTER TABLE owned_files_v5 RENAME TO owned_files;
                CREATE TABLE created_directories_v5 (
                    target_id TEXT NOT NULL,
                    base TEXT NOT NULL DEFAULT 'plugins' CHECK (base IN ('plugins', 'bepinex')),
                    path_key TEXT NOT NULL,
                    path TEXT NOT NULL,
                    object_id TEXT NOT NULL,
                    PRIMARY KEY (target_id, base, path_key)
                );
                INSERT INTO created_directories_v5 (target_id, base, path_key, path, object_id)
                    SELECT target_id, 'plugins', path_key, path, object_id FROM created_directories;
                DROP TABLE created_directories;
                ALTER TABLE created_directories_v5 RENAME TO created_directories;
                ALTER TABLE transaction_operations
                    ADD COLUMN base TEXT NOT NULL DEFAULT 'plugins' CHECK (base IN ('plugins', 'bepinex'));
                PRAGMA user_version = 5;
                """);
            transaction.Commit();
            schemaVersion = 5;
        }

        if (schemaVersion == 5)
        {
            // ADR 0015 phase 2 (phase-1 review L3): v6 has the v5 layout, and from now on rows in the
            // bepinex base may be written, which a v5 (phase 1) launcher must not read row by row. A
            // phase-1 launcher never wrote such a row, so a v5 database that has one was written by
            // something else and is refused (fail closed) instead of being given that meaning now.
            // One SQLite transaction: a refusal or failure leaves v5 exactly as it was.
            using var transaction = _connection.BeginTransaction();
            using (var check = Command(
                """
                SELECT (SELECT COUNT(*) FROM owned_files WHERE base IS NOT 'plugins')
                     + (SELECT COUNT(*) FROM created_directories WHERE base IS NOT 'plugins')
                     + (SELECT COUNT(*) FROM transaction_operations WHERE base IS NOT 'plugins');
                """))
            {
                check.Transaction = transaction;
                if (Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) != 0)
                {
                    throw new InvalidOperationException("The installation database has records that its version could not have written.");
                }
            }

            ExecuteIn(transaction, "PRAGMA user_version = 6;");
            transaction.Commit();
        }
    }

    /// <summary>
    /// Refuses a database written by a newer schema than <paramref name="newestReadable"/>. A launcher
    /// limited to v5 (ADR 0015 phase 1) applied this rule with 5, so it refuses every v6 database.
    /// </summary>
    internal static void RequireReadableSchemaVersion(int schemaVersion, int newestReadable)
    {
        if (schemaVersion > newestReadable)
        {
            throw new InvalidOperationException("The installation database was created by a newer version.");
        }
    }

    private SqliteCommand Command(string text, params (string Name, object? Value)[] parameters)
    {
        var command = _connection.CreateCommand();
        command.CommandText = text;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private void ExecuteIn(SqliteTransaction transaction, string text, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(text, parameters);
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    private void Execute(string text)
    {
        using var command = Command(text);
        command.ExecuteNonQuery();
    }

    private string? ExecuteScalar(string text)
    {
        using var command = Command(text);
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void RequireOneRow(int rows)
    {
        if (rows != 1)
        {
            throw new InvalidOperationException("The installation journal entry does not exist.");
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private sealed class DatabaseGuards : IDisposable
    {
        private DatabaseGuards(
            ISecureDirectory root,
            ISecureDirectory locks,
            ISecureFile database,
            ISecureFile journal)
        {
            Root = root;
            Locks = locks;
            Database = database;
            Journal = journal;
        }

        public ISecureDirectory Root { get; }

        public ISecureDirectory Locks { get; }

        private ISecureFile Database { get; }

        private ISecureFile Journal { get; }

        private ISecureFile? ExpectedMarker { get; set; }

        public static DatabaseGuards Open(string path)
        {
            var root = new WindowsInstallationFileSystem().OpenRoot(path);
            ISecureDirectory? locks = null;
            ISecureFile? database = null;
            ISecureFile? journal = null;
            try
            {
                if (root.Inspect(DatabaseFileName) is null && root.Inspect(StoreMarkerFileName) is not null)
                {
                    throw new InstallationStoreMissingException();
                }

                database = root.OpenOrCreateGuardFile(DatabaseFileName);
                journal = root.OpenOrCreateGuardFile(DatabaseFileName + "-journal");
                if (root.Inspect(DatabaseFileName + "-wal") is not null
                    || root.Inspect(DatabaseFileName + "-shm") is not null)
                {
                    throw new InstallationFileSystemException(
                        FileSystemErrorKind.UnsupportedLocation,
                        "Unexpected SQLite sidecar files exist in the installation database directory.");
                }

                locks = OpenOrCreateDirectory(root, "locks");
                return new DatabaseGuards(root, locks, database, journal);
            }
            catch
            {
                journal?.Dispose();
                database?.Dispose();
                locks?.Dispose();
                root.Dispose();
                throw;
            }
        }

        public void EnsureExpectedMarker() =>
            ExpectedMarker ??= Root.OpenOrCreateGuardFile(StoreMarkerFileName);

        public void Dispose()
        {
            ExpectedMarker?.Dispose();
            Journal.Dispose();
            Database.Dispose();
            Locks.Dispose();
            Root.Dispose();
        }

        private static ISecureDirectory OpenOrCreateDirectory(ISecureDirectory parent, string name)
        {
            try
            {
                return parent.OpenDirectory(name);
            }
            catch (InstallationFileSystemException exception) when (exception.Kind == FileSystemErrorKind.NotFound)
            {
                try
                {
                    return parent.CreateDirectory(name);
                }
                catch (InstallationFileSystemException collision) when (collision.Kind == FileSystemErrorKind.AlreadyExists)
                {
                    return parent.OpenDirectory(name);
                }
            }
        }
    }
}

public sealed class InstallationStoreMissingException()
    : InvalidOperationException("The installation database is missing; existing installation records cannot be verified.");

/// <summary>What a stored path base means; see <see cref="SqliteInstallationStore.ClassifyBase"/>.</summary>
internal enum StoredPathBase
{
    Invalid,
    Plugins,
    BepInExPatchers
}

/// <summary>What a stored path names, for <see cref="SqliteInstallationStore.ClassifyBase"/>.</summary>
internal enum StoredRowKind
{
    /// <summary>An owned file, or a journaled backup or placement.</summary>
    File,

    /// <summary>A created directory, or a journaled directory creation.</summary>
    Directory
}
