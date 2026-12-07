using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Launcher.Infrastructure.Persistence;

/// <summary>
/// Opens the launcher database and applies its additive schema migrations. Every repository
/// that stores data in the launcher database uses this initializer so that the schema
/// version is owned in one place.
/// </summary>
internal static class LauncherDatabase
{
    /// <summary>
    /// Version 1 stores manual game paths; version 2 adds launch profiles; version 3 adds the launch
    /// method of a profile (ADR 0012); version 4 adds the disc image of a registration and the PCSX2
    /// method and options of a profile (ADR 0014).
    /// </summary>
    internal const int CurrentSchemaVersion = 4;

    internal static SqliteConnection Open(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var inMemory = string.Equals(databasePath, ":memory:", StringComparison.Ordinal);
        if (!inMemory && !Path.IsPathFullyQualified(databasePath))
        {
            throw new ArgumentException("The database path must be absolute.", nameof(databasePath));
        }

        if (!inMemory)
        {
            var directory = Path.GetDirectoryName(databasePath)
                ?? throw new ArgumentException("The database path must include a directory.", nameof(databasePath));
            Directory.CreateDirectory(directory);
        }

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5,
            Pooling = false
        }.ToString();
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            InitializeSchema(connection);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void InitializeSchema(SqliteConnection connection)
    {
        if (ReadVersion(connection, transaction: null) == CurrentSchemaVersion)
        {
            return;
        }

        // Another connection may migrate concurrently, so the version is read again under a write lock.
        using var transaction = connection.BeginTransaction(deferred: false);
        var version = ReadVersion(connection, transaction);
        if (version == CurrentSchemaVersion)
        {
            return;
        }

        if (version < 1)
        {
            Execute(
                connection,
                transaction,
                """
                CREATE TABLE IF NOT EXISTS manual_game_paths (
                    game_id TEXT NOT NULL PRIMARY KEY,
                    root_path TEXT NOT NULL,
                    executable_path TEXT NULL
                );
                """);
        }

        if (version < 2)
        {
            Execute(
                connection,
                transaction,
                """
                CREATE TABLE IF NOT EXISTS launch_profiles (
                    game_id TEXT NOT NULL PRIMARY KEY,
                    arguments_json TEXT NOT NULL,
                    working_directory TEXT NULL,
                    allow_multiple_instances INTEGER NOT NULL CHECK (allow_multiple_instances IN (0, 1))
                );
                """);
        }

        if (version < 3)
        {
            // Existing profiles keep the direct launch.
            Execute(
                connection,
                transaction,
                """
                ALTER TABLE launch_profiles ADD COLUMN launch_method TEXT NOT NULL DEFAULT 'Direct'
                    CHECK (launch_method IN ('Direct', 'Steam'));
                """);
        }

        if (version < 4)
        {
            // SQLite cannot change a CHECK constraint in place, so launch_profiles is rebuilt: every
            // row is copied with its method, and the new columns take their defaults. Any failure,
            // such as a stored row that breaks the v4 constraints, leaves the transaction
            // uncommitted, so the database stays at its old version, unchanged.
            Execute(connection, transaction, MigrationToVersion4Sql);
        }

        Execute(connection, transaction, $"PRAGMA user_version = {CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture)};");
        transaction.Commit();
    }

    /// <summary>The v3 to v4 step (ADR 0014, section 13). Internal for the migration tests.</summary>
    internal const string MigrationToVersion4Sql =
        """
        ALTER TABLE manual_game_paths ADD COLUMN disc_image_path TEXT NULL;
        CREATE TABLE launch_profiles_v4 (
            game_id TEXT NOT NULL PRIMARY KEY,
            arguments_json TEXT NOT NULL,
            working_directory TEXT NULL,
            allow_multiple_instances INTEGER NOT NULL CHECK (allow_multiple_instances IN (0, 1)),
            launch_method TEXT NOT NULL DEFAULT 'Direct' CHECK (launch_method IN ('Direct', 'Steam', 'Pcsx2')),
            emulator_executable_path TEXT NULL,
            emulator_start_fullscreen INTEGER NOT NULL DEFAULT 0 CHECK (emulator_start_fullscreen IN (0, 1)),
            emulator_exit_with_game INTEGER NOT NULL DEFAULT 1 CHECK (emulator_exit_with_game IN (0, 1))
        );
        INSERT INTO launch_profiles_v4 (game_id, arguments_json, working_directory, allow_multiple_instances, launch_method)
            SELECT game_id, arguments_json, working_directory, allow_multiple_instances, launch_method FROM launch_profiles;
        DROP TABLE launch_profiles;
        ALTER TABLE launch_profiles_v4 RENAME TO launch_profiles;
        """;

    private static int ReadVersion(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version is < 0 or > CurrentSchemaVersion)
        {
            throw new InvalidOperationException("The local launcher database was created by a newer version.");
        }

        return version;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
