using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;
using Microsoft.Data.Sqlite;

namespace Launcher.Installers.Tests;

public sealed class BepInExLoaderInstallerTests : IDisposable
{
    private const string PinnedDoorstopConfig =
        "[General]\r\nenabled = true\r\ntarget_assembly=BepInEx\\core\\BepInEx.Preloader.dll\r\n"
        + "[UnityMono]\r\ndll_search_path_override =\r\n";

    private readonly TemporaryDirectory _temporary = new();
    private readonly string _gameRoot;
    private readonly string _workspace;
    private readonly string _packagePath;
    private readonly SqliteInstallationStore _store;
    private readonly BepInExLoaderInstaller _installer;
    private readonly BepInExLoaderPackagePolicy _policy;
    private readonly byte[] _package;

    public BepInExLoaderInstallerTests()
    {
        _gameRoot = Path.Combine(_temporary.Path, "game");
        _workspace = Path.Combine(_temporary.Path, "workspace");
        Directory.CreateDirectory(_gameRoot);
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(Path.Combine(_gameRoot, "MonoBleedingEdge"));
        File.WriteAllBytes(Path.Combine(_gameRoot, "UnityPlayer.dll"), [0x4D, 0x5A, 0x00]);
        _store = new SqliteInstallationStore(_workspace);
        (_policy, _package) = CreatePackage();
        _packagePath = Path.Combine(_temporary.Path, "test-loader.zip");
        File.WriteAllBytes(_packagePath, _package);
        _installer = new BepInExLoaderInstaller(
            new WindowsInstallationFileSystem(),
            _store,
            _store,
            TestWorkspace.Verify(_workspace),
            _policy);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _store.Dispose();
        _temporary.Dispose();
    }

    [Fact]
    public void Install_StagesOnlyPinnedFilesAndCreatesThePluginDirectory()
    {
        var result = Install(_package);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Equal(InstallationTransactionKind.Install, result.Kind);
        Assert.True(File.Exists(Path.Combine(_gameRoot, "winhttp.dll")));
        Assert.True(File.Exists(Path.Combine(_gameRoot, "BepInEx", "core", "BepInEx.dll")));
        Assert.True(Directory.Exists(Path.Combine(_gameRoot, "BepInEx", "plugins")));
        Assert.False(File.Exists(Path.Combine(_gameRoot, "changelog.txt")));
        Assert.Empty(_store.LoadTarget(InstallerHarness.TargetIdFor(_gameRoot)).Mods);

        var owned = Assert.IsType<BepInExLoaderInstallation>(
            _store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
        Assert.Equal("5.4.23.6", owned.Version);
        Assert.Equal(2, owned.Files.Count);
        Assert.All(owned.Files, file => Assert.Null(file.OriginalBackup));
        Assert.Equal(BepInExLoaderState.InstalledByCryostation, _installer.GetStatus("inscryption", _gameRoot).State);
    }

    [Fact]
    public void InstallAndUninstallSupportTheX86PinnedPolicy()
    {
        var (policy, package) = CreatePackage(BepInExLoaderArchitecture.X86);
        var installer = new BepInExLoaderInstaller(
            new WindowsInstallationFileSystem(),
            _store,
            _store,
            TestWorkspace.Verify(_workspace),
            policy);

        var install = installer.Install("inscryption", _gameRoot, package, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Succeeded, install.Outcome);
        var owned = Assert.IsType<BepInExLoaderInstallation>(
            _store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
        Assert.Equal(policy.PackageSha256, owned.PackageSha256);
        Assert.Equal(BepInExLoaderState.InstalledByCryostation, installer.GetStatus("inscryption", _gameRoot).State);

        var uninstall = installer.Uninstall("inscryption", _gameRoot, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Succeeded, uninstall.Outcome);
        Assert.Null(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
    }

    [Fact]
    public void EveryPublicWayToThePinnedLoaderNamesItsArchitecture()
    {
        // Only the version is shared by both builds; size, hash, address and policy differ per
        // architecture and must not have an architecture-neutral public shortcut (that meant x64).
        var publicStatics = typeof(BepInExLoaderRelease)
            .GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(member => member.MemberType is System.Reflection.MemberTypes.Field or System.Reflection.MemberTypes.Property)
            .Select(member => member.Name)
            .ToArray();
        Assert.Equal(["Version"], publicStatics);
        Assert.All(
            typeof(BepInExLoaderInstaller).GetConstructors(),
            constructor => Assert.Contains(
                constructor.GetParameters(),
                parameter => parameter.ParameterType == typeof(BepInExLoaderArchitecture)));
        Assert.NotEqual(
            BepInExLoaderRelease.ForArchitecture(BepInExLoaderArchitecture.X86).PackageSha256,
            BepInExLoaderRelease.ForArchitecture(BepInExLoaderArchitecture.X64).PackageSha256);
        Assert.Equal(BepInExLoaderArchitecture.X86, BepInExLoaderRelease.ArchitectureForGame("inscryption"));
        Assert.Equal(BepInExLoaderArchitecture.X64, BepInExLoaderRelease.ArchitectureForGame("skul"));
    }

    [Fact]
    public void KnownDifferentArchitectureLoaderCanBeSafelyUninstalled()
    {
        var x64Pin = BepInExLoaderRelease.PolicyFor(BepInExLoaderArchitecture.X64);
        var files = x64Pin.ArchiveEntries.ToDictionary(
            name => name,
            name => name == "BepInEx/core/BepInEx.dll"
                ? InstallerHarness.CreateAssembly("BepInEx", new Version(5, 4, 23, 0))
                : System.Text.Encoding.UTF8.GetBytes(name),
            StringComparer.Ordinal);
        var (fixturePolicy, package) = CreatePackage(files, x64Pin.InstalledFiles);
        var loaderStore = new PackagePinOverrideLoaderStore(_store, x64Pin.PackageSha256);
        var x64Installer = new BepInExLoaderInstaller(
            new WindowsInstallationFileSystem(),
            _store,
            loaderStore,
            TestWorkspace.Verify(_workspace),
            fixturePolicy);
        var originalWinhttp = new byte[] { 0x11, 0x22, 0x33 };
        const string originalDoorstop = "target_assembly=original.dll";
        File.WriteAllBytes(Path.Combine(_gameRoot, "winhttp.dll"), originalWinhttp);
        File.WriteAllText(Path.Combine(_gameRoot, "doorstop_config.ini"), originalDoorstop);
        var before = InstallerHarness.Snapshot(_gameRoot);

        var install = x64Installer.Install("inscryption", _gameRoot, package, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Succeeded, install.Outcome);
        var x86Installer = new BepInExLoaderInstaller(
            new WindowsInstallationFileSystem(),
            _store,
            loaderStore,
            TestWorkspace.Verify(_workspace),
            BepInExLoaderRelease.PolicyFor(BepInExLoaderArchitecture.X86));
        Assert.Equal(
            BepInExLoaderState.InstalledByCryostationIncompatible,
            x86Installer.GetStatus("inscryption", _gameRoot).State);

        var uninstall = x86Installer.Uninstall("inscryption", _gameRoot, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Succeeded, uninstall.Outcome);
        Assert.Equal(
            before.Where(entry => entry.Value.Kind == "file").ToDictionary(entry => entry.Key, entry => entry.Value),
            InstallerHarness.Snapshot(_gameRoot)
                .Where(entry => entry.Value.Kind == "file")
                .ToDictionary(entry => entry.Key, entry => entry.Value));
        Assert.Equal(originalWinhttp, File.ReadAllBytes(Path.Combine(_gameRoot, "winhttp.dll")));
        Assert.Equal(originalDoorstop, File.ReadAllText(Path.Combine(_gameRoot, "doorstop_config.ini")));
        Assert.Null(loaderStore.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
    }

    [Fact]
    public void Install_ExistingBepInEx5UsesItAsIsWithoutAdoptingIt()
    {
        InstallerHarness.CreateGame(_gameRoot, new Version(5, 4, 21, 0));
        var before = InstallerHarness.Snapshot(_gameRoot);

        var result = Install(ReadOnlyMemory<byte>.Empty);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Contains("as-is", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(BepInExLoaderState.InstalledExternally, _installer.GetStatus("inscryption", _gameRoot).State);
        Assert.Null(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
        Assert.Equal(before, InstallerHarness.Snapshot(_gameRoot));
    }

    [Fact]
    public void GetStatus_ReportsModifiedForAnUnrecognizedOwnershipPin()
    {
        Assert.True(Install(_package).Succeeded);
        var (x86Policy, _) = CreatePackage(BepInExLoaderArchitecture.X86);
        var x86Installer = new BepInExLoaderInstaller(
            new WindowsInstallationFileSystem(),
            _store,
            _store,
            TestWorkspace.Verify(_workspace),
            x86Policy);

        Assert.Equal(BepInExLoaderState.Modified, x86Installer.GetStatus("inscryption", _gameRoot).State);
        Assert.NotNull(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
    }

    [Fact]
    public void Install_RejectsPackageDigestMismatchWithoutChangingTheGame()
    {
        var before = InstallerHarness.Snapshot(_gameRoot);
        var tampered = _package.ToArray();
        tampered[^1] ^= 0xFF;

        var result = Install(tampered);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(before, InstallerHarness.Snapshot(_gameRoot));
        Assert.Null(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
    }

    [Fact]
    public void Install_RejectsUnsafeArchivePathEvenWhenItMatchesTheTestPin()
    {
        const string unsafePath = "../escape.txt";
        var (policy, package) = CreatePackage(
            new Dictionary<string, byte[]> { [unsafePath] = "not installed"u8.ToArray() },
            [unsafePath]);
        var installer = new BepInExLoaderInstaller(
            new WindowsInstallationFileSystem(),
            _store,
            _store,
            TestWorkspace.Verify(_workspace),
            policy);
        var before = InstallerHarness.Snapshot(_gameRoot);

        var result = installer.Install("inscryption", _gameRoot, package, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(before, InstallerHarness.Snapshot(_gameRoot));
        Assert.False(File.Exists(Path.Combine(_temporary.Path, "escape.txt")));
    }

    [Fact]
    public void Install_BackupsPreExistingLoaderFilesAndUninstallRestoresThemExactly()
    {
        var originalWinHttp = "pre-existing winhttp content"u8.ToArray();
        var originalConfig = "pre-existing doorstop configuration"u8.ToArray();
        File.WriteAllBytes(Path.Combine(_gameRoot, "winhttp.dll"), originalWinHttp);
        File.WriteAllBytes(Path.Combine(_gameRoot, "doorstop_config.ini"), originalConfig);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["winhttp.dll"] = [0x4D, 0x5A, 0x11],
            ["doorstop_config.ini"] = "loader config"u8.ToArray(),
            ["BepInEx/core/BepInEx.dll"] = InstallerHarness.CreateAssembly("BepInEx", new Version(5, 4, 23, 0)),
            ["changelog.txt"] = "Release notes are not installed."u8.ToArray()
        };
        var (policy, package) = CreatePackage(files, ["winhttp.dll", "doorstop_config.ini", "BepInEx/core/BepInEx.dll"]);
        var installer = new BepInExLoaderInstaller(
            new WindowsInstallationFileSystem(),
            _store,
            _store,
            TestWorkspace.Verify(_workspace),
            policy);

        var result = installer.Install("inscryption", _gameRoot, package, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        var installed = Assert.IsType<BepInExLoaderInstallation>(
            _store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
        var originalWinHttpBackup = Assert.IsType<BepInExLoaderOriginalFileBackup>(
            installed.Files.Single(file => file.Path == "winhttp.dll").OriginalBackup);
        var originalConfigBackup = Assert.IsType<BepInExLoaderOriginalFileBackup>(
            installed.Files.Single(file => file.Path == "doorstop_config.ini").OriginalBackup);
        Assert.Equal(originalWinHttp, File.ReadAllBytes(Path.Combine(_workspace, "transactions",
            originalWinHttpBackup.TransactionId.ToString(), originalWinHttpBackup.WorkspaceName)));
        Assert.Equal(originalConfig, File.ReadAllBytes(Path.Combine(_workspace, "transactions",
            originalConfigBackup.TransactionId.ToString(), originalConfigBackup.WorkspaceName)));
        Assert.NotEqual(originalWinHttp, File.ReadAllBytes(Path.Combine(_gameRoot, "winhttp.dll")));
        Assert.NotEqual(originalConfig, File.ReadAllBytes(Path.Combine(_gameRoot, "doorstop_config.ini")));

        var uninstall = installer.Uninstall("inscryption", _gameRoot, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Succeeded, uninstall.Outcome);
        Assert.Equal(originalWinHttp, File.ReadAllBytes(Path.Combine(_gameRoot, "winhttp.dll")));
        Assert.Equal(originalConfig, File.ReadAllBytes(Path.Combine(_gameRoot, "doorstop_config.ini")));
        Assert.Null(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
        Assert.False(Directory.Exists(Path.Combine(_workspace, "transactions", originalWinHttpBackup.TransactionId.ToString())));
    }

    [Fact]
    public void Install_ReportsUnsafeDestinationConflictPathsWithoutChangingThem()
    {
        Directory.CreateDirectory(Path.Combine(_gameRoot, "winhttp.dll"));
        var before = InstallerHarness.Snapshot(_gameRoot);

        var result = Install(_package);

        Assert.Equal(InstallationOutcome.Conflict, result.Outcome);
        Assert.Contains("winhttp.dll", result.Message, StringComparison.Ordinal);
        Assert.Equal(before, InstallerHarness.Snapshot(_gameRoot));
        Assert.Null(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
    }

    [Theory]
    [InlineData("[UnityDoorstop]\r\ntargetAssembly=do-not-preserve.dll\r\ndllSearchPathOverride=2020.3.34\r\n", "2020.3.34")]
    [InlineData("[UnityMono]\ndll_search_path_override = 2020.3.34\n", "2020.3.34")]
    [InlineData("\uFEFF[unitymono]\ndll_search_path_override=\"Libraries\\2020.3.34\"\n", "Libraries/2020.3.34")]
    [InlineData("[UnityDoorstop] ; libraries\ndllSearchPathOverride=2020.3.34\n", "2020.3.34")]
    [InlineData("[UnityMono] # libraries\ndll_search_path_override=\"Unity libraries\\2020.3.34\"\n", "Unity libraries/2020.3.34")]
    public void Install_PreservesExistingMonoSearchPathAndUninstallRestoresOriginalConfig(
        string originalConfig,
        string relativeDirectory)
    {
        var libraryDirectory = Path.Combine(_gameRoot, relativeDirectory.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(libraryDirectory);
        File.WriteAllText(Path.Combine(libraryDirectory, "mscorlib.dll"), "existing library sentinel");
        var configPath = Path.Combine(_gameRoot, "doorstop_config.ini");
        File.WriteAllText(configPath, originalConfig);
        var before = InstallerHarness.Snapshot(_gameRoot);
        var (policy, package) = CreateDoorstopPackage();
        var installer = new BepInExLoaderInstaller(
            new WindowsInstallationFileSystem(), _store, _store, TestWorkspace.Verify(_workspace), policy);

        var result = installer.Install("skul", _gameRoot, package, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        var expectedConfig = PinnedDoorstopConfig.Replace(
            "dll_search_path_override =", "dll_search_path_override = " + relativeDirectory.Replace('/', '\\'),
            StringComparison.Ordinal);
        Assert.Equal(expectedConfig, File.ReadAllText(configPath));
        Assert.Equal("existing library sentinel", File.ReadAllText(Path.Combine(libraryDirectory, "mscorlib.dll")));
        var owned = Assert.IsType<BepInExLoaderInstallation>(
            _store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
        var configOwner = Assert.Single(owned.Files, file => file.Path == "doorstop_config.ini");
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(configPath))), configOwner.Sha256);
        Assert.Equal(new FileInfo(configPath).Length, configOwner.SizeBytes);
        Assert.Equal(policy.PackageSha256, owned.PackageSha256);
        var backup = Assert.IsType<BepInExLoaderOriginalFileBackup>(configOwner.OriginalBackup);
        Assert.Equal(Encoding.UTF8.GetBytes(originalConfig), File.ReadAllBytes(Path.Combine(
            _workspace, "transactions", backup.TransactionId.ToString(), backup.WorkspaceName)));
        Assert.Equal(BepInExLoaderState.InstalledByCryostation, installer.GetStatus("skul", _gameRoot).State);
        using (var originalArchive = new ZipArchive(new MemoryStream(package)))
        {
            foreach (var owner in owned.Files.Where(file => file.Path != "doorstop_config.ini"))
            {
                using var entry = originalArchive.GetEntry(owner.Path)!.Open();
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(entry)), owner.Sha256);
            }
        }

        Assert.True(installer.Uninstall("skul", _gameRoot, TestContext.Current.CancellationToken).Succeeded);
        Assert.Equal(
            before.Where(entry => entry.Value.Kind == "file").ToDictionary(entry => entry.Key, entry => entry.Value),
            InstallerHarness.Snapshot(_gameRoot).Where(entry => entry.Value.Kind == "file")
                .ToDictionary(entry => entry.Key, entry => entry.Value));
        Assert.Null(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
        using var root = new WindowsInstallationFileSystem().OpenRoot(_gameRoot);
        using var restored = root.OpenFile("doorstop_config.ini");
        Assert.Equal(backup.ObjectId, restored.Describe().Id.ToString());
    }

    [Theory]
    [InlineData("[UnityMono]\ndll_search_path_override =\n")]
    [InlineData("[UnityDoorstop]\ndllSearchPathOverride=\"\"\n")]
    [InlineData("# dllSearchPathOverride=2020.3.34\n[Other]\ndll_search_path_override=2020.3.34\n")]
    public void Install_DoesNotInventAnOverrideWhenNoneIsActive(string originalConfig)
    {
        File.WriteAllText(Path.Combine(_gameRoot, "doorstop_config.ini"), originalConfig);
        Directory.CreateDirectory(Path.Combine(_gameRoot, "2020.3.34"));
        var (policy, package) = CreateDoorstopPackage();
        var installer = new BepInExLoaderInstaller(
            new WindowsInstallationFileSystem(), _store, _store, TestWorkspace.Verify(_workspace), policy);

        var result = installer.Install("skul", _gameRoot, package, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(PinnedDoorstopConfig, File.ReadAllText(Path.Combine(_gameRoot, "doorstop_config.ini")));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("safe/../outside")]
    [InlineData(@"C:\outside")]
    [InlineData(@"\\server\share")]
    [InlineData("/outside")]
    [InlineData("safe;other")]
    [InlineData("%TEMP%")]
    [InlineData("safe#comment")]
    [InlineData("safe/CON")]
    [InlineData("safe/")]
    [InlineData(".")]
    public void Install_RejectsUnsafeMonoSearchPathsWithoutChangingFiles(string searchPath)
    {
        var configPath = Path.Combine(_gameRoot, "doorstop_config.ini");
        File.WriteAllText(configPath, "[UnityDoorstop]\ndllSearchPathOverride=" + searchPath + "\n");
        var before = InstallerHarness.Snapshot(_gameRoot);
        var (policy, package) = CreateDoorstopPackage();
        var installer = new BepInExLoaderInstaller(
            new WindowsInstallationFileSystem(), _store, _store, TestWorkspace.Verify(_workspace), policy);

        var result = installer.Install("skul", _gameRoot, package, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Contains("search path", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, InstallerHarness.Snapshot(_gameRoot));
        Assert.Null(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
        using var probe = File.Open(configPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("file")]
    [InlineData("junction")]
    public void Install_RequiresAnExistingContainedMonoLibraryDirectory(string kind)
    {
        var libraryDirectory = Path.Combine(_gameRoot, "libraries");
        var outside = Path.Combine(_temporary.Path, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "sentinel.txt"), "outside");
        if (kind == "file")
        {
            File.WriteAllText(libraryDirectory, "not a directory");
        }
        else if (kind == "junction")
        {
            Assert.True(FileSystemLinks.TryCreateDirectoryLink(libraryDirectory, outside));
        }

        File.WriteAllText(Path.Combine(_gameRoot, "doorstop_config.ini"),
            "[UnityMono]\ndll_search_path_override=libraries\n");
        var before = InstallerHarness.Snapshot(_gameRoot);
        var (policy, package) = CreateDoorstopPackage();
        var installer = new BepInExLoaderInstaller(
            new WindowsInstallationFileSystem(), _store, _store, TestWorkspace.Verify(_workspace), policy);

        var result = installer.Install("skul", _gameRoot, package, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(before, InstallerHarness.Snapshot(_gameRoot));
        Assert.Equal("outside", File.ReadAllText(Path.Combine(outside, "sentinel.txt")));
        Assert.Null(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("invalid-encoding")]
    [InlineData("oversized")]
    [InlineData("unsupported-package-config")]
    [InlineData("malformed-section")]
    [InlineData("section-trailer")]
    public void Install_RejectsUnprovableConfigurationMigrationBeforeChangingFiles(string kind)
    {
        Directory.CreateDirectory(Path.Combine(_gameRoot, "libraries"));
        var original = kind switch
        {
            "duplicate" => "[UnityMono]\ndll_search_path_override=libraries\ndll_search_path_override=libraries\n"u8.ToArray(),
            "invalid-encoding" => new byte[] { 0xFF, 0xFE, 0x41 },
            "oversized" => Encoding.UTF8.GetBytes(new string('x', 16385)),
            "malformed-section" => "[UnityDoorstop\ndllSearchPathOverride=libraries\n"u8.ToArray(),
            "section-trailer" => "[UnityDoorstop] unexpected\ndllSearchPathOverride=libraries\n"u8.ToArray(),
            _ => "[UnityDoorstop]\ndllSearchPathOverride=libraries\n"u8.ToArray()
        };
        var configPath = Path.Combine(_gameRoot, "doorstop_config.ini");
        File.WriteAllBytes(configPath, original);
        File.WriteAllText(Path.Combine(_gameRoot, "winhttp.dll"), "original shim");
        var before = InstallerHarness.Snapshot(_gameRoot);
        var (policy, package) = CreateDoorstopPackage(
            kind == "unsupported-package-config" ? "[General]\nenabled=true\n" : PinnedDoorstopConfig);
        var installer = new BepInExLoaderInstaller(
            new WindowsInstallationFileSystem(), _store, _store, TestWorkspace.Verify(_workspace), policy);

        var result = installer.Install("skul", _gameRoot, package, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(before, InstallerHarness.Snapshot(_gameRoot));
        Assert.Null(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
        using var configProbe = File.Open(configPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var shimProbe = File.Open(Path.Combine(_gameRoot, "winhttp.dll"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Theory]
    [InlineData(16384, true)]
    [InlineData(16385, false)]
    public void MonoSearchPathMigrationEnforcesTheExactConfigurationSizeLimit(int byteCount, bool accepted)
    {
        const string setting = "[UnityDoorstop]\ndllSearchPathOverride=libraries\n";
        var original = "#" + new string('x', byteCount - setting.Length - 2) + "\n" + setting;
        var configPath = Path.Combine(_gameRoot, "doorstop_config.ini");
        File.WriteAllText(configPath, original);
        Assert.Equal(byteCount, new FileInfo(configPath).Length);
        Directory.CreateDirectory(Path.Combine(_gameRoot, "libraries"));
        var before = InstallerHarness.Snapshot(_gameRoot);
        var (policy, package) = CreateDoorstopPackage();
        var installer = new BepInExLoaderInstaller(
            new WindowsInstallationFileSystem(), _store, _store, TestWorkspace.Verify(_workspace), policy);

        var result = installer.Install("skul", _gameRoot, package, TestContext.Current.CancellationToken);

        Assert.Equal(accepted ? InstallationOutcome.Succeeded : InstallationOutcome.Rejected, result.Outcome);
        if (accepted)
        {
            Assert.Contains("dll_search_path_override = libraries", File.ReadAllText(configPath), StringComparison.Ordinal);
            Assert.True(installer.Uninstall("skul", _gameRoot, TestContext.Current.CancellationToken).Succeeded);
            Assert.Equal(original, File.ReadAllText(configPath));
        }
        else
        {
            Assert.Equal(before, InstallerHarness.Snapshot(_gameRoot));
            Assert.Null(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
        }
    }

    [Fact]
    public void ChangedDerivedConfigurationStillBlocksUninstall()
    {
        const string original = "[UnityDoorstop]\ndllSearchPathOverride=libraries\n";
        Directory.CreateDirectory(Path.Combine(_gameRoot, "libraries"));
        var configPath = Path.Combine(_gameRoot, "doorstop_config.ini");
        File.WriteAllText(configPath, original);
        var (policy, package) = CreateDoorstopPackage();
        var installer = new BepInExLoaderInstaller(
            new WindowsInstallationFileSystem(), _store, _store, TestWorkspace.Verify(_workspace), policy);
        Assert.True(installer.Install("skul", _gameRoot, package, TestContext.Current.CancellationToken).Succeeded);
        File.AppendAllText(configPath, "# user change\n");
        var before = InstallerHarness.Snapshot(_gameRoot);

        Assert.Equal(BepInExLoaderState.Modified, installer.GetStatus("skul", _gameRoot).State);
        var result = installer.Uninstall("skul", _gameRoot, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(before, InstallerHarness.Snapshot(_gameRoot));
        var owned = Assert.IsType<BepInExLoaderInstallation>(
            _store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
        var backup = owned.Files.Single(file => file.Path == "doorstop_config.ini").OriginalBackup!;
        Assert.Equal(original, File.ReadAllText(Path.Combine(
            _workspace, "transactions", backup.TransactionId.ToString(), backup.WorkspaceName)));
    }

    [Theory]
    [InlineData("BeforeCommit", false)]
    [InlineData("Committed", true)]
    public async Task ConfiguredLoaderCrashRecoveryPreservesConfigurationAndOwnership(string checkpoint, bool committed)
    {
        const string original = "[UnityDoorstop]\ndllSearchPathOverride=libraries\n";
        Directory.CreateDirectory(Path.Combine(_gameRoot, "libraries"));
        var configPath = Path.Combine(_gameRoot, "doorstop_config.ini");
        File.WriteAllText(configPath, original);
        var (policy, package) = CreateDoorstopPackage();
        File.WriteAllBytes(_packagePath, package);
        var installer = new BepInExLoaderInstaller(
            new WindowsInstallationFileSystem(), _store, _store, TestWorkspace.Verify(_workspace), policy);

        await CrashHost.KillAtAsync(
            CrashHost.LoaderInstall(_workspace, _gameRoot, _packagePath, policy),
            checkpoint, $"BLOCKED {checkpoint} -1");

        var recovery = new BepInExInstaller(new WindowsInstallationFileSystem(), _store, TestWorkspace.Verify(_workspace))
            .Recover("skul", _gameRoot);

        Assert.True(recovery.Succeeded, recovery.Message);
        Assert.Empty(_store.LoadUnfinishedTransactions(InstallerHarness.TargetIdFor(_gameRoot)));
        if (committed)
        {
            Assert.Equal(BepInExLoaderState.InstalledByCryostation, installer.GetStatus("skul", _gameRoot).State);
            Assert.Contains("dll_search_path_override = libraries", File.ReadAllText(configPath), StringComparison.Ordinal);
            Assert.True(installer.Uninstall("skul", _gameRoot, TestContext.Current.CancellationToken).Succeeded);
        }

        Assert.Equal(original, File.ReadAllText(configPath));
        Assert.Null(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
    }

    [Fact]
    public void InstallAgain_DoesNotRedownloadOrChangeAnOwnedInstallation()
    {
        Assert.True(Install(_package).Succeeded);
        var before = InstallerHarness.Snapshot(_gameRoot);

        var result = Install(ReadOnlyMemory<byte>.Empty);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Contains("already installed", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, InstallerHarness.Snapshot(_gameRoot));
    }

    [Fact]
    public void Uninstall_RemovesOnlyUnchangedCryostationFilesAndKeepsDirectoriesAndUserFiles()
    {
        Assert.True(Install(_package).Succeeded);
        var userPath = Path.Combine(_gameRoot, "BepInEx", "plugins", "user.txt");
        File.WriteAllText(userPath, "user data");

        var result = Uninstall();

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.False(File.Exists(Path.Combine(_gameRoot, "winhttp.dll")));
        Assert.False(File.Exists(Path.Combine(_gameRoot, "BepInEx", "core", "BepInEx.dll")));
        Assert.Equal("user data", File.ReadAllText(userPath));
        Assert.True(Directory.Exists(Path.Combine(_gameRoot, "BepInEx", "plugins")));
        Assert.Null(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
    }

    [Fact]
    public void Uninstall_RefusesToRemoveChangedOwnedFiles()
    {
        Assert.True(Install(_package).Succeeded);
        var loaderPath = Path.Combine(_gameRoot, "BepInEx", "core", "BepInEx.dll");
        File.WriteAllText(loaderPath, "modified by user");
        var before = InstallerHarness.Snapshot(_gameRoot);

        var result = Uninstall();

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(before, InstallerHarness.Snapshot(_gameRoot));
        Assert.NotNull(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
    }

    [Fact]
    public void Uninstall_DoesNotRestoreOriginalOverAChangedLoaderFile()
    {
        var original = "pre-existing shim"u8.ToArray();
        File.WriteAllBytes(Path.Combine(_gameRoot, "winhttp.dll"), original);
        Assert.True(Install(_package).Succeeded);
        var changed = "user changed loader file"u8.ToArray();
        File.WriteAllBytes(Path.Combine(_gameRoot, "winhttp.dll"), changed);
        var before = InstallerHarness.Snapshot(_gameRoot);

        var result = Uninstall();

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(before, InstallerHarness.Snapshot(_gameRoot));
        Assert.Equal(changed, File.ReadAllBytes(Path.Combine(_gameRoot, "winhttp.dll")));
        Assert.NotNull(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
    }

    [Fact]
    public void ChangedOriginalBackupBlocksUninstallAndPreservesCurrentTargetFiles()
    {
        File.WriteAllText(Path.Combine(_gameRoot, "winhttp.dll"), "pre-existing shim");
        Assert.True(Install(_package).Succeeded);
        var owned = _store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot))!;
        var backup = owned.Files.Single(file => file.Path == "winhttp.dll").OriginalBackup!;
        var backupPath = Path.Combine(_workspace, "transactions", backup.TransactionId.ToString(), backup.WorkspaceName);
        File.WriteAllText(backupPath, "modified backup");
        var before = InstallerHarness.Snapshot(_gameRoot);

        Assert.Equal(BepInExLoaderState.Modified, _installer.GetStatus("inscryption", _gameRoot).State);
        var result = Uninstall();

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(before, InstallerHarness.Snapshot(_gameRoot));
        Assert.NotNull(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
    }

    [Fact]
    public async Task ProcessCrashDuringPreExistingFileBackupRestoresTheOriginal()
    {
        var original = "pre-existing shim"u8.ToArray();
        File.WriteAllBytes(Path.Combine(_gameRoot, "winhttp.dll"), original);

        await CrashHost.KillAtAsync(
            CrashHost.LoaderInstall(_workspace, _gameRoot, _packagePath, _policy),
            "OperationApplied:3",
            "BLOCKED OperationApplied 3");

        var recovery = new BepInExInstaller(new WindowsInstallationFileSystem(), _store, TestWorkspace.Verify(_workspace))
            .Recover("inscryption", _gameRoot);

        Assert.True(recovery.Succeeded, $"{recovery.Message} {DescribeUnfinishedTransactions()}");
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(_gameRoot, "winhttp.dll")));
        Assert.False(Directory.Exists(Path.Combine(_gameRoot, "BepInEx")));
        Assert.Null(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
    }

    /// <summary>
    /// ADR 0015, schema v5: a loader journal interrupted under a v4 store keeps its meaning after the
    /// migration (its operations get the plugins base, which the resolver ignores for the loader's
    /// owner ID) and is rolled back or finished by the v5 store exactly as before.
    /// </summary>
    [Theory]
    [InlineData("OperationApplied:3", false)]
    [InlineData("Committed", true)]
    public async Task AnInterruptedLoaderJournalOfAVersion4Store_IsMigratedAndRecovered(string checkpoint, bool committed)
    {
        var original = "pre-existing shim"u8.ToArray();
        File.WriteAllBytes(Path.Combine(_gameRoot, "winhttp.dll"), original);
        await CrashHost.KillAtAsync(
            CrashHost.LoaderInstall(_workspace, _gameRoot, _packagePath, _policy),
            checkpoint,
            $"BLOCKED {checkpoint.Replace(':', ' ')}{(checkpoint.Contains(':', StringComparison.Ordinal) ? string.Empty : " -1")}");
        var interrupted = Assert.Single(_store.LoadUnfinishedTransactions(InstallerHarness.TargetIdFor(_gameRoot)));
        Assert.Equal(IBepInExLoaderStore.TransactionOwnerId, interrupted.ModId);
        _store.Dispose();
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_workspace, SqliteInstallationStore.DatabaseFileName),
            Pooling = false
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA foreign_keys = OFF; BEGIN; " + BatchJournalTests.RebuildAsVersion4Sql + " COMMIT;";
            command.ExecuteNonQuery();
        }

        using var migrated = new SqliteInstallationStore(_workspace);
        var row = Assert.Single(migrated.LoadUnfinishedTransactions(InstallerHarness.TargetIdFor(_gameRoot)));
        Assert.Equal((interrupted.Id, interrupted.ModId, interrupted.State, interrupted.Format), (row.Id, row.ModId, row.State, row.Format));
        Assert.Equal(interrupted.Operations, row.Operations);

        var recovery = new BepInExInstaller(new WindowsInstallationFileSystem(), migrated, TestWorkspace.Verify(_workspace)).Recover("inscryption", _gameRoot);

        Assert.True(recovery.Succeeded, recovery.Message);
        Assert.Empty(migrated.LoadUnfinishedTransactions(InstallerHarness.TargetIdFor(_gameRoot)));
        if (committed)
        {
            Assert.NotNull(migrated.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
            Assert.True(File.Exists(Path.Combine(_gameRoot, "BepInEx", "core", "BepInEx.dll")));
        }
        else
        {
            Assert.Equal(original, File.ReadAllBytes(Path.Combine(_gameRoot, "winhttp.dll")));
            Assert.False(Directory.Exists(Path.Combine(_gameRoot, "BepInEx")));
            Assert.Null(migrated.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
        }
    }

    [Fact]
    public async Task CommittedLoaderInstallRecoveryKeepsItsOriginalBackup()
    {
        var original = "pre-existing shim"u8.ToArray();
        File.WriteAllBytes(Path.Combine(_gameRoot, "winhttp.dll"), original);

        await CrashHost.KillAtAsync(
            CrashHost.LoaderInstall(_workspace, _gameRoot, _packagePath, _policy),
            "Committed",
            "BLOCKED Committed -1");

        var recovered = Install(_package);

        Assert.Equal(InstallationOutcome.Succeeded, recovered.Outcome);
        var owned = _store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot))!;
        var backup = owned.Files.Single(file => file.Path == "winhttp.dll").OriginalBackup!;
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(_workspace, "transactions",
            backup.TransactionId.ToString(), backup.WorkspaceName)));
        Assert.Equal(BepInExLoaderState.InstalledByCryostation, _installer.GetStatus("inscryption", _gameRoot).State);
    }

    [Fact]
    public async Task ProcessCrashDuringOriginalRestorationCanRollBackWithoutLosingEitherVersion()
    {
        var original = "pre-existing shim"u8.ToArray();
        File.WriteAllBytes(Path.Combine(_gameRoot, "winhttp.dll"), original);
        Assert.True(Install(_package).Succeeded);

        await CrashHost.KillAtAsync(
            CrashHost.LoaderUninstall(_workspace, _gameRoot, _policy),
            "OperationApplied:3",
            "BLOCKED OperationApplied 3");

        var recovery = new BepInExInstaller(new WindowsInstallationFileSystem(), _store, TestWorkspace.Verify(_workspace))
            .Recover("inscryption", _gameRoot);

        Assert.True(recovery.Succeeded, $"{recovery.Message} {DescribeUnfinishedTransactions()}");
        Assert.NotEqual(original, File.ReadAllBytes(Path.Combine(_gameRoot, "winhttp.dll")));
        Assert.NotNull(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
        Assert.Equal(BepInExLoaderState.InstalledByCryostation, _installer.GetStatus("inscryption", _gameRoot).State);
    }

    [Fact]
    public async Task CommittedUninstallRecoveryCleansOriginalBackupAfterRestoration()
    {
        var original = "pre-existing shim"u8.ToArray();
        File.WriteAllBytes(Path.Combine(_gameRoot, "winhttp.dll"), original);
        Assert.True(Install(_package).Succeeded);
        var owned = _store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot))!;
        var backup = owned.Files.Single(file => file.Path == "winhttp.dll").OriginalBackup!;
        var backupDirectory = Path.Combine(_workspace, "transactions", backup.TransactionId.ToString());

        await CrashHost.KillAtAsync(
            CrashHost.LoaderUninstall(_workspace, _gameRoot, _policy),
            "Committed",
            "BLOCKED Committed -1");

        Assert.Equal(original, File.ReadAllBytes(Path.Combine(_gameRoot, "winhttp.dll")));
        var recovered = Uninstall();

        Assert.Equal(InstallationOutcome.Rejected, recovered.Outcome);
        Assert.False(Directory.Exists(backupDirectory));
        Assert.Null(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
    }

    [Fact]
    public void UnsupportedGamesCannotInstallOrUninstallTheLoader()
    {
        Assert.Equal(
            InstallationOutcome.Rejected,
            _installer.Install("shadow-tower-abyss", _gameRoot, _package, TestContext.Current.CancellationToken).Outcome);
        Assert.Equal(
            InstallationOutcome.Rejected,
            _installer.Uninstall("shadow-tower-abyss", _gameRoot, TestContext.Current.CancellationToken).Outcome);
        Assert.Equal(
            BepInExLoaderState.UnsupportedGame,
            _installer.GetStatus("shadow-tower-abyss", _gameRoot).State);
    }

    [Fact]
    public async Task ProcessCrashDuringRootDirectoryCreationIsRecoveredWithoutAdoptingAnotherDirectory()
    {
        await CrashHost.KillAtAsync(
            CrashHost.LoaderInstall(_workspace, _gameRoot, _packagePath, _policy),
            "OperationApplied:1",
            "BLOCKED OperationApplied 1");

        Assert.True(Directory.Exists(Path.Combine(_gameRoot, "BepInEx")));
        var recovery = new BepInExInstaller(new WindowsInstallationFileSystem(), _store, TestWorkspace.Verify(_workspace))
            .Recover("inscryption", _gameRoot);

        Assert.True(recovery.Succeeded, $"{recovery.Message} {DescribeUnfinishedTransactions()}");
        Assert.False(Directory.Exists(Path.Combine(_gameRoot, "BepInEx")));
        Assert.Empty(_store.LoadUnfinishedTransactions(InstallerHarness.TargetIdFor(_gameRoot)));
        Assert.Null(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
    }

    [Fact]
    public async Task ProcessCrashRecoveryRetriesWhileTheCreatedDirectoryIsTemporarilyInUse()
    {
        await CrashHost.KillAtAsync(
            CrashHost.LoaderInstall(_workspace, _gameRoot, _packagePath, _policy),
            "OperationApplied:1",
            "BLOCKED OperationApplied 1");

        using var root = new WindowsInstallationFileSystem().OpenRoot(_gameRoot);
        using var heldDirectory = root.OpenDirectory("BepInEx");
        var release = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);
            heldDirectory.Dispose();
        }, TestContext.Current.CancellationToken);
        var recovery = new BepInExInstaller(new WindowsInstallationFileSystem(), _store, TestWorkspace.Verify(_workspace))
            .Recover("inscryption", _gameRoot);
        var diagnosis = recovery.Succeeded ? string.Empty : FileHolders.DescribeTree([_workspace, _gameRoot]);
        await release;

        Assert.True(recovery.Succeeded, $"{recovery.Message} {diagnosis}");
        Assert.False(Directory.Exists(Path.Combine(_gameRoot, "BepInEx")));
        Assert.Empty(_store.LoadUnfinishedTransactions(InstallerHarness.TargetIdFor(_gameRoot)));
    }

    [Fact]
    public void DirectoryIdentitySwapBeforeReopenIsNotAdopted()
    {
        var directory = Path.Combine(_gameRoot, "BepInEx");
        var movedAway = Path.Combine(_temporary.Path, "BepInEx-original");
        var observer = new CheckpointAction(InstallationCheckpointKind.DirectoryMovedBeforeReopen, _ =>
        {
            Directory.Move(directory, movedAway);
            Directory.CreateDirectory(directory);
        });

        var result = new BepInExLoaderInstaller(
            new WindowsInstallationFileSystem(),
            _store,
            _store,
            TestWorkspace.Verify(_workspace),
            _policy,
            observer).Install("inscryption", _gameRoot, _package, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.RecoveryRequired, result.Outcome);
        Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
        Assert.True(Directory.Exists(movedAway));
        Assert.Equal(BepInExLoaderState.RecoveryRequired, _installer.GetStatus("inscryption", _gameRoot).State);

        Directory.Delete(directory);
        Assert.Equal(
            InstallationOutcome.Succeeded,
            new BepInExInstaller(new WindowsInstallationFileSystem(), _store, TestWorkspace.Verify(_workspace))
                .Recover("inscryption", _gameRoot).Outcome);
        Assert.False(Directory.Exists(Path.Combine(_gameRoot, "BepInEx")));
        Assert.Null(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_gameRoot)));
    }

    private static (BepInExLoaderPackagePolicy Policy, byte[] Package) CreateDoorstopPackage(
        string configuration = PinnedDoorstopConfig)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["winhttp.dll"] = [0x4D, 0x5A, 0x64],
            ["doorstop_config.ini"] = Encoding.UTF8.GetBytes(configuration),
            ["BepInEx/core/BepInEx.dll"] = InstallerHarness.CreateAssembly("BepInEx", new Version(5, 4, 23, 0)),
            ["changelog.txt"] = "Release notes are not installed."u8.ToArray()
        };
        return CreatePackage(files, ["winhttp.dll", "doorstop_config.ini", "BepInEx/core/BepInEx.dll"]);
    }

    private static (BepInExLoaderPackagePolicy Policy, byte[] Package) CreatePackage(
        BepInExLoaderArchitecture architecture = BepInExLoaderArchitecture.X64)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["winhttp.dll"] = architecture == BepInExLoaderArchitecture.X86
                ? [0x4D, 0x5A, 0x86]
                : [0x4D, 0x5A, 0x64],
            ["BepInEx/core/BepInEx.dll"] = InstallerHarness.CreateAssembly("BepInEx", new Version(5, 4, 23, 0)),
            ["changelog.txt"] = "Release notes are not installed."u8.ToArray()
        };
        return CreatePackage(files, ["winhttp.dll", "BepInEx/core/BepInEx.dll"], architecture);
    }

    private static (BepInExLoaderPackagePolicy Policy, byte[] Package) CreatePackage(
        IReadOnlyDictionary<string, byte[]> files,
        IReadOnlyList<string> installedFiles,
        BepInExLoaderArchitecture architecture = BepInExLoaderArchitecture.X64)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in files)
            {
                var entry = archive.CreateEntry(name);
                using var output = entry.Open();
                output.Write(bytes);
            }
        }

        var package = stream.ToArray();
        var policy = new BepInExLoaderPackagePolicy(
            "5.4.23.6",
            package.Length,
            Convert.ToHexStringLower(SHA256.HashData(package)),
            files.Keys.ToArray(),
            installedFiles,
            architecture);
        return (policy, package);
    }

    /// <summary>
    /// Security follow-up (c): while a batch row that cannot be read exactly is in the journal, the
    /// loader is neither installed nor removed. Both refuse with RecoveryRequired and leave the
    /// loader's files, its record and the damaged row exactly as found.
    /// </summary>
    [Theory]
    [InlineData("UPDATE transaction_mods SET mod_id = CAST(mod_id AS BLOB) WHERE transaction_id = {0};")]
    [InlineData("UPDATE transactions SET mod_id = CAST(mod_id AS BLOB) WHERE id = {0};")]
    [InlineData("UPDATE transaction_mods SET role = 'Uninstall' WHERE transaction_id = {0};")]
    public void TheLoaderIsNeitherInstalledNorRemovedWhileAMalformedBatchRowExists(string damage)
    {
        Assert.Equal(InstallationOutcome.Succeeded, Install(_package).Outcome);
        var target = InstallerHarness.TargetIdFor(_gameRoot);
        var installed = _store.LoadLoaderInstallation(target);
        var id = _store.CreateBatchTransaction(
            target,
            [new BatchTransactionMod("alpha", ModBatchEntryRole.Install, null, null, "1.0.0", new string('a', 64), false)],
            []);
        _store.SetTransactionState(id, InstallationTransactionState.Applying);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_workspace, SqliteInstallationStore.DatabaseFileName),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString()))
        {
            connection.Open();
            // The store's journal mode; another mode on a second connection fails with a disk I/O error.
            using (var mode = connection.CreateCommand())
            {
                mode.CommandText = "PRAGMA journal_mode = TRUNCATE;";
                mode.ExecuteScalar();
            }

            using var command = connection.CreateCommand();
            command.CommandText = string.Format(System.Globalization.CultureInfo.InvariantCulture, damage, id);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var row = Assert.Single(_store.LoadUnfinishedTransactions(target));
        Assert.Equal(InstallationTransaction.MalformedFormat, row.Format);
        var tree = InstallerHarness.Snapshot(_gameRoot);

        // The install would otherwise answer "already installed"; the uninstall would remove it.
        var install = Install(_package);
        var uninstall = Uninstall();

        Assert.Equal(InstallationOutcome.RecoveryRequired, install.Outcome);
        Assert.Equal(InstallationOutcome.RecoveryRequired, uninstall.Outcome);
        Assert.Equal(BepInExLoaderState.RecoveryRequired, _installer.GetStatus("inscryption", _gameRoot).State);
        Assert.Equal(tree, InstallerHarness.Snapshot(_gameRoot));
        Assert.Equal(installed!.Files, _store.LoadLoaderInstallation(target)!.Files);
        Assert.Equal(id, Assert.Single(_store.LoadUnfinishedTransactions(target)).Id);
        Assert.Equal(InstallationTransactionState.Applying, Assert.Single(_store.LoadUnfinishedTransactions(target)).State);
    }

    private InstallationResult Install(ReadOnlyMemory<byte> package) =>
        _installer.Install("inscryption", _gameRoot, package, TestContext.Current.CancellationToken);

    private InstallationResult Uninstall() =>
        _installer.Uninstall("inscryption", _gameRoot, TestContext.Current.CancellationToken);

    private sealed class PackagePinOverrideLoaderStore(IBepInExLoaderStore inner, string packageSha256)
        : IBepInExLoaderStore
    {
        public BepInExLoaderInstallation? LoadLoaderInstallation(string targetId) =>
            inner.LoadLoaderInstallation(targetId);

        public void CommitLoader(long transactionId, BepInExLoaderInstallation? installation) =>
            inner.CommitLoader(
                transactionId,
                installation is null ? null : installation with { PackageSha256 = packageSha256 });
    }

    private string DescribeUnfinishedTransactions() =>
        string.Join(
            Environment.NewLine,
            _store.LoadUnfinishedTransactions(InstallerHarness.TargetIdFor(_gameRoot))
                .Select(transaction =>
                    $"{transaction.Id} {transaction.State}: "
                    + string.Join(", ", transaction.Operations.Select(operation =>
                        $"{operation.Sequence} {operation.Kind} {operation.Status} {operation.Path} [{operation.ObjectId}]"))));
}
