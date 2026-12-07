using Launcher.Core.Installations;

namespace Launcher.Installers.Tests;

/// <summary>Every conflict is reported before any change, and nothing is adopted, overwritten, or removed.</summary>
public sealed class BepInExInstallerConflictTests : IDisposable
{
    private readonly InstallerHarness harness = new();
    private readonly string elsewhere;

    public BepInExInstallerConflictTests()
    {
        elsewhere = Path.Combine(harness.Root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
    }

    public void Dispose() => harness.Dispose();

    private TestPackage Version1() => harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1());

    private TestPackage Version2() => harness.Package("2.0.0", BepInExInstallerLifecycleTests.Version2());

    private void InstallVersion1() => Assert.Equal(InstallationOutcome.Succeeded, harness.Install(Version1()).Outcome);

    private void AssertConflict(Func<IInstallationCheckpointObserver, InstallationResult> action, params InstallationConflict[] expected)
    {
        var before = InstallerHarness.Snapshot(harness.Root, "workspace");
        var state = harness.Store.LoadTarget(harness.TargetId);
        var observer = new RecordingObserver();

        var result = action(observer);

        Assert.Equal(InstallationOutcome.Conflict, result.Outcome);
        Assert.Equal(expected, result.Conflicts);
        Assert.Null(result.Kind);
        Assert.Empty(observer.Seen);
        Assert.Equal(before, InstallerHarness.Snapshot(harness.Root, "workspace"));
        var after = harness.Store.LoadTarget(harness.TargetId);
        Assert.Equal(state.Mods, after.Mods);
        Assert.Equal(state.Files, after.Files);
        Assert.Equal(state.Directories, after.Directories);
        harness.AssertWorkspaceClean();
    }

    private void AssertInstallConflict(TestPackage package, params InstallationConflict[] expected) =>
        AssertConflict(observer => harness.Install(package, observer), expected);

    private void AssertUninstallConflict(params InstallationConflict[] expected) =>
        AssertConflict(observer => harness.Uninstall(observer: observer), expected);

    [Fact]
    public void UnmanagedFileAtDestination_IsNotOverwritten()
    {
        Directory.CreateDirectory(harness.PluginPath("SampleMod"));
        File.WriteAllText(harness.PluginPath("SampleMod/Sample.dll"), "user file");

        AssertInstallConflict(Version1(), new InstallationConflict("SampleMod/Sample.dll", InstallationConflictKind.UnmanagedFile));
    }

    [Fact]
    public void UnmanagedFileWithIdenticalContent_IsNotAdopted()
    {
        Directory.CreateDirectory(harness.PluginPath("SampleMod"));
        File.WriteAllBytes(harness.PluginPath("SampleMod/Sample.dll"), BepInExInstallerLifecycleTests.SampleV1);

        AssertInstallConflict(Version1(), new InstallationConflict("SampleMod/Sample.dll", InstallationConflictKind.UnmanagedFile));
    }

    [Fact]
    public void UnmanagedFileWithDifferentCase_IsAConflict()
    {
        Directory.CreateDirectory(harness.PluginPath("SampleMod"));
        File.WriteAllText(harness.PluginPath("SampleMod/SAMPLE.DLL"), "user file");

        AssertInstallConflict(Version1(), new InstallationConflict("SampleMod/Sample.dll", InstallationConflictKind.UnmanagedFile));
    }

    [Fact]
    public void DirectoryAtFileDestination_IsAConflict()
    {
        Directory.CreateDirectory(harness.PluginPath("SampleMod/Sample.dll"));

        AssertInstallConflict(Version1(), new InstallationConflict("SampleMod/Sample.dll", InstallationConflictKind.UnexpectedDirectory));
    }

    [Fact]
    public void JunctionAtFileDestination_IsAConflict()
    {
        Directory.CreateDirectory(harness.PluginPath("SampleMod"));
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(harness.PluginPath("SampleMod/Sample.dll"), elsewhere));

        AssertInstallConflict(Version1(), new InstallationConflict("SampleMod/Sample.dll", InstallationConflictKind.ReparsePoint));
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
    }

    [Fact]
    public void FileSymbolicLinkAtFileDestination_IsAConflict()
    {
        Directory.CreateDirectory(harness.PluginPath("SampleMod"));
        var target = Path.Combine(elsewhere, "target.dll");
        File.WriteAllText(target, "outside");
        if (!FileSystemLinks.TryCreateFileLink(harness.PluginPath("SampleMod/Sample.dll"), target))
        {
            Assert.Skip("Creating file symbolic links requires Developer Mode or the symbolic-link privilege.");
        }

        AssertInstallConflict(Version1(), new InstallationConflict("SampleMod/Sample.dll", InstallationConflictKind.ReparsePoint));
        Assert.Equal("outside", File.ReadAllText(target));
    }

    [Fact]
    public void FileWhereADirectoryIsNeeded_BlocksEverythingBelowIt()
    {
        File.WriteAllText(harness.PluginPath("SampleMod"), "user file");

        AssertInstallConflict(Version1(), new InstallationConflict("SampleMod", InstallationConflictKind.UnexpectedFile));
    }

    [Fact]
    public void JunctionWhereADirectoryIsNeeded_IsNotFollowed()
    {
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(harness.PluginPath("SampleMod"), elsewhere));

        AssertInstallConflict(Version1(), new InstallationConflict("SampleMod", InstallationConflictKind.ReparsePoint));
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
    }

    [Fact]
    public void FileOwnedByAnotherMod_IsNotTaken()
    {
        var other = harness.Package(
            "1.0.0",
            new Dictionary<string, byte[]> { ["SampleMod/Sample.dll"] = BepInExInstallerLifecycleTests.SampleV2 },
            modId: "other-mod");
        Assert.True(harness.Install(other).Succeeded);

        AssertInstallConflict(Version1(), new InstallationConflict("SampleMod/Sample.dll", InstallationConflictKind.OwnedByOtherMod, "other-mod"));
    }

    [Fact]
    public void Update_WithModifiedReplacedFile_IsAConflict()
    {
        InstallVersion1();
        using (var stream = new FileStream(harness.PluginPath("SampleMod/Sample.dll"), FileMode.Open, FileAccess.Write))
        {
            stream.Write("edited"u8);
        }

        AssertInstallConflict(Version2(), new InstallationConflict("SampleMod/Sample.dll", InstallationConflictKind.ModifiedOwnedFile, InstallerHarness.ModId));
    }

    [Fact]
    public void Update_WithModifiedKeptFile_IsAConflict()
    {
        InstallVersion1();
        File.AppendAllText(harness.PluginPath("SampleMod/readme.txt"), "edited");

        AssertInstallConflict(Version2(), new InstallationConflict("SampleMod/readme.txt", InstallationConflictKind.ModifiedOwnedFile, InstallerHarness.ModId));
    }

    [Fact]
    public void Update_WithModifiedRemovedFile_IsAConflict()
    {
        InstallVersion1();
        File.AppendAllText(harness.PluginPath("SampleMod/config/settings.cfg"), "user setting=2\n");

        AssertInstallConflict(
            Version2(),
            new InstallationConflict("SampleMod/config/settings.cfg", InstallationConflictKind.ModifiedOwnedFile, InstallerHarness.ModId));
    }

    [Fact]
    public void Update_WithOwnedFileReplacedByIdenticalCopy_IsAConflict()
    {
        InstallVersion1();
        var path = harness.PluginPath("SampleMod/Sample.dll");
        File.Delete(path);
        File.WriteAllBytes(path, BepInExInstallerLifecycleTests.SampleV1);

        AssertInstallConflict(Version2(), new InstallationConflict("SampleMod/Sample.dll", InstallationConflictKind.ModifiedOwnedFile, InstallerHarness.ModId));
    }

    [Fact]
    public void Update_WithMissingOwnedFile_IsAConflict()
    {
        InstallVersion1();
        File.Delete(harness.PluginPath("SampleMod/Sample.dll"));

        AssertInstallConflict(Version2(), new InstallationConflict("SampleMod/Sample.dll", InstallationConflictKind.MissingOwnedFile, InstallerHarness.ModId));
    }

    [Fact]
    public void Update_WithHardLinkedKeptFile_IsAConflict()
    {
        InstallVersion1();
        Assert.True(FileSystemLinks.TryCreateHardLink(Path.Combine(elsewhere, "readme-link.txt"), harness.PluginPath("SampleMod/readme.txt")));

        AssertInstallConflict(Version2(), new InstallationConflict("SampleMod/readme.txt", InstallationConflictKind.HardLinkedFile, InstallerHarness.ModId));
    }

    [Fact]
    public void Update_WithOwnedFileOpenForWriting_IsAConflict()
    {
        InstallVersion1();
        using var writer = new FileStream(
            harness.PluginPath("SampleMod/Sample.dll"),
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete);

        AssertInstallConflict(Version2(), new InstallationConflict("SampleMod/Sample.dll", InstallationConflictKind.InUse, InstallerHarness.ModId));
    }

    [Fact]
    public void Update_WithOwnedDirectoryReplacedByJunction_IsAConflict()
    {
        InstallVersion1();
        var config = harness.PluginPath("SampleMod/config");
        Directory.Move(config, Path.Combine(elsewhere, "config"));
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(config, Path.Combine(elsewhere, "config")));

        AssertInstallConflict(
            Version2(),
            new InstallationConflict("SampleMod/config/settings.cfg", InstallationConflictKind.ReparsePoint, InstallerHarness.ModId));
        Assert.Equal(BepInExInstallerLifecycleTests.Settings, File.ReadAllBytes(Path.Combine(elsewhere, "config", "settings.cfg")));
    }

    [Fact]
    public void Uninstall_WithModifiedOwnedFile_IsAConflict()
    {
        InstallVersion1();
        File.AppendAllText(harness.PluginPath("SampleMod/readme.txt"), "edited");

        AssertUninstallConflict(new InstallationConflict("SampleMod/readme.txt", InstallationConflictKind.ModifiedOwnedFile, InstallerHarness.ModId));
    }

    [Fact]
    public void Uninstall_WithMissingOwnedFile_IsAConflict()
    {
        InstallVersion1();
        File.Delete(harness.PluginPath("SampleMod/readme.txt"));

        AssertUninstallConflict(new InstallationConflict("SampleMod/readme.txt", InstallationConflictKind.MissingOwnedFile, InstallerHarness.ModId));
    }

    [Fact]
    public void Uninstall_WithHardLinkedOwnedFile_IsAConflict()
    {
        InstallVersion1();
        Assert.True(FileSystemLinks.TryCreateHardLink(Path.Combine(elsewhere, "Sample-link.dll"), harness.PluginPath("SampleMod/Sample.dll")));

        AssertUninstallConflict(new InstallationConflict("SampleMod/Sample.dll", InstallationConflictKind.HardLinkedFile, InstallerHarness.ModId));
    }

    [Fact]
    public void Uninstall_WithOwnedFileOpenForWriting_IsAConflict()
    {
        InstallVersion1();
        using var writer = new FileStream(
            harness.PluginPath("SampleMod/Sample.dll"),
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete);

        AssertUninstallConflict(new InstallationConflict("SampleMod/Sample.dll", InstallationConflictKind.InUse, InstallerHarness.ModId));
    }
}
