using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Threading;
using Launcher.App.Diagnostics;
using Launcher.App.Library;
using Launcher.App.ViewModels;
using Launcher.Infrastructure.Diagnostics;
using Launcher.Infrastructure.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.CrashHost;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 2)
        {
            return 2;
        }

        var writer = new FileCrashReportWriter(args[1], typeof(Launcher.App.Program).Assembly);
        return new CrashReportSession(writer, result =>
        {
            if (args[0] == "notice")
            {
                CrashNotification.Show(result);
            }
            else if (args[0] == "notification-failure")
            {
                throw new InvalidOperationException("PRIVATE-CANARY notification");
            }
            else
            {
                Console.WriteLine("Fatal:" + result);
            }
        }).Run(() =>
        {
            switch (args[0])
            {
                case "normal":
                    return 0;
                case "startup":
                case "notice":
                case "notification-failure":
                    throw new InvalidOperationException("PRIVATE-CANARY C:\\Users\\Private\\game --secret=CANARY");
                case "dispatcher":
                    AppBuilder.Configure<Application>().UsePlatformDetect().SetupWithoutStarting();
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                    {
                        Dispatcher.UIThread.Post(() => throw new IOException("PRIVATE-CANARY https://private.test/token"));
                        Dispatcher.UIThread.MainLoop(timeout.Token);
                    }

                    return 3;
                case "worker":
                    new Thread(() => throw new InvalidOperationException("PRIVATE-CANARY background")).Start();
                    Thread.Sleep(TimeSpan.FromSeconds(15));
                    return 3;
                case "concurrent":
                    using (var barrier = new Barrier(8))
                    {
                        for (var index = 0; index < 8; index++)
                        {
                            new Thread(() =>
                            {
                                barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                                throw new IOException("PRIVATE-CANARY simultaneous");
                            }).Start();
                        }

                        Thread.Sleep(TimeSpan.FromSeconds(15));
                    }

                    return 3;
                case "task":
                    var weak = CreateFaultedTask();
                    var second = CreateFaultedTask();
                    for (var attempt = 0; attempt < 100; attempt++)
                    {
                        GC.Collect();
                        GC.WaitForPendingFinalizers();
                        if (!weak.IsAlive && !second.IsAlive)
                        {
                            return 0;
                        }

                        Thread.Sleep(20);
                    }

                    return 3;
                case "settings":
                    AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();
                    using (var viewModel = new MainWindowViewModel(
                        NullLogger<MainWindowViewModel>.Instance, new AvailableLoggingStatus(),
                        new PreviewGameLibrarySource(), crashReports: writer))
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2)))
                    {
                        viewModel.SelectedPage = viewModel.Pages[4];
                        var window = new MainWindow(viewModel);
                        window.Closed += (_, _) => timeout.Cancel();
                        window.Show();
                        Dispatcher.UIThread.MainLoop(timeout.Token);
                        window.Close();
                    }

                    return 0;
                default:
                    return 2;
            }
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateFaultedTask()
    {
        var task = Task.Run(() => throw new InvalidOperationException("PRIVATE-CANARY unobserved"));
        SpinWait.SpinUntil(() => task.IsCompleted, TimeSpan.FromSeconds(5));
        return new WeakReference(task);
    }

    private sealed class AvailableLoggingStatus : ILoggingStatus
    {
        public bool IsUnavailable => false;
        public event EventHandler? BecameUnavailable { add { } remove { } }
    }
}
