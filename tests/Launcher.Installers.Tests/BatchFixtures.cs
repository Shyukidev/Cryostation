using System.Globalization;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;
using Microsoft.Data.Sqlite;

namespace Launcher.Installers.Tests;

/// <summary>The batches of the ADR 0013 test plan (section 11).</summary>
public enum BatchScenario
{
    /// <summary>B1: a repair with a missing file and intact files.</summary>
    RepairWithAMissingFile,

    /// <summary>B2: a repair of a mod whose files are all gone and whose created folders were deleted.</summary>
    RepairWithEverythingGone,

    /// <summary>B3: one remove, one update, one downgrade, one package replacement and one add.</summary>
    SwitchOfFiveKinds,

    /// <summary>B4: a switch whose add places a path freed by its remove.</summary>
    SwitchIntoAFreedPath,

    /// <summary>B5: two adds only.</summary>
    TwoAdds
}

/// <summary>Per-directory letter-case sensitivity on NTFS, for fixture folders only.</summary>
internal static class CaseSensitivity
{
    /// <summary>
    /// Makes an empty fixture directory distinguish letter case (<c>fsutil file setCaseSensitiveInfo</c>,
    /// which works without elevation on a directory the user owns). Returns null when it is enabled,
    /// otherwise the reason it could not be, for the test to report as its skip reason.
    /// </summary>
    public static string? TryEnable(string directory)
    {
        var fsutil = Path.Combine(Environment.SystemDirectory, "fsutil.exe");
        if (!File.Exists(fsutil))
        {
            return "fsutil.exe is not available, so no case-sensitive fixture folder can be made.";
        }

        var start = new System.Diagnostics.ProcessStartInfo(fsutil)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "file", "setCaseSensitiveInfo", directory, "enable" })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            return $"Per-directory case sensitivity could not be enabled without elevation (fsutil exit {process.ExitCode}): {output.Trim()}";
        }

        // Proven, not assumed: two names that differ only in letter case must both exist.
        var probe = Path.Combine(directory, "case-probe");
        File.WriteAllText(probe, "lower");
        File.WriteAllText(Path.Combine(directory, "CASE-PROBE"), "upper");
        var distinct = File.ReadAllText(probe) == "lower";
        File.Delete(Path.Combine(directory, "CASE-PROBE"));
        File.Delete(probe);
        return distinct ? null : "fsutil reported success, but the folder does not distinguish letter case.";
    }
}

/// <summary>Builds the ADR 0013 batches on temporary fixture games and runs them in or out of process.</summary>
internal static class BatchFixtures
{
    internal static readonly byte[] AlphaV1 = InstallerHarness.Content("alpha v1");
    internal static readonly byte[] BetaV1 = InstallerHarness.Content("beta v1");
    internal static readonly byte[] BetaV2 = InstallerHarness.Content("beta v2");
    internal static readonly byte[] BetaReadme = InstallerHarness.Content("beta readme");
    internal static readonly byte[] BetaExtra = InstallerHarness.Content("beta extra in v2");
    internal static readonly byte[] GammaV1 = InstallerHarness.Content("gamma v1");
    internal static readonly byte[] GammaV2 = InstallerHarness.Content("gamma v2");
    internal static readonly byte[] DeltaA = InstallerHarness.Content("delta package a");
    internal static readonly byte[] DeltaB = InstallerHarness.Content("delta package b");
    internal static readonly byte[] Epsilon = InstallerHarness.Content("epsilon");
    internal static readonly byte[] AlphaShared = InstallerHarness.Content("alpha shared plugin");
    internal static readonly byte[] ZetaShared = InstallerHarness.Content("zeta shared plugin");

    /// <summary>Installs the scenario's starting mods (and damages them for a repair), then returns the batch.</summary>
    public static List<ModBatchRequestEntry> Prepare(InstallerHarness harness, BatchScenario scenario)
    {
        switch (scenario)
        {
            case BatchScenario.RepairWithAMissingFile:
            {
                var installed = Installed(harness, InstallerHarness.ModId, "1.0.0", BepInExInstallerLifecycleTests.Version1());
                File.Delete(harness.PluginPath("SampleMod/readme.txt"));
                return [Repair(installed)];
            }

            case BatchScenario.RepairWithEverythingGone:
            {
                var installed = Installed(harness, InstallerHarness.ModId, "1.0.0", BepInExInstallerLifecycleTests.Version1());
                Directory.Delete(harness.PluginPath("SampleMod"), recursive: true);
                return [Repair(installed)];
            }

            case BatchScenario.SwitchOfFiveKinds:
            {
                var alpha = Installed(harness, "alpha", "1.0.0", new() { ["Alpha/Alpha.dll"] = AlphaV1 });
                var beta = Installed(harness, "beta", "1.0.0", new() { ["Beta/Beta.dll"] = BetaV1, ["Beta/readme.txt"] = BetaReadme });
                var gamma = Installed(harness, "gamma", "2.0.0", new() { ["Gamma/Gamma.dll"] = GammaV2 });
                var delta = Installed(harness, "delta", "1.0.0", new() { ["Delta/Delta.dll"] = DeltaA });
                return
                [
                    Remove(alpha),
                    Change(beta, harness.Package(
                        "2.0.0",
                        new Dictionary<string, byte[]> { ["Beta/Beta.dll"] = BetaV2, ["Beta/readme.txt"] = BetaReadme, ["Beta/extra/New.dll"] = BetaExtra },
                        modId: "beta")),
                    Change(gamma, harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Gamma/Gamma.dll"] = GammaV1 }, modId: "gamma")),
                    Change(delta, harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Delta/Delta.dll"] = DeltaB }, modId: "delta")),
                    Add(harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Epsilon/Epsilon.dll"] = Epsilon }, modId: "epsilon"))
                ];
            }

            case BatchScenario.SwitchIntoAFreedPath:
            {
                var alpha = Installed(harness, "alpha", "1.0.0", new() { ["Shared/Plugin.dll"] = AlphaShared });
                return
                [
                    Remove(alpha),
                    Add(harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Shared/Plugin.dll"] = ZetaShared }, modId: "zeta"))
                ];
            }

            default:
                return
                [
                    Add(harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Alpha/Alpha.dll"] = AlphaV1 }, modId: "alpha")),
                    Add(harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Beta/Beta.dll"] = BetaV1 }, modId: "beta"))
                ];
        }
    }

    /// <summary>The mods and versions that the scenario's completed batch records.</summary>
    public static string[] ExpectedMods(BatchScenario scenario) => scenario switch
    {
        BatchScenario.RepairWithAMissingFile or BatchScenario.RepairWithEverythingGone => [$"{InstallerHarness.ModId} 1.0.0"],
        BatchScenario.SwitchOfFiveKinds => ["beta 2.0.0", "delta 1.0.0", "epsilon 1.0.0", "gamma 1.0.0"],
        BatchScenario.SwitchIntoAFreedPath => ["zeta 1.0.0"],
        _ => ["alpha 1.0.0", "beta 1.0.0"]
    };

    public static TestPackage Installed(InstallerHarness harness, string modId, string version, Dictionary<string, byte[]> files)
    {
        var package = harness.Package(version, files, modId: modId);
        var result = harness.Install(package);
        Assert.True(result.Succeeded, result.Message);
        return package;
    }

    public static ModBatchRequestEntry Add(TestPackage package) =>
        ModBatchRequestEntry.Install(package.ModId, package.Version, package.Path, package.Sha256, package.Size);

    public static ModBatchRequestEntry Remove(TestPackage installed) =>
        ModBatchRequestEntry.Remove(installed.ModId, installed.Version, installed.Sha256);

    public static ModBatchRequestEntry Change(TestPackage installed, TestPackage next) =>
        ModBatchRequestEntry.Change(installed.ModId, installed.Version, installed.Sha256, next.Version, next.Path, next.Sha256, next.Size);

    public static ModBatchRequestEntry Repair(TestPackage installed) =>
        ModBatchRequestEntry.ForRepair(installed.ModId, installed.Version, installed.Path, installed.Sha256, installed.Size);

    public static BepInExInstaller Installer(
        InstallerHarness harness,
        IInstallationCheckpointObserver? observer = null,
        Func<string, long>? freeSpace = null) =>
        new(new WindowsInstallationFileSystem(), harness.Store, TestWorkspace.Verify(harness.Workspace), observer, null, freeSpace);

    public static InstallationResult Apply(
        InstallerHarness harness,
        IReadOnlyList<ModBatchRequestEntry> entries,
        IInstallationCheckpointObserver? observer = null,
        CancellationToken? cancellationToken = null,
        Func<string, long>? freeSpace = null) =>
        Installer(harness, observer, freeSpace).ApplyBatch(
            new ModBatchRequest(InstallerHarness.GameId, harness.GameRoot, entries),
            cancellationToken ?? TestContext.Current.CancellationToken);

    public static InstallationResult Check(
        InstallerHarness harness,
        IReadOnlyList<ModBatchRequestEntry> entries,
        Func<string, long>? freeSpace = null) =>
        Installer(harness, freeSpace: freeSpace).CheckBatch(
            new ModBatchRequest(InstallerHarness.GameId, harness.GameRoot, entries),
            TestContext.Current.CancellationToken);

    /// <summary>The crash host command line of a batch.</summary>
    public static List<string> Arguments(InstallerHarness harness, IEnumerable<ModBatchRequestEntry> entries)
    {
        List<string> arguments = ["batch", "--workspace", harness.Workspace, "--game", InstallerHarness.GameId, "--root", harness.GameRoot];
        foreach (var entry in entries)
        {
            arguments.Add("--entry");
            arguments.Add(entry.Role switch
            {
                ModBatchEntryRole.Remove => $"remove:{entry.ModId}:{entry.ExpectedVersion}:{entry.ExpectedPackageSha256}",
                ModBatchEntryRole.Install => $"install:{entry.ModId}:{entry.Version}:{entry.PackageSha256}:{Size(entry)}:{entry.PackagePath}",
                ModBatchEntryRole.Change =>
                    $"change:{entry.ModId}:{entry.ExpectedVersion}:{entry.ExpectedPackageSha256}:{entry.Version}:{entry.PackageSha256}:{Size(entry)}:{entry.PackagePath}",
                _ => $"repair:{entry.ModId}:{entry.Version}:{entry.PackageSha256}:{Size(entry)}:{entry.PackagePath}"
            });
        }

        return arguments;
    }

    public static List<string> Mods(InstallerHarness harness) =>
        harness.Store.LoadTarget(harness.TargetId).Mods.Select(mod => $"{mod.ModId} {mod.Version}").ToList();

    public static SortedDictionary<string, (string Kind, string? Sha256)> Content(SortedDictionary<string, EntrySnapshot> tree) =>
        new(tree.ToDictionary(entry => entry.Key, entry => (entry.Value.Kind, entry.Value.Sha256)), StringComparer.Ordinal);

    /// <summary>Every owned file is in the tree with the recorded file ID and content.</summary>
    public static void AssertOwnershipMatchesTree(InstallerHarness harness)
    {
        var tree = harness.SnapshotGame();
        foreach (var file in harness.Store.LoadTarget(harness.TargetId).Files)
        {
            var entry = tree[(file.Base == InstallationPathBase.BepInEx ? "BepInEx/" : "BepInEx/plugins/") + file.Path];
            Assert.Equal(file.ObjectId, entry.Id);
            Assert.Equal(file.Sha256, entry.Sha256);
        }
    }

    /// <summary>Rows of the journal table, read through a separate read-only connection.</summary>
    public static long TransactionRows(InstallerHarness harness)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(harness.Workspace, SqliteInstallationStore.DatabaseFileName),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM transactions;";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>
    /// Runs SQL on the ownership database while the harness store stays open: the truncate journal
    /// keeps SQLite from deleting the journal file, which the store holds as a guard.
    /// </summary>
    public static void ExecuteSql(InstallerHarness harness, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(harness.Workspace, SqliteInstallationStore.DatabaseFileName),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        connection.Open();
        using (var mode = connection.CreateCommand())
        {
            mode.CommandText = "PRAGMA journal_mode = TRUNCATE;";
            mode.ExecuteScalar();
        }

        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Every stored value (with its storage class) of one journal row, its batch mods and its operations.</summary>
    public static List<string> JournalDump(InstallerHarness harness, long transactionId)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(harness.Workspace, SqliteInstallationStore.DatabaseFileName),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        connection.Open();
        var rows = new List<string>();
        foreach (var table in new[] { ("transactions", "id"), ("transaction_mods", "transaction_id"), ("transaction_operations", "transaction_id") })
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {table.Item1} WHERE {table.Item2} = $id ORDER BY rowid;";
            command.Parameters.AddWithValue("$id", transactionId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(table.Item1 + ": " + string.Join(" | ", Enumerable.Range(0, reader.FieldCount)
                    .Select(index => reader.GetValue(index) is var value && value is DBNull ? "NULL" : $"{value.GetType().Name}:{Convert.ToString(value, CultureInfo.InvariantCulture)}")));
            }
        }

        return rows;
    }

    public static string TransactionDirectory(InstallerHarness harness, long transactionId) =>
        Path.Combine(harness.Workspace, "transactions", transactionId.ToString(CultureInfo.InvariantCulture));

    private static string Size(ModBatchRequestEntry entry) => entry.PackageSizeBytes.ToString(CultureInfo.InvariantCulture);
}
