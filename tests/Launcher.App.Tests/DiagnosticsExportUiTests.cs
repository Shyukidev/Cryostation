using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.RegularExpressions;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Controls;
using Launcher.App.Library;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Infrastructure.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// "Export diagnostics" on the Settings page: the view model's states and messages, and the
/// button, save-dialog seam and result in the real view with the real exporter writing into a
/// temporary folder.
/// </summary>
public sealed class DiagnosticsExportUiTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cryostation-export-ui-" + Guid.NewGuid().ToString("N"));
    private readonly string _logs;
    private readonly string _crashes;
    private readonly string _output;

    public DiagnosticsExportUiTests()
    {
        _logs = Directory.CreateDirectory(Path.Combine(_root, "UniversalModLauncher", "logs")).FullName;
        _crashes = Directory.CreateDirectory(Path.Combine(_root, "UniversalModLauncher", "crashes")).FullName;
        _output = Directory.CreateDirectory(Path.Combine(_root, "output")).FullName;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task ExportReportsWhatWasSavedAndNeverLogsTheChosenPath()
    {
        var logger = new CapturingLogger();
        var gate = new TaskCompletionSource();
        var exporter = new FakeDiagnosticsExporter { Gate = gate };
        var settings = CreateSettings(exporter, logger);
        var destination = Path.Combine(_output, "private-folder-name", "bundle.zip");
        Assert.True(settings.CanExportDiagnostics);
        Assert.Equal(AppStrings.SettingsExportDiagnosticsDescription, settings.ExportDiagnosticsHelp);
        Assert.Equal(AppStrings.SettingsExportButton, settings.ExportDiagnosticsButtonText);
        Assert.False(settings.HasExportResult);

        var export = settings.ExportDiagnosticsAsync(destination, overwriteConfirmed: true);

        Assert.True(settings.IsExportingDiagnostics);
        Assert.False(settings.CanExportDiagnostics);
        Assert.Equal(AppStrings.SettingsExportBusy, settings.ExportDiagnosticsButtonText);
        // A second request while one is running is ignored.
        await settings.ExportDiagnosticsAsync(destination, overwriteConfirmed: true);
        Assert.Single(exporter.Calls);

        gate.SetResult();
        await export;

        Assert.Equal((destination, true), Assert.Single(exporter.Calls));
        Assert.False(settings.IsExportingDiagnostics);
        Assert.True(settings.CanExportDiagnostics);
        Assert.True(settings.HasExportResult);
        Assert.Equal(StatusTone.Success, settings.ExportResultTone);
        Assert.Equal(AppStrings.SettingsExportSucceededTitle, settings.ExportResultTitle);
        Assert.Equal(
            "bundle.zip contains 3 log and crash-report files. Review it before you share it; nothing was sent.",
            settings.ExportResultMessage);
        Assert.Contains(logger.Entries, entry => entry.Contains("Outcome=Exported", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, entry => entry.Contains("private-folder-name", StringComparison.Ordinal)
            || entry.Contains("bundle.zip", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(DiagnosticsExportOutcome.DestinationExists, StatusTone.Warning, nameof(AppStrings.SettingsExportExists))]
    [InlineData(DiagnosticsExportOutcome.DestinationUnavailable, StatusTone.Danger, nameof(AppStrings.SettingsExportDestinationUnavailable))]
    [InlineData(DiagnosticsExportOutcome.Failed, StatusTone.Danger, nameof(AppStrings.SettingsExportFailed))]
    [InlineData(DiagnosticsExportOutcome.Cancelled, StatusTone.Danger, nameof(AppStrings.SettingsExportFailed))]
    public async Task AnExportThatDidNotWriteTheFileIsNeverReportedAsSaved(
        DiagnosticsExportOutcome outcome, StatusTone tone, string messageName)
    {
        var exporter = new FakeDiagnosticsExporter { Result = new DiagnosticsExportResult(outcome) };
        var settings = CreateSettings(exporter);

        await settings.ExportDiagnosticsAsync(Path.Combine(_output, "bundle.zip"), overwriteConfirmed: false);

        Assert.Equal((Path.Combine(_output, "bundle.zip"), false), Assert.Single(exporter.Calls));
        Assert.Equal(AppStrings.SettingsExportFailedTitle, settings.ExportResultTitle);
        Assert.Equal(tone, settings.ExportResultTone);
        Assert.Equal((string)typeof(AppStrings).GetProperty(messageName)!.GetValue(null)!, settings.ExportResultMessage);
    }

    [Fact]
    public async Task OmittedFilesAnUnexpectedFailureAndAMissingExporterAreShownHonestly()
    {
        var exporter = new FakeDiagnosticsExporter
        {
            Result = new DiagnosticsExportResult(DiagnosticsExportOutcome.Exported, 1, 2, Truncated: true, 99)
        };
        var settings = CreateSettings(exporter);
        await settings.ExportDiagnosticsAsync(Path.Combine(_output, "a.zip"), overwriteConfirmed: false);
        Assert.Equal(StatusTone.Warning, settings.ExportResultTone);
        Assert.Equal(
            "a.zip contains 1 log or crash-report file; 2 files were left out and listed in its manifest. "
            + "Review it before you share it; nothing was sent.",
            settings.ExportResultMessage);

        exporter.Failure = new InvalidOperationException("secret detail");
        await settings.ExportDiagnosticsAsync(Path.Combine(_output, "a.zip"), overwriteConfirmed: false);
        Assert.Equal(StatusTone.Danger, settings.ExportResultTone);
        Assert.Equal(AppStrings.SettingsExportFailed, settings.ExportResultMessage);

        settings.ShowDiagnosticsPickerError(AppStrings.SettingsExportPickerFailed);
        Assert.Equal(AppStrings.SettingsExportPickerFailed, settings.ExportResultMessage);
        Assert.Equal(AppStrings.SettingsExportFailedTitle, settings.ExportResultTitle);

        var unconfigured = CreateSettings(null);
        Assert.False(unconfigured.CanExportDiagnostics);
        Assert.Equal(AppStrings.SettingsExportUnavailable, unconfigured.ExportDiagnosticsHelp);
        await unconfigured.ExportDiagnosticsAsync(Path.Combine(_output, "b.zip"), overwriteConfirmed: true);
        Assert.False(unconfigured.HasExportResult);
        Assert.Matches("^cryostation-diagnostics-[0-9]{8}-[0-9]{6}[.]zip$", unconfigured.SuggestedDiagnosticsFileName);
    }

    [AvaloniaFact]
    public async Task TheButtonAsksWhereToSaveAndWritesARedactedBundleThere()
    {
        File.WriteAllText(
            Path.Combine(_logs, "launcher-20261127.jsonl"),
            """{"MessageTemplate":"Opened C:\\Users\\jtester\\AppData for jtester on JANE-PC"}""");
        File.WriteAllText(Path.Combine(_crashes, "crash-0123456789abcdef0123456789abcdef.json"), """{"category":"InvalidOperation"}""");
        var exporter = new DiagnosticsExporter(
            _logs,
            _crashes,
            () => RecordedInstalledMods.TwoGames().GetSnapshot(),
            typeof(AppComposition).Assembly,
            new DiagnosticsIdentity("jtester", @"C:\Users\jtester", "JANE-PC"));
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new PreviewGameLibrarySource(),
            diagnosticsExporter: exporter);
        var window = new MainWindow(viewModel) { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            viewModel.SelectedPage = viewModel.Pages[4];
            Dispatcher.UIThread.RunJobs();
            var settings = Assert.IsType<SettingsScreenViewModel>(viewModel.CurrentScreen);
            var view = Assert.Single(window.GetVisualDescendants().OfType<SettingsView>());
            var button = HeadlessInput.ByAutomationId<Button>(window, "ExportDiagnosticsButton");
            var result = HeadlessInput.ByAutomationId<InfoBar>(window, "ExportDiagnosticsResult");
            Assert.True(button.IsEffectivelyEnabled);
            Assert.Equal(AppStrings.SettingsExportDiagnosticsDescription, ToolTip.GetTip(button));
            Assert.Equal(AppStrings.SettingsExportDiagnostics, AutomationProperties.GetName(button));
            Assert.False(result.IsVisible);

            // Cancelling the dialog writes nothing and shows nothing.
            var suggested = new List<string>();
            view.ExportDestinationPicker = name =>
            {
                suggested.Add(name);
                return Task.FromResult<DiagnosticsExportDestination?>(null);
            };
            HeadlessInput.Click(window, button);
            Assert.Matches("^cryostation-diagnostics-[0-9]{8}-[0-9]{6}[.]zip$", Assert.Single(suggested));
            Assert.False(settings.HasExportResult);
            Assert.Empty(Directory.GetFileSystemEntries(_output));

            // A chosen file is written through the real exporter.
            var destination = Path.Combine(_output, "bundle.zip");
            view.ExportDestinationPicker = _ => Task.FromResult<DiagnosticsExportDestination?>(
                new DiagnosticsExportDestination(destination, OverwriteConfirmed: false));
            HeadlessInput.Click(window, button);
            await HeadlessInput.WaitUntilAsync(() => settings.HasExportResult);

            Assert.True(result.IsEffectivelyVisible);
            Assert.Equal(StatusTone.Success, result.Severity);
            Assert.Equal(AppStrings.SettingsExportSucceededTitle, result.Title);
            Assert.Equal(
                "bundle.zip contains 2 log and crash-report files. Review it before you share it; nothing was sent.",
                result.Message);
            Assert.Equal([destination], Directory.GetFileSystemEntries(_output));
            using (var archive = ZipFile.OpenRead(destination))
            {
                Assert.Equal(
                    ["crashes-crash-0123456789abcdef0123456789abcdef.json", "environment.json", "installed-mods.json",
                        "logs-launcher-20261127.jsonl", "manifest.json"],
                    archive.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
                using var reader = new StreamReader(archive.GetEntry("logs-launcher-20261127.jsonl")!.Open());
                var log = reader.ReadToEnd();
                Assert.Equal("""{"MessageTemplate":"Opened %USERPROFILE%/<path> for <user> on <machine>"}""", log);
                using var mods = new StreamReader(archive.GetEntry("installed-mods.json")!.Open());
                Assert.Contains("skul-coop", mods.ReadToEnd(), StringComparison.Ordinal);
            }

            // The same file again without the dialog's consent is not replaced.
            var before = File.ReadAllBytes(destination);
            HeadlessInput.Click(window, button);
            await HeadlessInput.WaitUntilAsync(() => settings.ExportResultMessage == AppStrings.SettingsExportExists);
            Assert.Equal(StatusTone.Warning, result.Severity);
            Assert.Equal(before, File.ReadAllBytes(destination));

            // A dialog that fails is reported; nothing is written.
            view.ExportDestinationPicker = _ => throw new IOException("dialog failed");
            HeadlessInput.Click(window, button);
            Assert.Equal(AppStrings.SettingsExportPickerFailed, result.Message);
            Assert.Equal(StatusTone.Danger, result.Severity);
            view.ExportDestinationPicker = _ => Task.FromResult<DiagnosticsExportDestination?>(
                new DiagnosticsExportDestination(string.Empty, OverwriteConfirmed: true));
            HeadlessInput.Click(window, button);
            Assert.Equal(AppStrings.SettingsExportPickerNoLocalPath, result.Message);
            Assert.Equal([destination], Directory.GetFileSystemEntries(_output));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void WithoutAnExporterTheButtonIsDisabledAndExplainsWhy()
    {
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance, new TestLoggingStatus(), new PreviewGameLibrarySource());
        var window = new MainWindow(viewModel) { Width = 760, Height = 540 };
        window.Show();
        try
        {
            viewModel.SelectedPage = viewModel.Pages[4];
            Dispatcher.UIThread.RunJobs();
            var view = Assert.Single(window.GetVisualDescendants().OfType<SettingsView>());
            var picked = 0;
            view.ExportDestinationPicker = _ =>
            {
                picked++;
                return Task.FromResult<DiagnosticsExportDestination?>(null);
            };
            var button = HeadlessInput.ByAutomationId<Button>(window, "ExportDiagnosticsButton");

            Assert.False(button.IsEffectivelyEnabled);
            Assert.Equal(AppStrings.SettingsExportUnavailable, ToolTip.GetTip(button));
            Assert.True(ToolTip.GetShowOnDisabled(button));
            Assert.Equal(AppStrings.SettingsExportUnavailable, AutomationProperties.GetHelpText(button));

            HeadlessInput.Click(window, button);

            Assert.Equal(0, picked);
            Assert.False(HeadlessInput.ByAutomationId<InfoBar>(window, "ExportDiagnosticsResult").IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task TheComposedLauncherExportsOnlyFromItsLogAndCrashFolders()
    {
        File.WriteAllText(Path.Combine(_crashes, "crash-0123456789abcdef0123456789abcdef.json"), """{"category":"InvalidOperation"}""");
        File.WriteAllText(Path.Combine(_root, "UniversalModLauncher", "launcher.db"), "SENTINEL-DATABASE");
        var destination = Path.Combine(_output, "composed.zip");
        using (var services = AppComposition.Create(
            _logs,
            ":memory:",
            enableSteamDiscovery: false,
            crashReportDirectory: _crashes))
        {
            services.GetRequiredService<ILogger<DiagnosticsExportUiTests>>().LogInformation("Composed launcher started");
            var viewModel = services.GetRequiredService<MainWindowViewModel>();
            viewModel.SelectedPage = viewModel.Pages[4];
            var settings = Assert.IsType<SettingsScreenViewModel>(viewModel.CurrentScreen);
            Assert.True(settings.CanExportDiagnostics);

            // The launcher's own log is still open for writing while it is exported.
            await settings.ExportDiagnosticsAsync(destination, overwriteConfirmed: false);

            Assert.Equal(StatusTone.Success, settings.ExportResultTone);
        }

        using var archive = ZipFile.OpenRead(destination);
        var names = archive.Entries.Select(entry => entry.FullName).ToList();
        Assert.Equal(5, names.Count);
        Assert.Contains("crashes-crash-0123456789abcdef0123456789abcdef.json", names);
        Assert.Single(names, name => Regex.IsMatch(name, "^logs-launcher-[0-9]{8}[.]jsonl$"));
        Assert.DoesNotContain(names, name => name.Contains("launcher.db", StringComparison.OrdinalIgnoreCase));
        using var log = new StreamReader(archive.Entries.Single(entry => entry.FullName.StartsWith("logs-", StringComparison.Ordinal)).Open());
        Assert.Contains("Composed launcher started", log.ReadToEnd(), StringComparison.Ordinal);
        Assert.All(archive.Entries, entry =>
        {
            using var reader = new StreamReader(entry.Open());
            Assert.DoesNotContain("SENTINEL", reader.ReadToEnd(), StringComparison.Ordinal);
        });
    }

    private static SettingsScreenViewModel CreateSettings(IDiagnosticsExporter? exporter, ILogger? logger = null) =>
        new(
            new Launcher.App.ViewModels.NavigationPage("settings", AppStrings.Settings, AppStrings.SettingsHeading, AppStrings.SettingsDescription, AppStrings.SettingsNextStep),
            new TestLoggingStatus(),
            diagnosticsExporter: exporter,
            logger: logger);

    private sealed class CapturingLogger : ILogger
    {
        private readonly ConcurrentQueue<string> _entries = new();

        public IReadOnlyCollection<string> Entries => _entries;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(" ", pairs.Select(pair => $"{pair.Key}={pair.Value}"))
                : string.Empty;
            _entries.Enqueue($"{formatter(state, exception)} | {values} | {exception}");
        }
    }
}
