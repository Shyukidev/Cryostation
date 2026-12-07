using Launcher.App.Library;
using Launcher.App.ViewModels;
using Launcher.Core;
using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Core.Launching;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Launcher.Infrastructure.Catalog;
using Launcher.Infrastructure.Diagnostics;
using Launcher.Infrastructure.GameLibrary;
using Launcher.Infrastructure;
using Launcher.Infrastructure.Launching;
using Launcher.Infrastructure.Logging;
using Launcher.Infrastructure.Mods;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Launcher.App;

public static class AppComposition
{
    /// <param name="catalog">The catalog source for this run, or null to run without a catalog.</param>
    /// <param name="crashReportDirectory">
    /// The folder the crash reports are written to, for the local diagnostics export; null when unknown.
    /// </param>
    /// <param name="applicationDataDirectory">
    /// The launcher's own data folder; the diagnostics export never writes a bundle into it. Null when unknown.
    /// </param>
    /// <param name="installedMods">
    /// The installed-mods source for presentation. Development previews remain read-only; the
    /// installation service always reads its own ownership store.
    /// </param>
    public static ServiceProvider Create(
        string? logDirectory,
        string databasePath,
        bool enableSteamDiscovery = true,
        LauncherCatalogOptions? catalog = null,
        IInstalledModsSource? installedMods = null,
        string? installationDatabaseDirectory = null,
        ICrashReportStatus? crashReports = null,
        string? crashReportDirectory = null,
        string? applicationDataDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var services = new ServiceCollection();
        services.AddLauncherLogging(logDirectory);
        if (crashReports is not null)
        {
            services.AddSingleton(crashReports);
        }
        services.AddSingleton<IManualGamePathRepository>(_ => new SqliteManualGamePathRepository(databasePath));
        services.AddSingleton<GamePathValidator>();
        if (enableSteamDiscovery)
        {
            services.AddSingleton<ISteamRootLocator, WindowsSteamRootLocator>();
            services.AddSingleton<ISteamInstallationDiscovery, SteamInstallationDiscovery>();
        }
        else
        {
            services.AddSingleton<ISteamInstallationDiscovery, EmptySteamInstallationDiscovery>();
        }

        services.AddSingleton<IGameInstallationService, GameInstallationService>();
        services.AddSingleton<IGameLibrarySource, GameLibrarySource>();
        services.AddSingleton<ILaunchProfileRepository>(_ => new SqliteLaunchProfileRepository(databasePath));
        services.AddSingleton<IGameLaunchService, GameLaunchService>();
        services.AddSingleton<IRequiredGameDetector>(provider => new RequiredGameDetector(
            provider.GetRequiredService<IGameInstallationService>(),
            provider.GetRequiredService<ISteamInstallationDiscovery>(),
            SupportedGameCatalog.GetGames().ToDictionary(game => game.Id, game => game.Title, StringComparer.Ordinal),
            provider.GetRequiredService<ILogger<RequiredGameDetector>>()));
        services.AddSingleton<ModAssessor>();
        services.AddSingleton<ModEligibilityEvaluator>();
        if (catalog is not null)
        {
            services.AddLauncherCatalog(catalog);
        }

        if (installationDatabaseDirectory is not null)
        {
            Directory.CreateDirectory(installationDatabaseDirectory);
            if (catalog is null)
            {
                services.AddSingleton<ICatalogService, UnconfiguredCatalogService>();
                services.AddSingleton<IDownloadQueue, EmptyDownloadQueue>();
            }

            services.AddLauncherInstallations(
                installationDatabaseDirectory,
                installedMods);
        }
        else
        {
            services.AddSingleton(installedMods ?? new EmptyInstalledModsSource());
        }

        // The diagnostics export reads only the log and crash-report folders; it has no network access.
        services.AddSingleton<IDiagnosticsExporter>(provider => new DiagnosticsExporter(
            logDirectory,
            crashReportDirectory,
            () => provider.GetRequiredService<IInstalledModsSource>().GetSnapshot(),
            typeof(AppComposition).Assembly,
            applicationDataDirectory: applicationDataDirectory));
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<MainWindow>();

        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
    }
}
