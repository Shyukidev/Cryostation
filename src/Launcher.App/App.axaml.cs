using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Launcher.Core.Catalog;
using Launcher.Infrastructure.Downloads;
using Launcher.Infrastructure.Diagnostics;
using Launcher.Infrastructure.Mods;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Launcher.App;

public partial class App : Application
{
    internal ICrashReportStatus? CrashReports { get; init; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localApplicationData))
            {
                throw new InvalidOperationException("The local application data directory is unavailable.");
            }

            var applicationDataDirectory = Path.Combine(localApplicationData, "UniversalModLauncher");
            var logDirectory = Path.Combine(applicationDataDirectory, "logs");
            var databasePath = Path.Combine(applicationDataDirectory, "launcher.db");
            var commandLine = CatalogCommandLine.Parse(desktop.Args ?? [], applicationDataDirectory);
            var installedStateCommandLine = InstalledStateCommandLine.Parse(desktop.Args ?? []);
            var installedState = installedStateCommandLine.FilePath is null
                ? null
                : DevelopmentInstalledModsSource.Load(installedStateCommandLine.FilePath);

            var services = AppComposition.Create(
                logDirectory,
                databasePath,
                catalog: commandLine.Options,
                installedMods: installedState?.Source,
                installationDatabaseDirectory: Path.Combine(applicationDataDirectory, "installations"),
                crashReports: CrashReports,
                crashReportDirectory: Path.Combine(applicationDataDirectory, "crashes"),
                applicationDataDirectory: applicationDataDirectory);
            var mainWindow = services.GetRequiredService<MainWindow>();
            var testWindow = TestWindowCommandLine.Parse(desktop.Args ?? []);
            ApplyTestWindowPosition(mainWindow, testWindow);
            desktop.MainWindow = mainWindow;
            var logger = services.GetRequiredService<ILogger<App>>();
            logger.LogInformation("Launcher started");
            if (testWindow.Problem is not null)
            {
                logger.LogWarning("The test window option was ignored: {Problem}", testWindow.Problem);
            }
            else if (testWindow.HasPosition)
            {
                logger.LogInformation("Test window placement is active (opens without activation)");
            }
            if (commandLine.Problem is not null)
            {
                logger.LogWarning("The catalog option was ignored and no catalog is used: {Problem}", commandLine.Problem);
            }

            if (installedStateCommandLine.Problem is not null)
            {
                logger.LogWarning("The installed-state option was ignored: {Problem}", installedStateCommandLine.Problem);
            }

            if (installedState?.Problem is not null)
            {
                logger.LogWarning("The installed-state file was ignored: {Problem}", installedState.Problem);
            }
            else if (installedState is not null)
            {
                logger.LogInformation("Development installed-state preview is active");
            }

            if (commandLine.Options is not null)
            {
                var source = services.GetRequiredService<ICatalogService>().Source;
                logger.LogInformation(
                    "Catalog source is {Kind} at {Host} (built-in default: {BuiltInDefault})",
                    source.Kind,
                    source.Host,
                    commandLine.IsBuiltInDefault);
                var downloader = services.GetRequiredService<PackageDownloader>();
                _ = Task.Run(() => downloader.CleanStaging());
            }

            desktop.Exit += (_, _) =>
            {
                logger.LogInformation("Launcher stopped");
                services.Dispose();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Opens the window at the test driver's position, without activation, so a native test never
    /// takes focus or input from the program the owner is using. Does nothing without the option.
    /// </summary>
    internal static void ApplyTestWindowPosition(Window window, TestWindowCommandLine testWindow)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(testWindow);
        if (testWindow is not { X: { } x, Y: { } y })
        {
            return;
        }

        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Position = new PixelPoint(x, y);
        window.ShowActivated = false;
        TestWindowFocusGuard.Attach(window);
    }
}
