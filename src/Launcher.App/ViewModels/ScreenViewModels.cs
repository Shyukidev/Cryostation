using System.Windows.Input;
using Launcher.Core.Installations;
using Launcher.App.Resources;
using Launcher.Infrastructure.Logging;
using Microsoft.Extensions.Logging;

using Launcher.Infrastructure.Diagnostics;

namespace Launcher.App.ViewModels;

/// <summary>A screen shown in the shell's content area. Views are matched to these by data templates.</summary>
public abstract class ScreenViewModel : ObservableObject;

/// <summary>A screen that belongs to one sidebar navigation page.</summary>
public abstract class PageScreenViewModel : ScreenViewModel
{
    protected PageScreenViewModel(NavigationPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        Page = page;
    }

    public NavigationPage Page { get; }
}

public sealed class LibraryScreenViewModel : PageScreenViewModel
{
    public LibraryScreenViewModel(NavigationPage page, IReadOnlyList<GameViewModel> games, int discoveryWarningCount) : base(page)
    {
        ArgumentNullException.ThrowIfNull(games);
        ArgumentOutOfRangeException.ThrowIfNegative(discoveryWarningCount);
        Games = games;
        DiscoveryWarningCount = discoveryWarningCount;
        foreach (var game in Games)
        {
            game.InstallationChanged += OnGameInstallationChanged;
            game.ModsChanged += OnGameModsChanged;
        }
    }

    public IReadOnlyList<GameViewModel> Games { get; }
    public int DiscoveryWarningCount { get; }
    public bool HasDiscoveryWarnings => DiscoveryWarningCount > 0;
    public string DiscoveryWarningTitle => AppStrings.LibrarySteamWarningTitle;
    public string DiscoveryWarningMessage => AppStrings.LibrarySteamWarningMessage;
    public bool HasGames => Games.Count > 0;
    public string GameCountText => AppStrings.Count(Games.Count, null, AppStrings.GameCountOne, AppStrings.GameCountMany);
    public int DetectedCount => Games.Count(game => game.IsInstallationDetected);
    public int InstalledModCount => Games.Sum(game => game.InstalledModCount);
    public int UpdateCount => Games.Sum(game => game.UpdateCount);

    public string DetectedLabel =>
        DetectedCount == 1 ? AppStrings.LibraryDetectedLabelOne : AppStrings.LibraryDetectedLabel;

    /// <summary>False when any game's ownership records cannot be read: the total would understate, so no number is shown.</summary>
    public bool IsInstalledModCountKnown => Games.All(game => !game.Mods.AreRecordsUnavailable);

    public string InstalledModsLabel =>
        !IsInstalledModCountKnown ? AppStrings.LibraryInstalledModsUnknown
        : InstalledModCount == 1 ? AppStrings.LibraryInstalledModsLabelOne : AppStrings.LibraryInstalledModsLabel;

    /// <summary>False while installed mods cannot be compared with a catalog; the summary then says so instead of a count.</summary>
    public bool IsUpdateCountKnown => Games.All(game => game.Mods.IsUpdateCountKnown);

    public string UpdatesLabel
    {
        get
        {
            if (IsUpdateCountKnown)
            {
                return UpdateCount == 1 ? AppStrings.LibraryUpdatesLabelOne : AppStrings.LibraryUpdatesLabel;
            }

            return Games.Any(game => game.Mods.IsCheckingUpdates)
                ? AppStrings.LibraryUpdatesChecking
                : AppStrings.LibraryUpdatesUnknown;
        }
    }

    private void OnGameInstallationChanged(object? sender, EventArgs args)
    {
        OnPropertyChanged(nameof(DetectedCount));
        OnPropertyChanged(nameof(DetectedLabel));
    }

    private void OnGameModsChanged(object? sender, EventArgs args)
    {
        OnPropertyChanged(nameof(InstalledModCount));
        OnPropertyChanged(nameof(IsInstalledModCountKnown));
        OnPropertyChanged(nameof(InstalledModsLabel));
        OnPropertyChanged(nameof(UpdateCount));
        OnPropertyChanged(nameof(IsUpdateCountKnown));
        OnPropertyChanged(nameof(UpdatesLabel));
    }
}

public sealed class InstalledModsScreenViewModel : PageScreenViewModel
{
    /// <param name="removeAll">
    /// The "remove all mods" action, or null when this run has no installation service; the
    /// action is then shown disabled with its reason.
    /// </param>
    public InstalledModsScreenViewModel(
        NavigationPage page,
        IReadOnlyList<GameViewModel> games,
        RemoveAllModsViewModel? removeAll = null) : base(page)
    {
        ArgumentNullException.ThrowIfNull(games);
        Games = games;
        RemoveAll = removeAll ?? RemoveAllModsViewModel.Unavailable();
        foreach (var game in Games)
        {
            game.ModsChanged += OnGameModsChanged;
        }
    }

    public IReadOnlyList<GameViewModel> Games { get; }

    /// <summary>Restores every managed game to its original files, after confirmation.</summary>
    public RemoveAllModsViewModel RemoveAll { get; }
    public int InstalledModCount => Games.Sum(game => game.InstalledModCount);
    public bool HasInstalledMods => InstalledModCount > 0;

    /// <summary>True when the installed mods shown come from a development file, not from real installations.</summary>
    public bool IsDevelopmentPreview => Games.Any(game => game.Mods.IsDevelopmentPreview);

    public string DevelopmentPreviewTitle => AppStrings.DevelopmentPreviewTitle;
    public string DevelopmentPreviewMessage => AppStrings.DevelopmentPreviewMessage;
    public string SingleProfileNote => AppStrings.SingleProfileNote;

    /// <summary>The one-set-of-mods note, only where a game with mods has no profiles.</summary>
    public bool ShowSingleProfileNote => Games.Any(game => game.Mods.ShowSingleProfileNote);

    private void OnGameModsChanged(object? sender, EventArgs args)
    {
        OnPropertyChanged(nameof(InstalledModCount));
        OnPropertyChanged(nameof(HasInstalledMods));
        OnPropertyChanged(nameof(ShowSingleProfileNote));
        OnPropertyChanged(nameof(IsDevelopmentPreview));
    }
}

public sealed class SettingsScreenViewModel : PageScreenViewModel
{
    private readonly ILoggingStatus _loggingStatus;
    private readonly ICrashReportStatus? _crashReports;
    private readonly IDiagnosticsExporter? _diagnosticsExporter;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private bool _isExportingDiagnostics;
    private string? _exportResultTitle;
    private string _exportResultMessage = string.Empty;
    private StatusTone _exportResultTone = StatusTone.Neutral;

    /// <param name="diagnosticsExporter">The local diagnostics export, or null when this run has none.</param>
    public SettingsScreenViewModel(
        NavigationPage page,
        ILoggingStatus loggingStatus,
        ICrashReportStatus? crashReports = null,
        IDiagnosticsExporter? diagnosticsExporter = null,
        ILogger? logger = null,
        TimeProvider? time = null) : base(page)
    {
        ArgumentNullException.ThrowIfNull(loggingStatus);
        _loggingStatus = loggingStatus;
        _crashReports = crashReports;
        _diagnosticsExporter = diagnosticsExporter;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>True when a bundle can be exported now; false without an exporter or while one is being written.</summary>
    public bool CanExportDiagnostics => _diagnosticsExporter is not null && !_isExportingDiagnostics;

    public bool IsExportingDiagnostics => _isExportingDiagnostics;

    /// <summary>What the export does, or why it is unavailable. Used as tooltip and automation help text.</summary>
    public string ExportDiagnosticsHelp => _diagnosticsExporter is null
        ? AppStrings.SettingsExportUnavailable
        : AppStrings.SettingsExportDiagnosticsDescription;

    public string ExportDiagnosticsButtonText => _isExportingDiagnostics
        ? AppStrings.SettingsExportBusy
        : AppStrings.SettingsExportButton;

    public bool HasExportResult => _exportResultTitle is not null;
    public string ExportResultTitle => _exportResultTitle ?? string.Empty;
    public string ExportResultMessage => _exportResultMessage;
    public StatusTone ExportResultTone => _exportResultTone;

    /// <summary>The file name offered in the save dialog. It contains the local time only.</summary>
    public string SuggestedDiagnosticsFileName => string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"cryostation-diagnostics-{_time.GetLocalNow():yyyyMMdd-HHmmss}.zip");

    /// <summary>
    /// Writes the bundle to the file the user chose in the save dialog.
    /// </summary>
    /// <param name="overwriteConfirmed">True only when the save dialog asked before replacing an existing file.</param>
    public async Task ExportDiagnosticsAsync(string destinationPath, bool overwriteConfirmed)
    {
        ArgumentNullException.ThrowIfNull(destinationPath);
        if (!CanExportDiagnostics || _diagnosticsExporter is null)
        {
            return;
        }

        _isExportingDiagnostics = true;
        _exportResultTitle = null;
        NotifyExportChanged();
        DiagnosticsExportResult result;
        try
        {
            result = await _diagnosticsExporter.ExportAsync(destinationPath, overwriteConfirmed, CancellationToken.None);
        }
#pragma warning disable CA1031 // The export is reported as failed; the exporter leaves no partial file.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Diagnostics export failed unexpectedly with {ExceptionType}", exception.GetType().FullName);
            result = new DiagnosticsExportResult(DiagnosticsExportOutcome.Failed);
        }

        // The chosen path is the user's and is never logged.
        _logger.LogInformation(
            "Diagnostics export finished with {Outcome}: {IncludedFiles} files included, {OmittedFiles} omitted",
            result.Outcome,
            result.IncludedFileCount,
            result.OmittedFileCount);
        _isExportingDiagnostics = false;
        if (result.Outcome == DiagnosticsExportOutcome.Exported)
        {
            var fileName = Path.GetFileName(destinationPath);
            var included = AppStrings.Count(
                result.IncludedFileCount,
                AppStrings.DiagnosticsFileCountZero,
                AppStrings.DiagnosticsFileCountOne,
                AppStrings.DiagnosticsFileCountMany);
            _exportResultTitle = AppStrings.SettingsExportSucceededTitle;
            _exportResultMessage = result.OmittedFileCount == 0
                ? AppStrings.Format(AppStrings.SettingsExportSucceeded, fileName, included)
                : AppStrings.Format(
                    AppStrings.SettingsExportSucceededOmitted,
                    fileName,
                    included,
                    AppStrings.Count(
                        result.OmittedFileCount, null, AppStrings.DiagnosticsOmittedCountOne, AppStrings.DiagnosticsOmittedCountMany));
            _exportResultTone = result.OmittedFileCount == 0 ? StatusTone.Success : StatusTone.Warning;
        }
        else
        {
            _exportResultTitle = AppStrings.SettingsExportFailedTitle;
            _exportResultMessage = result.Outcome switch
            {
                DiagnosticsExportOutcome.DestinationExists => AppStrings.SettingsExportExists,
                DiagnosticsExportOutcome.DestinationUnavailable => AppStrings.SettingsExportDestinationUnavailable,
                _ => AppStrings.SettingsExportFailed
            };
            _exportResultTone = result.Outcome == DiagnosticsExportOutcome.DestinationExists
                ? StatusTone.Warning
                : StatusTone.Danger;
        }

        NotifyExportChanged();
    }

    /// <summary>Shows that the save dialog itself failed; nothing was written.</summary>
    public void ShowDiagnosticsPickerError(string message)
    {
        ArgumentException.ThrowIfNullOrEmpty(message);
        _exportResultTitle = AppStrings.SettingsExportFailedTitle;
        _exportResultMessage = message;
        _exportResultTone = StatusTone.Danger;
        NotifyExportChanged();
    }

    private void NotifyExportChanged()
    {
        OnPropertyChanged(nameof(CanExportDiagnostics));
        OnPropertyChanged(nameof(IsExportingDiagnostics));
        OnPropertyChanged(nameof(ExportDiagnosticsButtonText));
        OnPropertyChanged(nameof(HasExportResult));
        OnPropertyChanged(nameof(ExportResultTitle));
        OnPropertyChanged(nameof(ExportResultMessage));
        OnPropertyChanged(nameof(ExportResultTone));
    }

    public bool IsLoggingUnavailable => _loggingStatus.IsUnavailable;
    public string LoggingStatusText => IsLoggingUnavailable ? AppStrings.SettingsLoggingUnavailable : AppStrings.SettingsLoggingActive;
    public StatusTone LoggingTone => IsLoggingUnavailable ? StatusTone.Warning : StatusTone.Success;
    public string CrashReportStatusText => _crashReports is null
        ? AppStrings.SettingsCrashReportsNotConfigured
        : _crashReports.IsUnavailable ? AppStrings.SettingsLoggingUnavailable : AppStrings.SettingsCrashReportsLocal;
    public string CrashReportDescription => _crashReports?.IsUnavailable == true
        ? AppStrings.SettingsCrashReportsUnavailable
        : AppStrings.SettingsCrashReportsDescription;
    public StatusTone CrashReportTone => _crashReports is null
        ? StatusTone.Neutral
        : _crashReports.IsUnavailable ? StatusTone.Warning : StatusTone.Success;

    internal void RefreshCrashReportStatus()
    {
        OnPropertyChanged(nameof(CrashReportStatusText));
        OnPropertyChanged(nameof(CrashReportDescription));
        OnPropertyChanged(nameof(CrashReportTone));
    }

    internal void RefreshLoggingStatus()
    {
        OnPropertyChanged(nameof(IsLoggingUnavailable));
        OnPropertyChanged(nameof(LoggingStatusText));
        OnPropertyChanged(nameof(LoggingTone));
    }
}

/// <summary>The detail view of one game, opened from the library, the sidebar or the installed mods list.</summary>
public sealed class GameOverviewViewModel : ScreenViewModel
{
    public GameOverviewViewModel(
        GameViewModel game,
        ICommand backCommand,
        ICommand browseModsCommand,
        IBepInExLoaderService? loaderService = null,
        ILogger? logger = null,
        GameChangeGate? gate = null,
        IInstallationVerificationService? verification = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(backCommand);
        ArgumentNullException.ThrowIfNull(browseModsCommand);
        Game = game;
        BackCommand = backCommand;
        BrowseModsCommand = browseModsCommand;
        BepInExLoader = new BepInExLoaderViewModel(
            game,
            loaderService,
            logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            gate,
            verification);
    }

    public GameViewModel Game { get; }
    public ICommand BackCommand { get; }
    public ICommand BrowseModsCommand { get; }
    public BepInExLoaderViewModel BepInExLoader { get; }
}
