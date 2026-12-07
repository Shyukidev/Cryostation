using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Launcher.Core.Profiles;
using Launcher.Core;
using Launcher.Infrastructure.Profiles;
using Launcher.Catalog;
using Launcher.Infrastructure.Installations;
using Launcher.Infrastructure.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Launcher.Infrastructure;

public static class InstallationServiceCollectionExtensions
{
    public static IServiceCollection AddLauncherInstallations(
        this IServiceCollection services,
        string databaseDirectory,
        IInstalledModsSource? installedModsOverride,
        string? profilesDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseDirectory);

        services.AddSingleton<SqliteInstallationStore>(_ => new SqliteInstallationStore(databaseDirectory));
        services.AddSingleton<IInstallationStore>(provider => provider.GetRequiredService<SqliteInstallationStore>());
        services.AddSingleton<IBepInExLoaderStore>(provider => provider.GetRequiredService<SqliteInstallationStore>());
        services.AddSingleton<Func<IBepInExLoaderStore>>(provider =>
            () => provider.GetRequiredService<IBepInExLoaderStore>());
        services.AddSingleton<IInstallationFileSystem, WindowsInstallationFileSystem>();
        services.AddSingleton<IInstallationWorkspaceProvider, WindowsInstallationWorkspaceProvider>();
        services.AddSingleton<IBepInExLoaderPackageSource>(provider => new PinnedBepInExLoaderPackageSource(
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SecureHttpClient>>()));
        services.AddSingleton<IBepInExLoaderService, BepInExLoaderInstallationService>();
        services.TryAddSingleton<UmodPackageInspector>();
        services.AddSingleton<Func<IInstallationStore>>(provider =>
            () => provider.GetRequiredService<IInstallationStore>());
        services.AddSingleton<SqliteInstalledModsSource>(provider => new SqliteInstalledModsSource(
            () => provider.GetRequiredService<IInstallationStore>(),
            provider.GetRequiredService<IGameInstallationService>(),
            provider.GetRequiredService<IInstallationFileSystem>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SqliteInstalledModsSource>>()));
        services.AddSingleton<IInstalledModsSource>(provider =>
            installedModsOverride ?? provider.GetRequiredService<SqliteInstalledModsSource>());

        services.AddSingleton<IModInstallationService, BepInExInstallationService>();

        // "Remove all mods" always reads the launcher's own ownership records, never a development preview.
        services.AddSingleton<IManagedModRemovalService>(provider => new ManagedModRemovalService(
            provider.GetRequiredService<SqliteInstalledModsSource>(),
            provider.GetRequiredService<IGameInstallationService>(),
            provider.GetRequiredService<IModInstallationService>(),
            provider.GetRequiredService<IBepInExLoaderService>()));

        // Verification is read-only: it locates the workspace instead of asking the provider, which would create it.
        services.AddSingleton<IInstallationVerificationService>(provider => new BepInExVerificationService(
            () => provider.GetRequiredService<IInstallationStore>(),
            () => provider.GetRequiredService<IBepInExLoaderStore>(),
            provider.GetRequiredService<IInstallationFileSystem>(),
            provider.GetRequiredService<IGameInstallationService>(),
            WindowsInstallationWorkspaceProvider.LocateWorkspaceDirectory,
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<BepInExVerificationService>>()));

        var dataDirectory = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(databaseDirectory)))!;

        // The note a running repair keeps (UML-F5a), in the launcher's data folder beside the
        // installation database, never in a game folder.
        services.AddSingleton<IRepairRecordStore>(provider => new FileRepairRecordStore(
            Path.Combine(dataDirectory, FileRepairRecordStore.DirectoryName),
            provider.GetRequiredService<IInstallationFileSystem>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<FileRepairRecordStore>>()));

        // Repair runs the existing uninstall and install; like "Remove all mods" it reads the
        // launcher's own ownership records, never a development preview.
        services.AddSingleton<IModRepairService>(provider => new ModRepairService(
            provider.GetRequiredService<IInstallationVerificationService>(),
            provider.GetRequiredService<IModInstallationService>(),
            provider.GetRequiredService<Launcher.Core.Catalog.ICatalogService>(),
            provider.GetRequiredService<Launcher.Core.Downloads.IDownloadQueue>(),
            provider.GetRequiredService<SqliteInstalledModsSource>(),
            provider.GetRequiredService<ModEligibilityEvaluator>(),
            provider.GetRequiredService<IRepairRecordStore>()));

        // Named profiles (ADR 0011): a separate profiles file beside the installation database, so a
        // damaged or newer file disables only profiles. Switching runs the existing uninstall and
        // install and reads the launcher's own ownership records, never a development preview.
        var profiles = profilesDirectory ?? Path.Combine(dataDirectory, "profiles");
        services.AddSingleton<IModProfileStore>(provider => new SqliteModProfileStore(
            profiles,
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SqliteModProfileStore>>()));
        // The session's catalog is only read there, to keep the display names of a saved
        // profile's mods when a signed catalog is loaded (owner decision D5).
        services.AddSingleton<IModProfileService>(provider => new ModProfileService(
            provider.GetRequiredService<IModProfileStore>(),
            provider.GetRequiredService<SqliteInstalledModsSource>(),
            provider.GetRequiredService<Launcher.Core.Catalog.ICatalogService>()));
        services.AddSingleton<IProfileSwitchService>(provider => new ProfileSwitchService(
            provider.GetRequiredService<IInstallationVerificationService>(),
            provider.GetRequiredService<IModInstallationService>(),
            provider.GetRequiredService<Launcher.Core.Catalog.ICatalogService>(),
            provider.GetRequiredService<Launcher.Core.Downloads.IDownloadQueue>(),
            provider.GetRequiredService<SqliteInstalledModsSource>(),
            provider.GetRequiredService<ModEligibilityEvaluator>(),
            provider.GetRequiredService<IModProfileStore>()));

        return services;
    }
}
