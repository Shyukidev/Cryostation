using System.Text.Json.Nodes;
using Launcher.Core.Installations;

namespace Launcher.Installers.Tests;

/// <summary>Requests, layouts, packages, and policies that must be rejected before anything changes.</summary>
public sealed class BepInExInstallerValidationTests : IDisposable
{
    private readonly InstallerHarness harness = new();

    public void Dispose() => harness.Dispose();

    private TestPackage Sample(Action<JsonObject>? editManifest = null) =>
        harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1(), editManifest);

    private SortedDictionary<string, EntrySnapshot> SnapshotOutsideWorkspace() => InstallerHarness.Snapshot(harness.Root, "workspace");

    private void AssertRejected(ModInstallationRequest request, string? message = null)
    {
        var before = SnapshotOutsideWorkspace();
        var observer = new RecordingObserver();

        var result = harness.Installer(observer).Install(request, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        if (message is not null)
        {
            Assert.Equal(message, result.Message);
        }

        Assert.DoesNotContain(harness.Root, result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(observer.Seen);
        Assert.Equal(before, SnapshotOutsideWorkspace());
        Assert.Empty(harness.Store.LoadTarget(harness.TargetId).Mods);
    }

    private void AssertRejected(TestPackage package, string? message = null) => AssertRejected(harness.Request(package), message);

    [Fact]
    public void UnsupportedGame_IsRejected() =>
        AssertRejected(harness.Request(Sample()) with { GameId = "shadow-tower-abyss" },
            "This game is not supported by the BepInEx 5 plugin installer.");

    [Fact]
    public void MissingUnityPlayer_IsRejected()
    {
        File.Delete(Path.Combine(harness.GameRoot, "UnityPlayer.dll"));

        AssertRejected(Sample(), "The game directory is not a Windows Unity Mono game.");
    }

    [Fact]
    public void Il2CppGame_IsRejected()
    {
        File.WriteAllBytes(Path.Combine(harness.GameRoot, "GameAssembly.dll"), [0x4D, 0x5A]);

        AssertRejected(Sample(), "IL2CPP games are not supported by the BepInEx 5 plugin installer.");
    }

    [Theory]
    [InlineData("BepInEx.Core.dll")]
    [InlineData("BepInEx.Unity.Mono.dll")]
    [InlineData("BepInEx.Unity.IL2CPP.dll")]
    public void BepInEx6Marker_IsRejected(string marker)
    {
        File.WriteAllBytes(Path.Combine(harness.GameRoot, "BepInEx", "core", marker), [0x4D, 0x5A]);

        AssertRejected(Sample(), "BepInEx 6 is not supported; the installer requires BepInEx 5.");
    }

    [Fact]
    public void BepInEx6LoaderAssembly_IsRejected()
    {
        File.WriteAllBytes(
            Path.Combine(harness.GameRoot, "BepInEx", "core", "BepInEx.dll"),
            InstallerHarness.CreateAssembly("BepInEx", new Version(6, 0, 0, 0)));

        AssertRejected(Sample(), "Only BepInEx 5 is supported.");
    }

    [Fact]
    public void LoaderWithAnotherAssemblyName_IsRejected()
    {
        File.WriteAllBytes(
            Path.Combine(harness.GameRoot, "BepInEx", "core", "BepInEx.dll"),
            InstallerHarness.CreateAssembly("NotBepInEx", new Version(5, 4, 21, 0)));

        AssertRejected(Sample(), "The BepInEx loader assembly has an unexpected name.");
    }

    [Fact]
    public void UnmanagedLoader_IsRejected()
    {
        File.WriteAllBytes(Path.Combine(harness.GameRoot, "BepInEx", "core", "BepInEx.dll"), [0x4D, 0x5A, 1, 2, 3]);

        AssertRejected(Sample());
    }

    [Fact]
    public void MissingLoader_IsRejected()
    {
        File.Delete(Path.Combine(harness.GameRoot, "BepInEx", "core", "BepInEx.dll"));

        AssertRejected(Sample());
    }

    [Fact]
    public void MissingPluginsDirectory_IsRejectedAndNotCreated()
    {
        Directory.Delete(harness.Plugins);

        AssertRejected(Sample());
        Assert.False(Directory.Exists(harness.Plugins));
    }

    [Fact]
    public void PluginsJunction_IsRejected()
    {
        var elsewhere = Path.Combine(harness.Root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.Delete(harness.Plugins);
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(harness.Plugins, elsewhere));

        AssertRejected(Sample());
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
    }

    [Fact]
    public void BepInExJunction_IsRejected()
    {
        var bepInEx = Path.Combine(harness.GameRoot, "BepInEx");
        var elsewhere = Path.Combine(harness.Root, "elsewhere");
        Directory.Move(bepInEx, elsewhere);
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(bepInEx, elsewhere));

        AssertRejected(Sample());
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(elsewhere, "plugins")));
    }

    [Fact]
    public void GameRootJunction_IsRejected()
    {
        var link = Path.Combine(harness.Root, "game-link");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(link, harness.GameRoot));

        AssertRejected(harness.Request(Sample(), link));
        Assert.Empty(Directory.EnumerateFileSystemEntries(harness.Plugins));
    }

    [Fact]
    public void RelativeWorkspace_IsRejected()
    {
        var checkedWorkspace = TestWorkspace.Verify(harness.Workspace);
        var installer = new BepInExInstaller(
            new Launcher.Infrastructure.Installations.WindowsInstallationFileSystem(),
            harness.Store,
            new VerifiedWorkspace("relative-workspace", checkedWorkspace.Id));

        var result = installer.Install(harness.Request(Sample()), TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Empty(Directory.EnumerateFileSystemEntries(harness.Plugins));
    }

    [Fact]
    public void ASingleInstallationNeedsTheSameFreeSpaceAsABatch()
    {
        // Security review 2026-12-07, V13: the new files plus the reserve must fit before anything is staged.
        var installer = new BepInExInstaller(
            new Launcher.Infrastructure.Installations.WindowsInstallationFileSystem(),
            harness.Store,
            TestWorkspace.Verify(harness.Workspace),
            availableFreeSpace: _ => ModBatchLimits.FreeSpaceReserveBytes);

        var result = installer.Install(harness.Request(Sample()), TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Contains("not enough free space", result.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(harness.Plugins));
        Assert.Empty(harness.Store.LoadTarget(harness.TargetId).Mods);
        harness.AssertWorkspaceClean();
    }

    [Fact]
    public void AWorkspaceReplacedAfterItWasCheckedIsRefused()
    {
        var checkedWorkspace = TestWorkspace.Verify(harness.Workspace);
        // Another folder now stands at the checked path: same path, another object.
        var replacement = Path.Combine(harness.Root, "replacement-workspace");
        Directory.CreateDirectory(replacement);
        var replaced = new VerifiedWorkspace(replacement, checkedWorkspace.Id);
        var installer = new BepInExInstaller(
            new Launcher.Infrastructure.Installations.WindowsInstallationFileSystem(),
            harness.Store,
            replaced);

        var result = installer.Install(harness.Request(Sample()), TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Contains("changed after it was checked", result.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(harness.Plugins));
        Assert.Empty(Directory.EnumerateFileSystemEntries(replacement));
    }

    [Fact]
    public void OnlyTheWorkspaceProviderMakesAWorkspaceThatAnInstallerAccepts()
    {
        Assert.Empty(typeof(VerifiedWorkspace).GetConstructors());
        Assert.All(
            typeof(BepInExInstaller).GetConstructors().Concat(typeof(BepInExLoaderInstaller).GetConstructors()),
            constructor =>
            {
                Assert.Contains(constructor.GetParameters(), parameter => parameter.ParameterType == typeof(VerifiedWorkspace));
                Assert.DoesNotContain(constructor.GetParameters(), parameter => parameter.ParameterType == typeof(string));
            });
        // The checker has no workspace and no method that changes a game folder.
        Assert.Equal(
            ["CheckBatch", "CheckInstall", "CheckRecovery"],
            typeof(BepInExInstallationChecker).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)
                .Select(method => method.Name)
                .Order(StringComparer.Ordinal));
        Assert.DoesNotContain(
            typeof(BepInExInstallationChecker).GetConstructors().SelectMany(constructor => constructor.GetParameters()),
            parameter => parameter.ParameterType == typeof(VerifiedWorkspace) || parameter.ParameterType == typeof(string));
    }

    [Fact]
    public void RelativeGameRoot_IsRejected() => AssertRejected(harness.Request(Sample(), "game"));

    [Fact]
    public void RelativePackagePath_IsRejected() =>
        AssertRejected(harness.Request(Sample()) with { PackagePath = "package.umod" });

    [Fact]
    public void UppercaseExpectedHash_IsRejected()
    {
        var package = Sample();

        AssertRejected(harness.Request(package) with { PackageSha256 = package.Sha256.ToUpperInvariant() });
    }

    [Fact]
    public void PackageSizeMismatch_IsRejected()
    {
        var package = Sample();

        AssertRejected(harness.Request(package) with { PackageSizeBytes = package.Size + 1 },
            "The package size does not match the expected size.");
    }

    [Fact]
    public void PackageHashMismatch_IsRejected()
    {
        var package = Sample();

        AssertRejected(harness.Request(package) with { PackageSha256 = new string('0', 64) },
            "The package SHA-256 does not match the expected hash.");
    }

    [Fact]
    public void MissingPackage_IsRejected()
    {
        var package = Sample();
        File.Delete(package.Path);

        AssertRejected(package, "The package could not be opened.");
    }

    [Fact]
    public void ModIdMismatch_IsRejected() =>
        AssertRejected(harness.Request(Sample()) with { ModId = "other-mod" });

    [Fact]
    public void VersionMismatch_IsRejected() =>
        AssertRejected(harness.Request(Sample()) with { Version = "1.0.1" });

    [Fact]
    public void PayloadThatDoesNotMatchItsDeclaration_IsRejected() =>
        AssertRejected(Sample(manifest =>
            manifest["files"]![0]!["sha256"] = InstallerHarness.Sha256(InstallerHarness.Content("something else"))));

    [Fact]
    public void UndeclaredArchiveEntry_IsRejected() =>
        AssertRejected(harness.Package(
            "1.0.0",
            BepInExInstallerLifecycleTests.Version1(),
            undeclared: new Dictionary<string, byte[]> { ["payload/Hidden.dll"] = InstallerHarness.Content("hidden") }));

    [Fact]
    public void FileOverlayInstaller_IsRejected() =>
        AssertRejected(
            Sample(manifest => manifest["installer"] = new JsonObject { ["type"] = "file-overlay", ["root"] = "managed-profile" }),
            "The package does not use the BepInEx plugin installer.");

    [Fact]
    public void GameNotListed_IsRejected() =>
        AssertRejected(
            Sample(manifest => manifest["games"] = new JsonArray(new JsonObject { ["gameId"] = "skul", ["versionConstraint"] = "*" })),
            "The package does not support this game.");

    [Fact]
    public void GameVersionConstraint_IsRejected() =>
        AssertRejected(
            Sample(manifest => manifest["games"]![0]!["versionConstraint"] = ">=1.0.0"),
            "The package requires a game version that the installer cannot verify.");

    [Fact]
    public void ModDependencies_AreRejected() =>
        AssertRejected(
            Sample(manifest => manifest["dependencies"] = new JsonArray(new JsonObject
            {
                ["modId"] = "other-mod",
                ["versionConstraint"] = "*",
                ["distribution"] = "separate"
            })),
            "Packages with mod dependencies are not supported by this installer.");

    [Fact]
    public void RequiredGameOtherThanTheTarget_IsRejected() =>
        AssertRejected(
            Sample(manifest => manifest["requiredGameIds"] = new JsonArray(InstallerHarness.GameId, "cloverpit")),
            "A required game is missing or cannot be verified.");

    [Fact]
    public void RequiredGameThatIsOnlyTheTarget_IsInstalled()
    {
        var package = Sample(manifest => manifest["requiredGameIds"] = new JsonArray(InstallerHarness.GameId));

        Assert.Equal(InstallationOutcome.Succeeded, harness.Install(package).Outcome);
    }

    [Fact]
    public void UnknownRequirement_IsRejected() =>
        AssertRejected(
            Sample(manifest => manifest["requirements"] = new JsonArray(new JsonObject { ["id"] = "melonloader", ["versionConstraint"] = "*" })),
            "The package declares a requirement that the installer cannot verify.");

    [Fact]
    public void UnsatisfiedLoaderRequirement_IsRejected() =>
        AssertRejected(
            Sample(manifest => manifest["requirements"] = new JsonArray(new JsonObject { ["id"] = "bepinex", ["versionConstraint"] = ">=5.5.0" })),
            "The installed BepInEx version does not satisfy the package's requirement.");

    [Fact]
    public void SatisfiedLoaderRequirement_IsInstalled()
    {
        var package = Sample(manifest =>
            manifest["requirements"] = new JsonArray(new JsonObject { ["id"] = "bepinex", ["versionConstraint"] = ">=5.4.0 <6.0.0" }));

        Assert.Equal(InstallationOutcome.Succeeded, harness.Install(package).Outcome);
    }

    [Fact]
    public void FileDeclaredAtAnotherFilesDirectory_IsRejected() =>
        AssertRejected(harness.Package("1.0.0", new Dictionary<string, byte[]>
        {
            ["SampleMod/Data"] = InstallerHarness.Content("a"),
            ["SampleMod/Data/Inner.dll"] = InstallerHarness.Content("b")
        }));
}
