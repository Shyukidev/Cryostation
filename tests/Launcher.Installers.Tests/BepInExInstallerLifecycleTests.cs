using Launcher.Core.Installations;

namespace Launcher.Installers.Tests;

public sealed class BepInExInstallerLifecycleTests : IDisposable
{
    internal static readonly byte[] SampleV1 = InstallerHarness.Content("sample assembly v1");
    internal static readonly byte[] SampleV2 = InstallerHarness.Content("sample assembly v2");
    internal static readonly byte[] Settings = InstallerHarness.Content("setting=1\n");
    internal static readonly byte[] Readme = InstallerHarness.Content("Sample readme.\n");
    internal static readonly byte[] Extra = InstallerHarness.Content("new in v2");

    private readonly InstallerHarness harness = new();

    public void Dispose() => harness.Dispose();

    internal static Dictionary<string, byte[]> Version1() => new()
    {
        ["SampleMod/Sample.dll"] = SampleV1,
        ["SampleMod/config/settings.cfg"] = Settings,
        ["SampleMod/readme.txt"] = Readme
    };

    /// <summary>Replaces Sample.dll, keeps readme.txt, adds extra/New.dll, and removes config/settings.cfg.</summary>
    internal static Dictionary<string, byte[]> Version2() => new()
    {
        ["SampleMod/Sample.dll"] = SampleV2,
        ["SampleMod/readme.txt"] = Readme,
        ["SampleMod/extra/New.dll"] = Extra
    };

    [Fact]
    public void Install_PlacesOnlyDeclaredFilesAndRecordsTheirOwnership()
    {
        File.WriteAllText(harness.PluginPath("Unmanaged.dll"), "user plugin");
        var package = harness.Package("1.0.0", Version1());

        var result = harness.Install(package);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Equal(InstallationTransactionKind.Install, result.Kind);
        Assert.Equal(SampleV1, File.ReadAllBytes(harness.PluginPath("SampleMod/Sample.dll")));
        Assert.Equal(Settings, File.ReadAllBytes(harness.PluginPath("SampleMod/config/settings.cfg")));
        Assert.Equal(Readme, File.ReadAllBytes(harness.PluginPath("SampleMod/readme.txt")));
        Assert.Equal("user plugin", File.ReadAllText(harness.PluginPath("Unmanaged.dll")));

        var snapshot = harness.SnapshotGame();
        var state = harness.Store.LoadTarget(harness.TargetId);
        Assert.Equal([new InstalledMod(InstallerHarness.ModId, "1.0.0", package.Sha256)], state.Mods);
        Assert.Equal(
            ["SampleMod/config/settings.cfg", "SampleMod/readme.txt", "SampleMod/Sample.dll"],
            state.Files.Select(file => file.Path).Order(StringComparer.OrdinalIgnoreCase));
        foreach (var file in state.Files)
        {
            Assert.Equal(snapshot["BepInEx/plugins/" + file.Path].Id, file.ObjectId);
            Assert.Equal(snapshot["BepInEx/plugins/" + file.Path].Sha256, file.Sha256);
        }

        Assert.Equal(
            ["SampleMod", "SampleMod/config"],
            state.Directories.Select(directory => directory.Path).Order(StringComparer.Ordinal));
        harness.AssertWorkspaceClean();
    }

    [Fact]
    public void Install_SameReleaseAgain_ChangesNothing()
    {
        var package = harness.Package("1.0.0", Version1());
        Assert.True(harness.Install(package).Succeeded);
        var before = harness.SnapshotGame();
        var observer = new RecordingObserver();

        var result = harness.Install(package, observer);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Null(result.Kind);
        Assert.Empty(observer.Seen);
        Assert.Equal(before, harness.SnapshotGame());
    }

    [Fact]
    public void Update_ReplacesKeepsAddsAndRemovesFiles()
    {
        Assert.True(harness.Install(harness.Package("1.0.0", Version1())).Succeeded);
        var before = harness.SnapshotGame();
        var package = harness.Package("2.0.0", Version2());

        var result = harness.Install(package);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Equal(InstallationTransactionKind.Update, result.Kind);
        var after = harness.SnapshotGame();
        Assert.Equal(SampleV2, File.ReadAllBytes(harness.PluginPath("SampleMod/Sample.dll")));
        Assert.Equal(Extra, File.ReadAllBytes(harness.PluginPath("SampleMod/extra/New.dll")));
        Assert.Equal(before["BepInEx/plugins/SampleMod/readme.txt"], after["BepInEx/plugins/SampleMod/readme.txt"]);
        Assert.False(Directory.Exists(harness.PluginPath("SampleMod/config")));

        var state = harness.Store.LoadTarget(harness.TargetId);
        Assert.Equal([new InstalledMod(InstallerHarness.ModId, "2.0.0", package.Sha256)], state.Mods);
        Assert.Equal(
            ["SampleMod/extra/New.dll", "SampleMod/readme.txt", "SampleMod/Sample.dll"],
            state.Files.Select(file => file.Path).Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(
            ["SampleMod", "SampleMod/extra"],
            state.Directories.Select(directory => directory.Path).Order(StringComparer.Ordinal));
        harness.AssertWorkspaceClean();
    }

    [Fact]
    public void Uninstall_RemovesOnlyOwnedFilesAndCreatedEmptyDirectories()
    {
        Directory.CreateDirectory(harness.PluginPath("Shared"));
        File.WriteAllText(harness.PluginPath("Unmanaged.dll"), "user plugin");
        var before = harness.SnapshotGame();
        var files = Version1();
        files["Shared/SampleShared.dll"] = SampleV1;
        Assert.True(harness.Install(harness.Package("1.0.0", files)).Succeeded);

        var result = harness.Uninstall();

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Equal(InstallationTransactionKind.Uninstall, result.Kind);
        Assert.Equal(before, harness.SnapshotGame());
        var state = harness.Store.LoadTarget(harness.TargetId);
        Assert.Empty(state.Mods);
        Assert.Empty(state.Files);
        Assert.Empty(state.Directories);
        harness.AssertWorkspaceClean();
    }

    [Fact]
    public void Uninstall_KeepsCreatedDirectoryThatHoldsUserFiles()
    {
        Assert.True(harness.Install(harness.Package("1.0.0", Version1())).Succeeded);
        File.WriteAllText(harness.PluginPath("SampleMod/user.txt"), "user data");

        Assert.True(harness.Uninstall().Succeeded);

        Assert.Equal(["user.txt"], Directory.EnumerateFileSystemEntries(harness.PluginPath("SampleMod")).Select(Path.GetFileName));
        Assert.Equal("user data", File.ReadAllText(harness.PluginPath("SampleMod/user.txt")));
        Assert.Equal(["SampleMod"], harness.Store.LoadTarget(harness.TargetId).Directories.Select(directory => directory.Path));
    }

    [Fact]
    public void Uninstall_ModThatIsNotInstalled_IsRejected()
    {
        var result = harness.Uninstall();

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
    }

    [Fact]
    public void CreatedDirectory_SharedByTwoMods_IsRemovedWithTheLastOwner()
    {
        var first = harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Shared/First.dll"] = SampleV1 }, modId: "first-mod");
        var second = harness.Package("1.0.0", new Dictionary<string, byte[]> { ["Shared/Second.dll"] = SampleV2 }, modId: "second-mod");
        Assert.True(harness.Install(first).Succeeded);
        Assert.True(harness.Install(second).Succeeded);

        Assert.True(harness.Uninstall("first-mod").Succeeded);
        Assert.True(File.Exists(harness.PluginPath("Shared/Second.dll")));

        Assert.True(harness.Uninstall("second-mod").Succeeded);
        Assert.False(Directory.Exists(harness.PluginPath("Shared")));
        Assert.Empty(harness.Store.LoadTarget(harness.TargetId).Directories);
    }

    [Fact]
    public void Install_ForSkul_UsesTheSameAdapter()
    {
        var package = harness.Package("1.0.0", Version1(), manifest =>
            manifest["games"] = new System.Text.Json.Nodes.JsonArray(
                new System.Text.Json.Nodes.JsonObject { ["gameId"] = "skul", ["versionConstraint"] = "*" }));
        var request = harness.Request(package) with { GameId = "skul" };

        var result = harness.Installer().Install(request, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Equal(SampleV1, File.ReadAllBytes(harness.PluginPath("SampleMod/Sample.dll")));
    }
}
