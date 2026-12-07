using Avalonia.Threading;
using Launcher.Infrastructure.Diagnostics;

namespace Launcher.App.Diagnostics;

internal sealed class CrashReportSession(FileCrashReportWriter writer, Action<CrashReportResult> notifyFatal)
{
    private readonly object _fatalGate = new();
    private bool _fatalReported;
    private int _taskReported;

    internal int Run(Func<int> application)
    {
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        Dispatcher.UIThread.UnhandledException += OnDispatcherException;
        try
        {
            return application();
        }
        catch (Exception exception)
        {
            ReportFatal(exception, CrashOrigin.MainLoop);
            return 1;
        }
        finally
        {
            Dispatcher.UIThread.UnhandledException -= OnDispatcherException;
            TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
            AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
        }
    }

    private void OnDispatcherException(object? sender, DispatcherUnhandledExceptionEventArgs args)
    {
        ReportFatal(args.Exception, CrashOrigin.Dispatcher);
        // Do not set Handled: the failed application must unwind, not keep using potentially corrupt state.
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs args) =>
        ReportFatal(args.ExceptionObject as Exception, CrashOrigin.BackgroundThread);

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs args)
    {
        if (Interlocked.Exchange(ref _taskReported, 1) == 0)
        {
            writer.Write(args.Exception, CrashOrigin.UnobservedTask);
        }
        // Do not change the runtime's task-exception policy or treat this as a fatal crash.
    }

    private void ReportFatal(Exception? exception, CrashOrigin origin)
    {
        CrashReportResult result;
        lock (_fatalGate)
        {
            if (_fatalReported)
            {
                return;
            }

            _fatalReported = true;
            // A second fatal thread must wait for the first write before it lets the runtime terminate.
            result = writer.Write(exception, origin);
        }

        try
        {
            notifyFatal(result);
        }
        catch (Exception)
        {
            // Resource/UI initialization may itself be the crash. Never print the original exception.
            Console.Error.WriteLine(result == CrashReportResult.Saved
                ? "Cryostation must close. A local crash report was saved; the error dialog could not be shown. Nothing was sent."
                : "Cryostation must close. The crash report could not be saved and the error dialog could not be shown. Nothing was sent.");
        }
    }
}
