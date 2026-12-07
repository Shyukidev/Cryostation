using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Launcher.App;

/// <summary>
/// Test-window mode only (<c>--test-window-position</c>). Windows UI Automation activates the
/// window whenever the native test driver invokes or selects an element (measured 2026-12-05: the
/// activation arrives through the message loop, not from Avalonia or this app, and the driver may
/// not undo it). While the window is inactive this guard remembers the last window of another
/// process that had the foreground; when the window becomes active, it hands the foreground back
/// at once. The owner keeps keyboard and mouse in the program he is using while a test runs.
/// Never active in a normal start.
/// </summary>
internal static partial class TestWindowFocusGuard
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    internal static void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var ownProcess = (uint)Environment.ProcessId;
        nint lastForeign = 0;

        void Remember()
        {
            if (window.IsActive)
            {
                return;
            }

            var foreground = GetForegroundWindow();
            if (foreground != 0 && GetWindowThreadProcessId(foreground, out var process) != 0 && process != ownProcess)
            {
                lastForeign = foreground;
            }
        }

        var timer = new DispatcherTimer(PollInterval, DispatcherPriority.Background, (_, _) => Remember());
        window.Opened += (_, _) =>
        {
            Remember();
            timer.Start();
        };
        window.Closed += (_, _) => timer.Stop();
        window.Activated += (_, _) =>
        {
            var target = lastForeign;
            if (target != 0 && IsWindow(target))
            {
                Dispatcher.UIThread.Post(() => SetForegroundWindow(target), DispatcherPriority.Send);
            }
        };
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint processId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);
}
