using System.Globalization;
using System.Text.Json.Nodes;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;

namespace Launcher.Installers.Tests;

/// <summary>
/// A target is the game root's file identity: two supported game IDs naming the same root share
/// one lock, one ownership record, and one recovery gate. The installation workspace must be
/// outside the game root and must not contain it; the journal database can live separately.
/// </summary>
public sealed class BepInExInstallerTargetIdentityTests : IDisposable
{
    private const string OtherGameId = "skul";
    private const string OverlapMessage = "The installation workspace must be outside the game directory and must not contain it.";

    private readonly InstallerHarness harness = new();

    public void Dispose() => harness.Dispose();

    private static void AddOtherGame(JsonObject manifest) =>
        manifest["games"]!.AsArray().Add(new JsonObject { ["gameId"] = OtherGameId, ["versionConstraint"] = "*" });

    private static void OnlyOtherGame(JsonObject manifest) =>
        manifest["games"] = new JsonArray(new JsonObject { ["gameId"] = OtherGameId, ["versionConstraint"] = "*" });

    private InstallationResult InstallAs(string gameId, TestPackage package, BepInExInstaller? installer = null) =>
        (installer ?? harness.Installer()).Install(harness.Request(package) with { GameId = gameId }, TestContext.Current.CancellationToken);

    private InstallationResult UninstallAs(string gameId, string modId, BepInExInstaller? installer = null) =>
        (installer ?? harness.Installer()).Uninstall(
            new ModUninstallationRequest(gameId, harness.GameRoot, modId),
            TestContext.Current.CancellationToken);

    private TestPackage OtherMod() => harness.Package(
        "1.0.0",
        new Dictionary<string, byte[]> { ["Other/Other.dll"] = BepInExInstallerLifecycleTests.Extra },
        OnlyOtherGame,
        modId: "other-mod");

    private static List<string> AsOtherGame(List<string> arguments) =>
        arguments.Select(argument => argument == InstallerHarness.GameId ? OtherGameId : argument).ToList();

    [Fact]
    public void BothGameIds_ResolveToTheSameTarget()
    {
        var package = harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1(), AddOtherGame);

        Assert.Equal(InstallationOutcome.Succeeded, InstallAs(OtherGameId, package).Outcome);

        var installed = Assert.Single(harness.Store.LoadTarget(harness.TargetId).Mods);
        Assert.Equal(InstallerHarness.ModId, installed.ModId);
        Assert.Equal(InstallationOutcome.Succeeded, InstallAs(InstallerHarness.GameId, package).Outcome);
        Assert.Single(harness.Store.LoadTarget(harness.TargetId).Mods);
    }

    [Fact]
    public void OperationInProgress_MakesTheTargetBusyForTheOtherGameId()
    {
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var other = OtherMod();
        InstallationResult? install = null;
        InstallationResult? uninstall = null;
        InstallationResult? recover = null;
        var observer = new CheckpointAction(InstallationCheckpointKind.Staged, _ =>
        {
            install = InstallAs(OtherGameId, other);
            uninstall = UninstallAs(OtherGameId, InstallerHarness.ModId);
            recover = harness.Installer().Recover(OtherGameId, harness.GameRoot);
        });

        var result = harness.Install(harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1()), observer);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Equal(InstallationOutcome.Busy, install?.Outcome);
        Assert.Equal(InstallationOutcome.Busy, uninstall?.Outcome);
        Assert.Equal(InstallationOutcome.Busy, recover?.Outcome);
        Assert.False(Directory.Exists(harness.PluginPath("Other")));
        Assert.Equal(InstallerHarness.ModId, Assert.Single(harness.Store.LoadTarget(harness.TargetId).Mods).ModId);
        Assert.NotEqual(before.Tree, harness.SnapshotGame());
    }

    [Fact]
    public async Task OperationInAnotherProcess_MakesTheTargetBusyForTheOtherGameId()
    {
        var before = BepInExInstallerTransactionTests.Capture(harness);
        var package = harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1());
        var other = OtherMod();

        var running = await CrashHost.StartBlockedAsync(CrashHost.Install(harness, package), "Staged", "BLOCKED Staged -1");
        try
        {
            Assert.Equal(InstallationOutcome.Busy, InstallAs(OtherGameId, other).Outcome);
            Assert.Equal(InstallationOutcome.Busy, harness.Installer().Recover(OtherGameId, harness.GameRoot).Outcome);
            Assert.Equal(InstallationOutcome.Busy, await CrashHost.RunAsync(AsOtherGame(CrashHost.Recover(harness))));
        }
        finally
        {
            await CrashHost.KillAsync(running);
        }

        var recovered = harness.Installer().Recover(OtherGameId, harness.GameRoot);

        Assert.Equal(InstallationOutcome.Succeeded, recovered.Outcome);
        Assert.Equal("Recovered interrupted operations: 0 completed and 1 rolled back.", recovered.Message);
        BepInExInstallerTransactionTests.AssertUnchanged(harness, before);
    }

    [Fact]
    public void FilesOwnedUnderOneGameId_ConflictForTheOtherGameId()
    {
        Assert.True(harness.Install(harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1())).Succeeded);
        var before = harness.SnapshotGame();
        var rival = harness.Package(
            "1.0.0",
            new Dictionary<string, byte[]> { ["SampleMod/Sample.dll"] = BepInExInstallerLifecycleTests.Extra },
            OnlyOtherGame,
            modId: "rival-mod");

        var result = InstallAs(OtherGameId, rival);

        Assert.Equal(InstallationOutcome.Conflict, result.Outcome);
        Assert.Equal(
            new InstallationConflict("SampleMod/Sample.dll", InstallationConflictKind.OwnedByOtherMod, InstallerHarness.ModId),
            Assert.Single(result.Conflicts));
        Assert.Equal(before, harness.SnapshotGame());
        Assert.Equal(InstallerHarness.ModId, Assert.Single(harness.Store.LoadTarget(harness.TargetId).Mods).ModId);

        Assert.Equal(InstallationOutcome.Succeeded, UninstallAs(OtherGameId, InstallerHarness.ModId).Outcome);
        Assert.False(File.Exists(harness.PluginPath("SampleMod/Sample.dll")));
        Assert.Empty(harness.Store.LoadTarget(harness.TargetId).Mods);
    }

    [Fact]
    public async Task UnrecoverableTransaction_BlocksTheOtherGameIdUntilRepaired()
    {
        BepInExInstallerTransactionTests.Prepare(harness, Scenario.Update);
        var update = harness.Package("2.0.0", BepInExInstallerLifecycleTests.Version2());
        await CrashHost.KillAtAsync(CrashHost.Install(harness, update), "BeforeCommit", "BLOCKED BeforeCommit -1");
        var transaction = Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
        var backup = Assert.Single(transaction.Operations, operation =>
            operation.Kind == InstallationOperationKind.BackupFile && operation.Path == "SampleMod/Sample.dll");
        var backupPath = Path.Combine(harness.Workspace, "transactions",
            transaction.Id.ToString(CultureInfo.InvariantCulture), backup.WorkspaceName!);
        var original = FileHolders.Explain(() => File.ReadAllBytes(backupPath), backupPath);
        var damaged = (byte[])original.Clone();
        damaged[0] ^= 0xFF;
        FileHolders.Explain(() => File.WriteAllBytes(backupPath, damaged), backupPath);
        var other = OtherMod();

        Assert.Equal(InstallationOutcome.RecoveryRequired, InstallAs(OtherGameId, other).Outcome);
        Assert.Equal(InstallationOutcome.RecoveryRequired, UninstallAs(OtherGameId, InstallerHarness.ModId).Outcome);
        Assert.Equal(InstallationOutcome.RecoveryRequired, harness.Installer().Recover(OtherGameId, harness.GameRoot).Outcome);
        Assert.False(Directory.Exists(harness.PluginPath("Other")));

        FileHolders.Explain(() => File.WriteAllBytes(backupPath, original), backupPath);

        Assert.Equal(InstallationOutcome.Succeeded, InstallAs(OtherGameId, other).Outcome);
        Assert.Equal(BepInExInstallerLifecycleTests.SampleV1, File.ReadAllBytes(harness.PluginPath("SampleMod/Sample.dll")));
        Assert.Equal(BepInExInstallerLifecycleTests.Extra, File.ReadAllBytes(harness.PluginPath("Other/Other.dll")));
        Assert.Equal(2, harness.Store.LoadTarget(harness.TargetId).Mods.Count);
        harness.AssertWorkspaceClean();
    }

    [Fact]
    public void WorkspaceThatIsTheGameRoot_IsRejected()
    {
        var alias = harness.GameRoot.ToUpperInvariant();
        Assert.NotEqual(harness.GameRoot, alias);
        using var store = new SqliteInstallationStore(harness.GameRoot);

        AssertRejected(store, alias, OverlapMessage);
    }

    [Fact]
    public void WorkspaceInsideTheGameRoot_IsRejected()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(harness.GameRoot, "workspace")).FullName;
        using var store = new SqliteInstallationStore(workspace);

        AssertRejected(store, workspace, OverlapMessage);
    }

    [Fact]
    public void WorkspaceContainingTheGameRoot_IsRejected()
    {
        using var store = new SqliteInstallationStore(harness.Root);

        AssertRejected(store, harness.Root, OverlapMessage);
    }

    [Fact]
    public void DatabaseCanBeSeparateFromTheSameVolumeWorkspace()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(harness.Root, "other-workspace")).FullName;
        var databaseDirectory = Directory.CreateDirectory(Path.Combine(harness.Root, "database")).FullName;
        using var store = new SqliteInstallationStore(databaseDirectory);
        var installer = new BepInExInstaller(new WindowsInstallationFileSystem(), store, TestWorkspace.Verify(workspace));
        var package = harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1());

        Assert.Equal(InstallationOutcome.Succeeded, InstallAs(InstallerHarness.GameId, package, installer).Outcome);
        Assert.True(File.Exists(Path.Combine(databaseDirectory, SqliteInstallationStore.DatabaseFileName)));
        Assert.False(File.Exists(Path.Combine(workspace, SqliteInstallationStore.DatabaseFileName)));
        Assert.Equal(InstallationOutcome.Succeeded, UninstallAs(InstallerHarness.GameId, InstallerHarness.ModId, installer).Outcome);
        Assert.Empty(store.LoadTarget(harness.TargetId).Mods);
    }

    private void AssertRejected(IInstallationStore store, string workspace, string message)
    {
        var package = harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1());
        var before = harness.SnapshotGame();
        var installer = new BepInExInstaller(new WindowsInstallationFileSystem(), store, TestWorkspace.Verify(workspace));

        var results = new[]
        {
            InstallAs(InstallerHarness.GameId, package, installer),
            UninstallAs(InstallerHarness.GameId, InstallerHarness.ModId, installer),
            installer.Recover(InstallerHarness.GameId, harness.GameRoot)
        };

        Assert.All(results, result =>
        {
            Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
            Assert.Equal(message, result.Message);
        });
        Assert.Equal(before, harness.SnapshotGame());
        Assert.False(Directory.Exists(Path.Combine(workspace, "transactions")));
        Assert.Empty(store.LoadTarget(harness.TargetId).Mods);
        Assert.Empty(store.LoadUnfinishedTransactions(harness.TargetId));
    }
}
