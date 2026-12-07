using System.Globalization;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;
using Launcher.Installers;
using Microsoft.Data.Sqlite;

// Runs one installer operation in its own process so that tests can terminate it at a
// transaction boundary and then recover in a fresh process. Test use only.
//   <install|uninstall|recover> --workspace <dir> --game <id> --root <dir>
//   [--package <file> --mod <id> --version <v> --sha256 <hex> --size <bytes>]
//   [--fail <Checkpoint>[:<sequence>]] [--block <Checkpoint>[:<sequence>]]
//   batch --workspace <dir> --game <id> --root <dir> --entry <entry> [--entry <entry> ...] [--fail ...] [--block ...]
//     <entry> is remove:<mod>:<installed version>:<installed sha256>
//              | install:<mod>:<version>:<sha256>:<size>:<package>
//              | change:<mod>:<installed version>:<installed sha256>:<version>:<sha256>:<size>:<package>
//              | repair:<mod>:<version>:<sha256>:<size>:<package>
//     (the package path is last and may contain ':').
//   hold-sqlite-write --workspace <dir> --database <file> --kind <installations|profiles> [--tear-header <zero|newer>]
//     leaves an uncommitted SQLite write transaction open (see SqliteWriteHolder) until killed.
if (args.Length == 0)
{
    Console.Error.WriteLine("A command is required.");
    return 2;
}

var options = new Dictionary<string, string>(StringComparer.Ordinal);
var entries = new List<string>();
for (var index = 1; index + 1 < args.Length; index += 2)
{
    if (args[index] == "--entry")
    {
        entries.Add(args[index + 1]);
    }
    else
    {
        options[args[index]] = args[index + 1];
    }
}

string Option(string name) =>
    options.TryGetValue(name, out var value) ? value : throw new ArgumentException($"Missing option {name}.");

var workspace = Option("--workspace");
if (args[0] == "hold-sqlite-write")
{
    return SqliteWriteHolder.Run(workspace, Option("--database"), Option("--kind"), options.GetValueOrDefault("--tear-header"));
}

using var store = new SqliteInstallationStore(workspace);
var observer = new HostObserver(options.GetValueOrDefault("--fail"), options.GetValueOrDefault("--block"));
// Stands in for the workspace provider: the test's temporary workspace, with its identity recorded.
VerifiedWorkspace checkedWorkspace;
using (var workspaceRoot = new WindowsInstallationFileSystem().OpenRoot(workspace))
{
    checkedWorkspace = new VerifiedWorkspace(workspace, workspaceRoot.Id);
}

var installer = new BepInExInstaller(new WindowsInstallationFileSystem(), store, checkedWorkspace, observer);
var result = args[0] switch
{
    "install" => installer.Install(new ModInstallationRequest(
        Option("--game"),
        Option("--root"),
        Option("--package"),
        Option("--mod"),
        Option("--version"),
        Option("--sha256"),
        long.Parse(Option("--size"), CultureInfo.InvariantCulture))),
    "uninstall" => installer.Uninstall(new ModUninstallationRequest(Option("--game"), Option("--root"), Option("--mod"))),
    "recover" => installer.Recover(Option("--game"), Option("--root")),
    "batch" => installer.ApplyBatch(new ModBatchRequest(Option("--game"), Option("--root"), entries.Select(BatchEntries.Parse).ToList())),
    "loader-install" => new BepInExLoaderInstaller(
        new WindowsInstallationFileSystem(),
        store,
        store,
        checkedWorkspace,
        new BepInExLoaderPackagePolicy(
            Option("--version"),
            long.Parse(Option("--size"), CultureInfo.InvariantCulture),
            Option("--sha256"),
            Option("--entries").Split('|', StringSplitOptions.RemoveEmptyEntries),
            Option("--installed-files").Split('|', StringSplitOptions.RemoveEmptyEntries)),
        observer).Install(Option("--game"), Option("--root"), File.ReadAllBytes(Option("--package"))),
    "loader-uninstall" => new BepInExLoaderInstaller(
        new WindowsInstallationFileSystem(),
        store,
        store,
        checkedWorkspace,
        new BepInExLoaderPackagePolicy(
            Option("--version"),
            long.Parse(Option("--size"), CultureInfo.InvariantCulture),
            Option("--sha256"),
            Option("--entries").Split('|', StringSplitOptions.RemoveEmptyEntries),
            Option("--installed-files").Split('|', StringSplitOptions.RemoveEmptyEntries)),
        observer: observer).Uninstall(Option("--game"), Option("--root")),
    _ => throw new ArgumentException("Unknown command.")
};

Console.Out.WriteLine($"RESULT {result.Outcome}");
Console.Out.Flush();
return 0;

internal static class BatchEntries
{
    public static ModBatchRequestEntry Parse(string text)
    {
        var role = text[..text.IndexOf(':', StringComparison.Ordinal)];
        var parts = text.Split(':', role switch
        {
            "remove" => 4,
            "install" => 6,
            "change" => 8,
            "repair" => 6,
            _ => throw new ArgumentException("Unknown batch entry.")
        });
        return role switch
        {
            "remove" => ModBatchRequestEntry.Remove(parts[1], parts[2], parts[3]),
            "install" => ModBatchRequestEntry.Install(parts[1], parts[2], parts[5], parts[3], Size(parts[4])),
            "change" => ModBatchRequestEntry.Change(parts[1], parts[2], parts[3], parts[4], parts[7], parts[5], Size(parts[6])),
            _ => ModBatchRequestEntry.ForRepair(parts[1], parts[2], parts[5], parts[3], Size(parts[4]))
        };
    }

    private static long Size(string text) => long.Parse(text, CultureInfo.InvariantCulture);
}

internal sealed class HostObserver(string? fail, string? block) : IInstallationCheckpointObserver
{
    public void OnCheckpoint(InstallationCheckpoint checkpoint)
    {
        if (Matches(fail, checkpoint))
        {
            throw new IOException("Injected failure.");
        }

        if (Matches(block, checkpoint))
        {
            Console.Out.WriteLine($"BLOCKED {checkpoint.Kind} {checkpoint.Sequence}");
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        }
    }

    private static bool Matches(string? specification, InstallationCheckpoint checkpoint)
    {
        if (specification is null)
        {
            return false;
        }

        var parts = specification.Split(':');
        return parts[0] == checkpoint.Kind.ToString()
            && (parts.Length == 1 || int.Parse(parts[1], CultureInfo.InvariantCulture) == checkpoint.Sequence);
    }
}

/// <summary>
/// Leaves a launcher database in the state a process death inside a write transaction leaves it:
/// an uncommitted transaction, in the stores' truncate journal mode, that has rewritten every
/// user table and grown the file far beyond the page cache, so SQLite has already spilled
/// modified pages into the database file and the original pages live only in the rollback
/// journal. It prints <c>BLOCKED sqlite-write</c> and waits to be killed; the journal is then
/// hot. For the ownership store the real store (with its guard handles) is held open meanwhile,
/// as in the launcher. Test use only.
/// </summary>
internal static class SqliteWriteHolder
{
    public static int Run(string workspace, string databasePath, string kind, string? tearHeader = null)
    {
        using var store = kind switch
        {
            "installations" => new SqliteInstallationStore(workspace),
            "profiles" => null,
            _ => throw new ArgumentException("Unknown database kind.")
        };
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            DefaultTimeout = 5,
            Pooling = false
        }.ToString());
        connection.Open();
        Execute(connection, null, "PRAGMA foreign_keys = OFF; PRAGMA journal_mode = TRUNCATE; PRAGMA synchronous = FULL; PRAGMA cache_size = 10;");
        using var transaction = connection.BeginTransaction();
        if (tearHeader is not null)
        {
            // A torn page 1 is only possible while the writer is writing page 1, so page 1 is in
            // the journal, synced by the spill below before any page reaches the database file.
            // Rewriting user_version (same value) journals page 1, as a real header change would.
            long userVersion;
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "PRAGMA user_version;";
                userVersion = (long)command.ExecuteScalar()!;
            }

            Execute(connection, transaction, $"PRAGMA user_version = {userVersion.ToString(CultureInfo.InvariantCulture)};");
        }

        var tables = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                tables.Add(reader.GetString(0));
            }
        }

        if (tables.Count == 0)
        {
            throw new InvalidOperationException("The database has no tables to rewrite.");
        }

        foreach (var table in tables)
        {
            Execute(connection, transaction, $"DELETE FROM \"{table.Replace("\"", "\"\"", StringComparison.Ordinal)}\";");
        }

        Execute(
            connection,
            transaction,
            """
            CREATE TABLE crash_host_filler (data BLOB NOT NULL);
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 4000)
            INSERT INTO crash_host_filler SELECT randomblob(1024) FROM n;
            """);
        if (tearHeader is not null)
        {
            TearHeader(databasePath, tearHeader);
        }

        Console.Out.WriteLine("BLOCKED sqlite-write");
        Console.Out.Flush();
        Thread.Sleep(Timeout.Infinite);
        return 0;
    }

    /// <summary>
    /// Simulates page 1 torn by the death of the writer: its header is no longer a valid SQLite
    /// header ("zero") or claims a newer schema ("newer"). The original page 1 is in the hot journal,
    /// because every write transaction journals page 1 before changing it.
    /// </summary>
    private static void TearHeader(string databasePath, string mode)
    {
        using var stream = new FileStream(databasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        switch (mode)
        {
            case "zero":
                stream.Position = 0;
                stream.Write(new byte[16]);
                break;
            case "newer":
                stream.Position = 60;
                stream.Write([0x7F, 0xFF, 0xFF, 0xFF]);
                break;
            default:
                throw new ArgumentException("Unknown header tear.");
        }

        stream.Flush(flushToDisk: true);
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
