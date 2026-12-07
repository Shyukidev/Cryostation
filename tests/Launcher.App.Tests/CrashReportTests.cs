using System.Diagnostics;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Controls;
using Launcher.App.Library;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.Infrastructure.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

public sealed class CrashReportTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "Cryostation.CrashTests-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("startup", "MainLoop")]
    [InlineData("dispatcher", "Dispatcher")]
    [InlineData("worker", "BackgroundThread")]
    [InlineData("concurrent", "BackgroundThread")]
    [InlineData("task", "UnobservedTask")]
    public async Task RealChildProcessProducesExactlyOnePrivateReport(string mode, string expectedOrigin)
    {
        var result = await RunHost(mode, _directory);
        if (mode == "task")
        {
            Assert.Equal(0, result.ExitCode);
            Assert.Empty(result.Output);
        }
        else
        {
            Assert.NotEqual(0, result.ExitCode);
            if (mode != "concurrent")
            {
                Assert.Equal("Fatal:Saved", result.Output.Trim());
            }

            Assert.DoesNotContain("PRIVATE", result.Output, StringComparison.Ordinal);
        }

        var file = Assert.Single(Directory.GetFiles(_directory));
        Assert.EndsWith(".json", file, StringComparison.Ordinal);
        var text = File.ReadAllText(file);
        Assert.DoesNotContain("PRIVATE", text, StringComparison.Ordinal);
        Assert.DoesNotContain(_directory, text, StringComparison.OrdinalIgnoreCase);
        using var report = JsonDocument.Parse(text);
        Assert.Equal(expectedOrigin, report.RootElement.GetProperty("origin").GetString());
        Assert.NotEmpty(report.RootElement.GetProperty("exceptions").EnumerateArray());
    }

    [Fact]
    public async Task NormalExitCreatesNoReport()
    {
        var result = await RunHost("normal", _directory);
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Empty(Directory.GetFileSystemEntries(_directory));
    }

    [Fact]
    public async Task StartupFailureCannotMasqueradeAsASavedReportWhenStorageIsBlocked()
    {
        Directory.CreateDirectory(_directory);
        var blocked = Path.Combine(_directory, "blocked");
        File.WriteAllText(blocked, "preserve");
        var result = await RunHost("startup", blocked);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal("Fatal:Unavailable", result.Output.Trim());
        Assert.Equal("preserve", File.ReadAllText(blocked));
        Assert.Single(Directory.GetFileSystemEntries(_directory));
    }

    [Fact]
    public async Task FailedNotificationStillReturnsFailureAndPreservesTheReport()
    {
        var result = await RunHost("notification-failure", _directory);
        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Single(Directory.GetFiles(_directory, "*.json"));
        Assert.Contains("A local crash report was saved", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", result.Error, StringComparison.Ordinal);
    }

    [AvaloniaTheory]
    [InlineData(760)]
    [InlineData(1001)]
    [InlineData(1280)]
    public void SettingsDisplayTheLocalOnlyStatusAndLaterFailureAtSupportedWidths(int width)
    {
        var writer = new FileCrashReportWriter(_directory, typeof(Program).Assembly);
        using var viewModel = CreateViewModel(writer);
        viewModel.SelectedPage = viewModel.Pages[4];
        var window = new MainWindow(viewModel) { Width = width, Height = 720 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var settings = Assert.IsType<SettingsScreenViewModel>(viewModel.CurrentScreen);
            var badge = Assert.Single(window.GetVisualDescendants().OfType<StatusBadge>(),
                control => AutomationProperties.GetAutomationId(control) == "CrashReportStatus");
            Assert.Equal(AppStrings.SettingsCrashReportsLocal, badge.Text);
            Assert.Equal(StatusTone.Success, badge.Tone);
            Assert.Equal(AppStrings.SettingsCrashReports, AutomationProperties.GetName(badge));
            var row = Assert.IsType<Grid>(badge.Parent);
            Assert.True(badge.Bounds.Right <= row.Bounds.Width);
            Assert.False(Assert.IsType<Border>(window.FindControl<Border>("CrashReportingWarning")).IsVisible);

            Directory.Delete(_directory);
            File.WriteAllText(_directory, "blocked");
            Assert.Equal(CrashReportResult.Unavailable, writer.Write(new Exception(), CrashOrigin.UnobservedTask));
            Assert.Equal(StatusTone.Warning, settings.CrashReportTone);
            Assert.Equal(AppStrings.SettingsLoggingUnavailable, badge.Text);
            Assert.True(Assert.IsType<Border>(window.FindControl<Border>("CrashReportingWarning")).IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task BackgroundFailureMarshalsToTheUiAndDisposalUnsubscribes()
    {
        var status = new TestCrashStatus();
        var viewModel = CreateViewModel(status);
        Assert.Equal(1, status.SubscriberCount);
        viewModel.SelectedPage = viewModel.Pages[4];
        var settings = Assert.IsType<SettingsScreenViewModel>(viewModel.CurrentScreen);
        var notified = false;
        settings.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SettingsScreenViewModel.CrashReportStatusText))
            {
                Assert.True(Dispatcher.UIThread.CheckAccess());
                notified = true;
            }
        };
        await Task.Run(status.Fail);
        Dispatcher.UIThread.RunJobs();
        Assert.True(notified);
        Assert.Equal(StatusTone.Warning, settings.CrashReportTone);
        viewModel.Dispose();
        Assert.Equal(0, status.SubscriberCount);
    }

    [AvaloniaFact]
    public void CompositionUsesTheSuppliedReporterAndMissingReporterIsNotClaimedActive()
    {
        var status = new TestCrashStatus();
        using var services = AppComposition.Create(null, ":memory:", enableSteamDiscovery: false, crashReports: status);
        Assert.Same(status, services.GetRequiredService<ICrashReportStatus>());
        var viewModel = services.GetRequiredService<MainWindowViewModel>();
        viewModel.SelectedPage = viewModel.Pages[4];
        Assert.Equal(StatusTone.Success, Assert.IsType<SettingsScreenViewModel>(viewModel.CurrentScreen).CrashReportTone);
        using var missing = CreateViewModel(null);
        missing.SelectedPage = missing.Pages[4];
        var settings = Assert.IsType<SettingsScreenViewModel>(missing.CurrentScreen);
        Assert.Equal(AppStrings.SettingsCrashReportsNotConfigured, settings.CrashReportStatusText);
        Assert.Equal(StatusTone.Neutral, settings.CrashReportTone);
        Assert.False(missing.IsCrashReportingUnavailable);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
        else if (File.Exists(_directory))
        {
            File.Delete(_directory);
        }
    }

    private static MainWindowViewModel CreateViewModel(ICrashReportStatus? reports) =>
        new(NullLogger<MainWindowViewModel>.Instance, new TestLoggingStatus(), new PreviewGameLibrarySource(), crashReports: reports);

    private static async Task<(int ExitCode, string Output, string Error)> RunHost(string mode, string directory)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "crash-host", "Launcher.App.CrashHost.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(directory);
        start.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        start.Environment["COMPlus_DbgEnableMiniDump"] = "0";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Crash host did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }

        return (process.ExitCode, await output, await error);
    }

    private sealed class TestCrashStatus : ICrashReportStatus
    {
        private EventHandler? _changed;
        public bool IsUnavailable { get; private set; }
        public int SubscriberCount => _changed?.GetInvocationList().Length ?? 0;
        public event EventHandler? BecameUnavailable
        {
            add => _changed += value;
            remove => _changed -= value;
        }

        public void Fail()
        {
            IsUnavailable = true;
            _changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
