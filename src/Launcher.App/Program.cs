using Avalonia;
using Launcher.App.Diagnostics;
using Launcher.Infrastructure.Diagnostics;

namespace Launcher.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var directory = string.IsNullOrWhiteSpace(localData) || !Path.IsPathFullyQualified(localData) ||
            localData.StartsWith(@"\\", StringComparison.Ordinal)
            ? null
            : Path.Combine(localData, "UniversalModLauncher", "crashes");
        var reports = new FileCrashReportWriter(directory, typeof(Program).Assembly);
        return new CrashReportSession(reports, CrashNotification.Show).Run(
            () => BuildAvaloniaApp(reports).StartWithClassicDesktopLifetime(args));
    }

    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(null);

    private static AppBuilder BuildAvaloniaApp(ICrashReportStatus? reports)
    {
        return AppBuilder.Configure(() => new App { CrashReports = reports }).UsePlatformDetect();
    }
}
