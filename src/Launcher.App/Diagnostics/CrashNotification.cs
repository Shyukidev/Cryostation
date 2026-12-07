using System.Runtime.InteropServices;
using Launcher.App.Resources;
using Launcher.Infrastructure.Diagnostics;

namespace Launcher.App.Diagnostics;

internal static partial class CrashNotification
{
    internal static void Show(CrashReportResult result)
    {
        var message = result == CrashReportResult.Saved
            ? AppStrings.CrashReportSaved
            : AppStrings.CrashReportFailed;
        if (!OperatingSystem.IsWindows() || MessageBox(0, message, AppStrings.AppName, 0x00012010) == 0)
        {
            Console.Error.WriteLine(message);
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint window, string text, string caption, uint flags);
}
