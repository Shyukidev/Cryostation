using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Launcher.App.ViewModels;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Catalog;
using Launcher.Infrastructure.Installations;
using Launcher.Infrastructure.Mods;
using Launcher.Installers;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher.App.Tests;

/// <summary>The installer backend remains isolated while production exposes only the application contract.</summary>
public sealed class InstallerIsolationTests
{
    private static readonly Type[] InstallationServices =
    [
        typeof(IModInstallationService),
        typeof(IBepInExLoaderService),
        typeof(IManagedModRemovalService),
        typeof(IInstallationVerificationService),
        typeof(IModRepairService),
        typeof(Launcher.Core.Profiles.IModProfileService),
        typeof(Launcher.Core.Profiles.IProfileSwitchService),
        typeof(Launcher.Core.Profiles.IModProfileStore),
        typeof(IBepInExLoaderStore),
        typeof(IInstallationStore),
        typeof(IInstallationFileSystem),
        typeof(SqliteInstallationStore),
        typeof(WindowsInstallationFileSystem)
    ];

    [Fact]
    public void TheLauncherAssemblyDoesNotReferenceTheInstallerBackend()
    {
        var assembly = typeof(AppComposition).Assembly;
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name == "Launcher.Installers");

        using var stream = File.OpenRead(assembly.Location);
        using var reader = new PEReader(stream);
        var metadata = reader.GetMetadataReader();
        var namespaces = metadata.TypeReferences
            .Select(handle => metadata.GetString(metadata.GetTypeReference(handle).Namespace))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("Launcher.Infrastructure.Catalog", namespaces);
        Assert.Contains("Launcher.Core.Installations", namespaces);
        Assert.DoesNotContain("Launcher.Infrastructure.Installations", namespaces);
        Assert.DoesNotContain(namespaces, name => name.StartsWith("Launcher.Installers", StringComparison.Ordinal));
    }

    [Fact]
    public void TheComposedLauncherRegistersInstallationServicesOnlyWhenConfigured()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "uml-isolation-" + Guid.NewGuid().ToString("N"));
        var catalog = new LauncherCatalogOptions
        {
            Source = CatalogSourceConfiguration.DevelopmentFixture(Path.Combine(AppContext.BaseDirectory, "fixtures", "development")),
            CatalogCacheRoot = Path.Combine(dataRoot, "catalog"),
            DownloadsDirectory = Path.Combine(dataRoot, "downloads")
        };
        try
        {
            foreach (var options in new[] { null, catalog })
            {
                using var services = AppComposition.Create(null, ":memory:", enableSteamDiscovery: false, catalog: options);
                AssertNoInstallationServices(services);
            }

            var installationDatabaseDirectory = Path.Combine(dataRoot, "installations");
            Assert.False(Directory.Exists(installationDatabaseDirectory));
            using (var configured = AppComposition.Create(
                null,
                ":memory:",
                enableSteamDiscovery: false,
                catalog: catalog,
                installationDatabaseDirectory: installationDatabaseDirectory))
            {
                Assert.True(Directory.Exists(installationDatabaseDirectory));
                var registry = configured.GetRequiredService<IServiceProviderIsService>();
                Assert.True(registry.IsService(typeof(IModInstallationService)));
                Assert.True(registry.IsService(typeof(IBepInExLoaderService)));
                Assert.True(registry.IsService(typeof(IManagedModRemovalService)));
                Assert.IsType<ManagedModRemovalService>(configured.GetRequiredService<IManagedModRemovalService>());
                // Verify and repair exist only together with the installation services.
                Assert.IsType<BepInExVerificationService>(configured.GetRequiredService<IInstallationVerificationService>());
                Assert.IsType<ModRepairService>(configured.GetRequiredService<IModRepairService>());
                // Named profiles exist only together with the installation services, in their own file.
                Assert.IsType<Launcher.Core.Profiles.ModProfileService>(configured.GetRequiredService<Launcher.Core.Profiles.IModProfileService>());
                Assert.IsType<Launcher.Core.Profiles.ProfileSwitchService>(configured.GetRequiredService<Launcher.Core.Profiles.IProfileSwitchService>());
                Assert.IsType<Launcher.Infrastructure.Profiles.SqliteModProfileStore>(configured.GetRequiredService<Launcher.Core.Profiles.IModProfileStore>());
                Assert.Equal(
                    Path.Combine(dataRoot, "profiles", Launcher.Infrastructure.Profiles.SqliteModProfileStore.DatabaseFileName),
                    ((Launcher.Infrastructure.Profiles.SqliteModProfileStore)configured.GetRequiredService<Launcher.Core.Profiles.IModProfileStore>()).DatabasePath);
                Assert.True(registry.IsService(typeof(IInstallationStore)));
                Assert.False(registry.IsService(typeof(BepInExLoaderInstaller)));
            }

            // A development preview changes presentation input only; a configured service still owns its records.
            using var preview = AppComposition.Create(
                null,
                ":memory:",
                enableSteamDiscovery: false,
                catalog: catalog,
                installedMods: new DevelopmentInstalledModsSource([]),
                installationDatabaseDirectory: Path.Combine(dataRoot, "preview-installations"));
            Assert.True(preview.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IModInstallationService)));
        }
        finally
        {
            if (Directory.Exists(dataRoot))
            {
                Directory.Delete(dataRoot, recursive: true);
            }
        }
    }

    private static void AssertNoInstallationServices(ServiceProvider services)
    {
        var registry = services.GetRequiredService<IServiceProviderIsService>();
        Assert.True(registry.IsService(typeof(MainWindow)));
        foreach (var service in InstallationServices)
        {
            Assert.False(registry.IsService(service), $"{service.Name} must not be registered in the launcher.");
        }

        Assert.False(registry.IsService(typeof(BepInExLoaderInstaller)));
    }

    [Fact]
    public void TheAppReferencesOnlyCoreInstallationContracts()
    {
        var assembly = typeof(MainWindowViewModel).Assembly;
        using var stream = File.OpenRead(assembly.Location);
        using var reader = new PEReader(stream);
        var metadata = reader.GetMetadataReader();
        var namespaces = metadata.TypeReferences
            .Select(handle => metadata.GetString(metadata.GetTypeReference(handle).Namespace))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("Launcher.Core.Installations", namespaces);
        Assert.DoesNotContain("Launcher.Infrastructure.Installations", namespaces);
        Assert.DoesNotContain(namespaces, name => name.StartsWith("Launcher.Installers", StringComparison.Ordinal));
    }

    /// <summary>
    /// The App can start a repair only through the repair service. It never builds the repair
    /// entry of a batch (the only way to ask for the absent-file rule since ADR 0013 phase 2) and
    /// the single-mod uninstall it uses has no such rule, so its own Uninstall buttons cannot
    /// reach it.
    /// </summary>
    [Fact]
    public void TheAppCannotAskForTheRepairOnlyUninstallRuleItself()
    {
        var assembly = typeof(MainWindowViewModel).Assembly;
        using var stream = File.OpenRead(assembly.Location);
        using var reader = new PEReader(stream);
        var metadata = reader.GetMetadataReader();
        var members = metadata.MemberReferences
            .Select(handle => metadata.GetString(metadata.GetMemberReference(handle).Name))
            .ToHashSet(StringComparer.Ordinal);

        // The scan sees the App's calls: the normal uninstall command and the repair service are there.
        Assert.Contains(nameof(IModInstallationService.UninstallAsync), members);
        Assert.Contains(nameof(IModRepairService.RepairAsync), members);
        // The factory is internal to Core and not visible to the App at all (security review L2).
        Assert.DoesNotContain("ForRepair", members);
        Assert.Null(typeof(ModUninstallCommand).GetProperty("ReleaseAbsentFiles"));
        Assert.DoesNotContain("get_ReleaseAbsentFiles", members);
    }
}
