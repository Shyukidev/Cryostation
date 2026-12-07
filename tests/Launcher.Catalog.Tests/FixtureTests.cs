using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Launcher.Core.Catalog;

namespace Launcher.Catalog.Tests;

/// <summary>The checked-in development catalog and packages agree with each other and with the inspector.</summary>
public sealed class FixtureTests
{
    private static readonly CatalogSnapshot Snapshot = CatalogDocumentReader.Read(File.ReadAllBytes(TestFiles.FixtureCatalog));

    public static TheoryData<string, string, UmodInstallerType> ValidReleases { get; } = new()
    {
        { "fixture-inscryption-sample", "1.1.0", UmodInstallerType.BepInExPlugin },
        { "fixture-inscryption-sample", "1.0.0", UmodInstallerType.BepInExPlugin },
        { "fixture-skul-library", "1.0.0", UmodInstallerType.BepInExPlugin },
        { "fixture-skul-sample", "0.3.0-beta.1", UmodInstallerType.BepInExPlugin },
        { "fixture-sta-sample", "1.0.0", UmodInstallerType.FileOverlay },
        { "fixture-requires-cloverpit", "1.0.0", UmodInstallerType.BepInExPlugin },
        { "cryostation-sample-mod", "1.0.0", UmodInstallerType.BepInExPlugin }
    };

    [Fact]
    public void Lists_the_three_games_and_every_fixture_mod()
    {
        Assert.Equal(1, Snapshot.SchemaVersion);
        Assert.Equal(2L, Snapshot.Revision);
        Assert.Equal(["inscryption", "skul", "shadow-tower-abyss"], Snapshot.Games.Select(game => game.Id));
        Assert.Equal(
            [
                "fixture-inscryption-sample",
                "fixture-skul-library",
                "fixture-skul-sample",
                "fixture-sta-sample",
                "fixture-requires-cloverpit",
                "fixture-bad-checksum",
                "fixture-bad-manifest",
                "fixture-missing-package",
                "fixture-unreleased",
                "cryostation-sample-mod"
            ],
            Snapshot.Mods.Select(mod => mod.Id));
    }

    [Fact]
    public void Points_every_release_at_the_reserved_fixture_host()
    {
        foreach (var mod in Snapshot.Mods)
        {
            foreach (var release in mod.Releases)
            {
                Assert.Equal(
                    new Uri($"https://fixtures.invalid/packages/{mod.Id}-{release.Version}.umod"), release.PackageUri);
            }
        }
    }

    [Fact]
    public void Ships_a_package_for_every_release_except_the_missing_one()
    {
        var expected = Snapshot.Mods
            .Where(mod => mod.Id != "fixture-missing-package")
            .SelectMany(mod => mod.Releases)
            .Select(release => Path.GetFileName(release.PackageUri.AbsolutePath))
            .Order(StringComparer.Ordinal);

        var actual = Directory.GetFiles(TestFiles.PackageDirectory)
            .Select(path => Path.GetFileName(path))
            .Order(StringComparer.Ordinal);

        Assert.Equal(expected, actual);
        Assert.False(File.Exists(FixtureFile(Release("fixture-missing-package", "1.0.0"))));
    }

    [Theory]
    [MemberData(nameof(ValidReleases))]
    public void Ships_valid_packages_that_match_their_catalog_release(string modId, string version, UmodInstallerType installer)
    {
        var release = Release(modId, version);
        var package = File.ReadAllBytes(FixtureFile(release));

        Assert.Equal(release.PackageSizeBytes, package.LongLength);
        Assert.Equal(release.PackageSha256, TestPackages.Sha256(package));

        var manifest = Inspect(package, modId, version);

        Assert.Equal(modId, manifest.ModId);
        Assert.Equal(version, manifest.Version.ToString());
        Assert.Equal(installer, manifest.Installer.Type);
        Assert.Equal(Mod(modId).SupportedGameIds, manifest.Games.Select(game => game.GameId));
        Assert.Equal(release.Dependencies.Select(Describe), manifest.Dependencies.Select(Describe));
        Assert.Equal(release.RequiredGameIds, manifest.RequiredGameIds);
    }

    [Fact]
    public void The_required_games_fixture_lists_the_target_game_and_a_second_game()
    {
        var release = Release("fixture-requires-cloverpit", "1.0.0");

        Assert.Equal(["inscryption", "cloverpit"], release.RequiredGameIds);
        Assert.Equal(["inscryption"], Mod("fixture-requires-cloverpit").SupportedGameIds);
        Assert.DoesNotContain(Snapshot.Games, game => game.Id == "cloverpit");
        Assert.All(
            Snapshot.Mods.Where(mod => mod.Id != "fixture-requires-cloverpit").SelectMany(mod => mod.Releases),
            other => Assert.Empty(other.RequiredGameIds));
    }

    [Fact]
    public void The_cryostation_sample_plugin_is_a_single_bepinex_dll_for_both_supported_games()
    {
        const string modId = "cryostation-sample-mod";
        const string version = "1.0.0";
        var mod = Mod(modId);
        var release = Release(modId, version);
        var packageBytes = File.ReadAllBytes(FixtureFile(release));
        var manifest = Inspect(packageBytes, modId, version);

        Assert.Equal(["inscryption", "skul"], mod.SupportedGameIds);
        Assert.Equal(["inscryption", "skul"], manifest.Games.Select(game => game.GameId));
        Assert.Equal(
            [("inscryption", CompatibilityStatus.Unknown), ("skul", CompatibilityStatus.Unknown)],
            release.Compatibility.Select(item => (item.GameId, item.Status)));
        Assert.Empty(manifest.Dependencies);
        Assert.Empty(manifest.RequiredGameIds);
        Assert.Equal(["bepinex"], manifest.Requirements.Select(requirement => requirement.Id));
        Assert.Equal(">=5.4.23 <6.0.0", manifest.Requirements.Single().VersionConstraint.Text);
        Assert.Equal(
            [("content/Cryostation.SampleMod.dll", "CryostationSampleMod/Cryostation.SampleMod.dll")],
            manifest.Files.Select(file => (file.Source, file.Destination)));

        using var packageStream = new MemoryStream(packageBytes, writable: false);
        using var archive = new ZipArchive(packageStream, ZipArchiveMode.Read);
        Assert.Equal(
            ["content/Cryostation.SampleMod.dll", "umod.json"],
            archive.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
        using var dllStream = archive.GetEntry("content/Cryostation.SampleMod.dll")!.Open();
        using var dll = new MemoryStream();
        dllStream.CopyTo(dll);
        using var dllImage = new MemoryStream(dll.ToArray(), writable: false);
        using var peReader = new PEReader(dllImage);
        Assert.True(peReader.HasMetadata);
        var metadata = peReader.GetMetadataReader();
        var assembly = metadata.GetAssemblyDefinition();
        Assert.Equal("Cryostation.SampleMod", metadata.GetString(assembly.Name));
        Assert.Equal(new Version(1, 0, 0, 0), assembly.Version);

        var assemblyReferences = metadata.AssemblyReferences
            .Select(handle => metadata.GetAssemblyReference(handle))
            .ToArray();
        Assert.Equal(
            ["BepInEx", "mscorlib"],
            assemblyReferences.Select(reference => metadata.GetString(reference.Name)).Order(StringComparer.Ordinal));
        Assert.Equal(
            new Version(5, 4, 23, 6),
            assemblyReferences.Single(reference => metadata.GetString(reference.Name) == "BepInEx").Version);
        Assert.DoesNotContain(assemblyReferences, reference => metadata.GetString(reference.Name) == "UnityEngine");

        var pluginType = metadata.TypeDefinitions
            .Select(handle => metadata.GetTypeDefinition(handle))
            .Single(type => metadata.GetString(type.Name) == "CryostationSamplePlugin");
        Assert.Equal(HandleKind.TypeReference, pluginType.BaseType.Kind);
        var baseType = metadata.GetTypeReference((TypeReferenceHandle)pluginType.BaseType);
        Assert.Equal("BepInEx", metadata.GetString(baseType.Namespace));
        Assert.Equal("BaseUnityPlugin", metadata.GetString(baseType.Name));
        Assert.Contains(
            pluginType.GetCustomAttributes(),
            handle => IsBepInPluginAttribute(metadata, metadata.GetCustomAttribute(handle).Constructor));
    }

    [Fact]
    public void The_installed_state_fixture_matches_the_catalog_and_shows_one_update()
    {
        var installed = InstalledStateDocumentReader.Read(File.ReadAllBytes(TestFiles.InstalledState));

        Assert.Equal(
            [("inscryption", "fixture-inscryption-sample", "1.0.0"), ("skul", "fixture-skul-library", "1.0.0")],
            installed.Select(mod => (mod.GameId, mod.ModId, mod.Version.ToString())));
        Assert.All(
            installed,
            mod =>
            {
                var catalogMod = Mod(mod.ModId);
                Assert.Contains(mod.GameId, catalogMod.SupportedGameIds);
                Assert.Contains(catalogMod.Releases, release => release.Version == mod.Version);
            });
        Assert.True(installed[0].Version < Mod(installed[0].ModId).LatestVersion);
        Assert.Equal(installed[1].Version, Mod(installed[1].ModId).LatestVersion);
    }

    [Fact]
    public void The_overlay_fixture_targets_the_managed_profile()
    {
        var manifest = Inspect(File.ReadAllBytes(FixtureFile(Release("fixture-sta-sample", "1.0.0"))), "fixture-sta-sample", "1.0.0");

        Assert.Equal(new UmodInstaller(UmodInstallerType.FileOverlay, FileOverlayRoot.ManagedProfile), manifest.Installer);
        Assert.Equal(["notes/FixtureNotes.txt"], manifest.Files.Select(file => file.Destination));
        Assert.Empty(manifest.Requirements);
    }

    [Fact]
    public void The_bad_checksum_fixture_differs_from_its_release_only_in_the_hash()
    {
        var release = Release("fixture-bad-checksum", "1.0.0");
        var package = File.ReadAllBytes(FixtureFile(release));

        Assert.Equal(release.PackageSizeBytes, package.LongLength);
        Assert.NotEqual(release.PackageSha256, TestPackages.Sha256(package));
        Assert.Equal("fixture-bad-checksum", Inspect(package, "fixture-bad-checksum", "1.0.0").ModId);
    }

    [Fact]
    public void The_bad_manifest_fixture_matches_its_release_but_fails_inspection()
    {
        var release = Release("fixture-bad-manifest", "1.0.0");
        var package = File.ReadAllBytes(FixtureFile(release));

        Assert.Equal(release.PackageSizeBytes, package.LongLength);
        Assert.Equal(release.PackageSha256, TestPackages.Sha256(package));

        var error = Assert.Throws<PackageValidationException>(() => Inspect(package, "fixture-bad-manifest", "1.0.0"));
        Assert.Equal(
            PackageErrors.InvalidManifest("$.files[0].destination", "must not contain '.' or '..' components"), error.Message);
    }

    [Fact]
    public void The_unreleased_fixture_has_no_latest_version()
    {
        var unreleased = Mod("fixture-unreleased");

        Assert.Null(unreleased.LatestVersion);
        Assert.Null(unreleased.LatestRelease);
        Assert.Empty(unreleased.Releases);
    }

    private static CatalogMod Mod(string id) => Snapshot.Mods.Single(mod => mod.Id == id);

    private static ModRelease Release(string modId, string version) =>
        Mod(modId).Releases.Single(release => release.Version.ToString() == version);

    private static string FixtureFile(ModRelease release) =>
        TestFiles.FixturePackage(Path.GetFileName(release.PackageUri.AbsolutePath));

    private static UmodManifest Inspect(byte[] package, string modId, string version)
    {
        using var stream = new MemoryStream(package, writable: false);
        return new UmodPackageInspector().Inspect(stream, modId, version, TestContext.Current.CancellationToken);
    }

    private static (string ModId, string Constraint, DependencyDistribution Distribution) Describe(ModDependency dependency) =>
        (dependency.ModId, dependency.VersionConstraint.Text, dependency.Distribution);

    private static bool IsBepInPluginAttribute(MetadataReader metadata, EntityHandle constructor)
    {
        if (constructor.Kind != HandleKind.MemberReference)
        {
            return false;
        }

        var member = metadata.GetMemberReference((MemberReferenceHandle)constructor);
        if (member.Parent.Kind != HandleKind.TypeReference)
        {
            return false;
        }

        var type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
        return metadata.GetString(type.Namespace) == "BepInEx"
            && metadata.GetString(type.Name) == "BepInPlugin";
    }
}
