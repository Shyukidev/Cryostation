using System.Windows.Input;
using Launcher.App.Resources;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.ViewModels;

/// <summary>One installed mod on a game's page, with its status against the loaded catalog.</summary>
public sealed class InstalledModRowViewModel : ObservableObject
{
    private readonly InstalledModInfo _info;
    private readonly InstalledModAssessment? _assessment;
    private readonly Func<InstalledModInfo, Task<InstallationResult>>? _uninstall;
    private bool _canUninstall;
    private string _uninstallHelp;
    private bool _isConfirmingUninstall;
    private bool _isUninstallBusy;
    private string? _uninstallResult;
    private StatusTone _uninstallResultTone;

    /// <param name="assessment">Null while the catalog is not available, so only what is installed is known.</param>
    internal InstalledModRowViewModel(
        InstalledModInfo info,
        InstalledModAssessment? assessment,
        Action<string> openMod,
        Func<InstalledModInfo, Task<InstallationResult>>? uninstall,
        bool canUninstall,
        string uninstallHelp,
        ModIntegrityViewModel? integrity = null)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(openMod);
        ArgumentNullException.ThrowIfNull(uninstallHelp);
        _info = info;
        Integrity = integrity ?? ModIntegrityViewModel.Unavailable(info.GameId, info.GameId);
        VerifyCommand = new RelayCommand(() => _ = Integrity.VerifyAsync(_info, Title));
        _assessment = assessment;
        _uninstall = uninstall;
        _canUninstall = canUninstall && uninstall is not null;
        _uninstallHelp = uninstallHelp;
        DetailsCommand = new RelayCommand(() =>
        {
            if (CanOpenDetails)
            {
                openMod(_info.ModId);
            }
        });
        RequestUninstallCommand = new RelayCommand(() =>
        {
            if (CanUninstall)
            {
                _isConfirmingUninstall = true;
                _uninstallResult = null;
                NotifyUninstallStateChanged();
            }
        });
        ConfirmUninstallCommand = new RelayCommand(() => _ = UninstallAsync());
        CancelUninstallCommand = new RelayCommand(() =>
        {
            _isConfirmingUninstall = false;
            NotifyUninstallStateChanged();
        });
    }

    public string ModId => _info.ModId;
    public string Title => _assessment?.Mod?.DisplayName ?? _info.ModId;
    public string VersionText => AppStrings.Format(AppStrings.ModVersion, _info.Version.ToString());
    public bool IsUpdateAvailable => _assessment?.Update.IsUpdateAvailable == true;

    /// <summary>The comparison with the catalog, when the catalog has been loaded.</summary>
    public bool HasStatus => _assessment is not null;

    public string StatusText => ModTexts.UpdateStatusText(_assessment?.Update.State ?? ModUpdateState.ReleaseUnknown);
    public StatusTone StatusTone => ModTexts.UpdateStatusTone(_assessment?.Update.State ?? ModUpdateState.ReleaseUnknown);

    public string VersionChangeText => _assessment is { Update: { IsUpdateAvailable: true, AvailableVersion: { } available } }
        ? AppStrings.Format(AppStrings.ModVersionChange, _info.Version.ToString(), available.ToString())
        : string.Empty;

    /// <summary>Details come from the catalog, so they are available only for a mod the loaded catalog lists.</summary>
    public bool CanOpenDetails => _assessment?.Mod is not null;

    public string DetailsName => AppStrings.Format(AppStrings.ModDetailsName, Title);
    public ICommand DetailsCommand { get; }

    /// <summary>
    /// The game's file check. The row only starts it; whether it may start, and its result, are
    /// the game's state, which outlives this row.
    /// </summary>
    public ModIntegrityViewModel Integrity { get; }

    /// <summary>Compares this mod's files with the ownership records. Changes nothing.</summary>
    public ICommand VerifyCommand { get; }
    public string VerifyName => AppStrings.Format(AppStrings.ModVerifyFilesName, Title);
    public bool CanUninstall => _canUninstall && !_isUninstallBusy;
    public string UninstallHelp => CanUninstall ? AppStrings.ModUninstallHelp : _uninstallHelp;
    public bool IsConfirmingUninstall => _isConfirmingUninstall;
    public bool IsUninstallBusy => _isUninstallBusy;
    public bool ShowUninstallConfirmation => _isConfirmingUninstall && !_isUninstallBusy;
    public bool HasUninstallResult => _uninstallResult is not null;
    public string UninstallResult => _uninstallResult ?? string.Empty;
    public StatusTone UninstallResultTone => _uninstallResultTone;
    public string UninstallConfirmationText => AppStrings.ModUninstallConfirmation;
    public ICommand RequestUninstallCommand { get; }
    public ICommand ConfirmUninstallCommand { get; }
    public ICommand CancelUninstallCommand { get; }

    internal void RefreshUninstallAvailability(bool canUninstall, string help)
    {
        _canUninstall = canUninstall && _uninstall is not null;
        _uninstallHelp = help;
        if (!_canUninstall && !_isUninstallBusy)
        {
            // A confirmation that can no longer be acted on is withdrawn, not left inert.
            _isConfirmingUninstall = false;
        }

        NotifyUninstallStateChanged();
    }

    private async Task UninstallAsync()
    {
        if (!CanUninstall || !_isConfirmingUninstall || _uninstall is null)
        {
            return;
        }

        _isUninstallBusy = true;
        NotifyUninstallStateChanged();
        try
        {
            var result = await _uninstall(_info);
            _uninstallResult = InstallationResultTexts.Message(result);
            _uninstallResultTone = InstallationResultTexts.Tone(result.Outcome);
        }
        finally
        {
            _isUninstallBusy = false;
            _isConfirmingUninstall = false;
            NotifyUninstallStateChanged();
        }
    }

    private void NotifyUninstallStateChanged()
    {
        OnPropertyChanged(nameof(CanUninstall));
        OnPropertyChanged(nameof(UninstallHelp));
        OnPropertyChanged(nameof(IsConfirmingUninstall));
        OnPropertyChanged(nameof(IsUninstallBusy));
        OnPropertyChanged(nameof(ShowUninstallConfirmation));
        OnPropertyChanged(nameof(HasUninstallResult));
        OnPropertyChanged(nameof(UninstallResult));
        OnPropertyChanged(nameof(UninstallResultTone));
    }
}

/// <summary>
/// The installed mods, updates and update check of one game, derived from the shared
/// <see cref="ModStatusModel"/>. It presents ownership records and exposes only the
/// confirmed, ownership-safe Uninstall action supplied by the App composition.
/// </summary>
public sealed class GameModsViewModel : ObservableObject
{
    private static readonly string[] ChangingProperties =
    [
        nameof(InstalledMods), nameof(Updates), nameof(UpdateCount), nameof(HasUpdates), nameof(UpdatesText),
        nameof(IsUpdateCountKnown), nameof(IsCheckingUpdates), nameof(ShowUpdatesStatus), nameof(UpdatesStatusText), nameof(Warnings), nameof(HasWarnings),
        nameof(CanCheckForUpdates), nameof(CheckForUpdatesHelp), nameof(InstallationActionsHelp), nameof(ShowInstallationActionsHelp),
        nameof(AreRecordsUnavailable), nameof(ShowNoInstalledMods), nameof(ShowRecordsUnavailable), nameof(ShowNoUpdates)
    ];

    private readonly string _gameId;
    private readonly string _gameTitle;
    private readonly ModStatusModel _status;
    private readonly Action<string> _openMod;
    private readonly Func<InstalledModInfo, Task<InstallationResult>>? _uninstall;
    private readonly Func<bool>? _canUninstallForGame;
    private readonly Func<string>? _uninstallUnavailableReason;
    private readonly Func<string?>? _changeBlockedReason;
    private IReadOnlyList<InstalledModRowViewModel> _installedMods = [];
    private IReadOnlyList<InstalledModRowViewModel> _updates = [];
    private IReadOnlyList<string> _warnings = [];

    public GameModsViewModel(
        string gameId,
        string gameTitle,
        ModStatusModel status,
        Action<string> openMod,
        Action checkForUpdates,
        Func<InstalledModInfo, Task<InstallationResult>>? uninstall = null,
        Func<bool>? canUninstallForGame = null,
        Func<string>? uninstallUnavailableReason = null,
        ModIntegrityViewModel? integrity = null,
        Func<string?>? changeBlockedReason = null,
        GameProfilesViewModel? profiles = null,
        InstallationRecoveryViewModel? recovery = null)
    {
        _changeBlockedReason = changeBlockedReason;
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        ArgumentException.ThrowIfNullOrEmpty(gameTitle);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(openMod);
        ArgumentNullException.ThrowIfNull(checkForUpdates);
        _gameId = gameId;
        _gameTitle = gameTitle;
        _status = status;
        _openMod = openMod;
        _uninstall = uninstall;
        _canUninstallForGame = canUninstallForGame;
        _uninstallUnavailableReason = uninstallUnavailableReason;
        Integrity = integrity ?? ModIntegrityViewModel.Unavailable(gameId, gameTitle);
        Profiles = profiles ?? GameProfilesViewModel.Unavailable(gameId, gameTitle);
        Recovery = recovery ?? InstallationRecoveryViewModel.Unavailable(gameId, gameTitle);
        // A result that tells the user to use "Recover now" brings its banner into view once it is shown.
        Integrity.RecoveryPointedTo += (_, _) => Recovery.RequestAttention();
        Profiles.RecoveryPointedTo += (_, _) => Recovery.RequestAttention();
        CheckForUpdatesCommand = new RelayCommand(() =>
        {
            if (CanCheckForUpdates)
            {
                checkForUpdates();
            }
        });
        Rebuild();
        _status.Changed += (_, _) =>
        {
            Rebuild();
            foreach (var property in ChangingProperties)
            {
                OnPropertyChanged(property);
            }

            Integrity.Refresh();
            Recovery.Refresh();
            Profiles.OnInstalledStateChanged();
            OnPropertyChanged(nameof(ShowSingleProfileNote));
            SummaryChanged?.Invoke(this, EventArgs.Empty);
        };
        _status.CheckAvailabilityChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CanCheckForUpdates));
            OnPropertyChanged(nameof(CheckForUpdatesHelp));
        };
    }

    /// <summary>A game with no installed mods and no way to check for updates.</summary>
    internal static GameModsViewModel None(string gameId, string gameTitle) =>
        new(
            gameId,
            gameTitle,
            new ModStatusModel(null, new ModAssessor(new UnverifiableRequiredGameDetector()), NullLogger.Instance),
            _ => { },
            () => { });

    /// <summary>Raised when the installed or update counts, or the update status text, may have changed.</summary>
    public event EventHandler? SummaryChanged;

    /// <summary>"Verify files" and "Repair" for this game's installed mods; one mod at a time.</summary>
    public ModIntegrityViewModel Integrity { get; }

    /// <summary>Named profiles of this game (ADR 0011); hidden when this run has no profile service.</summary>
    public GameProfilesViewModel Profiles { get; }

    /// <summary>"An interrupted change is recorded" with "Recover now" (ADR 0013, O7).</summary>
    public InstallationRecoveryViewModel Recovery { get; }

    public IReadOnlyList<InstalledModRowViewModel> InstalledMods => _installedMods;
    public IReadOnlyList<InstalledModRowViewModel> Updates => _updates;
    public int InstalledCount => _installedMods.Count;
    public int UpdateCount => _updates.Count;
    public bool HasInstalledMods => InstalledCount > 0;
    public bool HasUpdates => UpdateCount > 0;

    /// <summary>
    /// True when the ownership records could not be read: the installed mods are unknown, which
    /// must never be shown as "no mods installed".
    /// </summary>
    public bool AreRecordsUnavailable => !_status.Installed.IsAvailable;

    /// <summary>The empty state "No mods installed" is shown only when the records were read and list none.</summary>
    public bool ShowNoInstalledMods => !HasInstalledMods && !AreRecordsUnavailable;

    /// <summary>The records-unavailable state replaces the empty state when nothing could be listed.</summary>
    public bool ShowRecordsUnavailable => !HasInstalledMods && AreRecordsUnavailable;

    /// <summary>"Nothing to update" is shown only when the records were read and list no mods.</summary>
    public bool ShowNoUpdates => !HasInstalledMods && !AreRecordsUnavailable;

    /// <summary>
    /// False while installed mods cannot be compared with a catalog, or while the ownership records
    /// cannot be read, so the update count would be a guess.
    /// </summary>
    public bool IsUpdateCountKnown => !AreRecordsUnavailable && (!HasInstalledMods || _status.State == ModStatusState.Ready);

    public bool IsCheckingUpdates => HasInstalledMods && _status.State == ModStatusState.Checking;

    /// <summary>The update count, or an honest "unknown" while installed mods cannot be compared with a catalog.</summary>
    public string UpdatesText => IsUpdateCountKnown
        ? AppStrings.Count(UpdateCount, AppStrings.UpdateCountZero, AppStrings.UpdateCountOne, AppStrings.UpdateCountMany)
        : IsCheckingUpdates ? AppStrings.UpdatesChecking : AppStrings.UpdatesUnknown;

    /// <summary>True when the Updates panel explains the update state instead of listing updates.</summary>
    public bool ShowUpdatesStatus => HasInstalledMods && !HasUpdates;

    public string UpdatesStatusText => _status.State switch
    {
        ModStatusState.Checking => AppStrings.GameUpdatesChecking,
        ModStatusState.Unavailable => AppStrings.GameUpdatesUnavailable,
        _ => AppStrings.GameUpdatesNone
    };

    /// <summary>Installed mods whose required games are missing or cannot be checked.</summary>
    public IReadOnlyList<string> Warnings => _warnings;

    public bool HasWarnings => _warnings.Count > 0;

    /// <summary>True when the installed mods come from a development file, not from real installations.</summary>
    public bool IsDevelopmentPreview => HasInstalledMods && _status.IsDevelopmentPreview;

    /// <summary>
    /// Each game has one active set of installed mods where profiles are not available, which is
    /// only worth saying when mods exist.
    /// </summary>
    public bool ShowSingleProfileNote => HasInstalledMods && Profiles.ShowSingleProfileNote;

    public bool CanCheckForUpdates => HasInstalledMods && _status.CanCheckForUpdates;

    public string InstallationActionsHelp => !_status.Installed.IsAvailable
        ? AppStrings.InstallationRecordsUnavailable
        : _status.IsDevelopmentPreview
            ? AppStrings.InstallationPreviewReadOnly
            : _uninstall is null
                ? AppStrings.InstallationActionsUnavailable
                : _canUninstallForGame?.Invoke() == false
                    ? _uninstallUnavailableReason?.Invoke() ?? AppStrings.InstallationGameUnavailable
                    : string.Empty;

    public bool ShowInstallationActionsHelp => HasInstalledMods && !string.IsNullOrEmpty(InstallationActionsHelp);

    public string CheckForUpdatesHelp =>
        !HasInstalledMods ? AppStrings.CheckForUpdatesUnavailable
        : _changeBlockedReason?.Invoke() is { } blocked ? blocked
        : _status.CanCheckForUpdates ? AppStrings.Format(AppStrings.CheckForUpdatesHelp, _gameTitle)
        : AppStrings.CheckForUpdatesNeedsCatalog;

    public ICommand CheckForUpdatesCommand { get; }

    private void Rebuild()
    {
        var assessment = _status.Assessment;
        var canUninstall = _uninstall is not null
            && _status.CanUseOwnershipStore
            && (_canUninstallForGame?.Invoke() ?? true);
        var uninstallHelp = InstallationActionsHelp;
        var rows = new List<InstalledModRowViewModel>();
        foreach (var info in _status.Installed.ForGame(_gameId))
        {
            var assessed = assessment?.Installed.FirstOrDefault(entry => entry.Installed == info);
            rows.Add(new InstalledModRowViewModel(info, assessed, _openMod, _uninstall, canUninstall, uninstallHelp, Integrity));
        }

        _installedMods = rows;
        _updates = rows.Where(row => row.IsUpdateAvailable).ToList();
        _warnings = assessment is null
            ? []
            : assessment.Installed
                .Where(entry => string.Equals(entry.Installed.GameId, _gameId, StringComparison.Ordinal))
                .SelectMany(entry => entry.UnmetRequiredGames.Select(status => PrerequisiteWarning(entry, status)))
                .ToList();
    }

    internal void RefreshInstallationAvailability()
    {
        var canUninstall = _uninstall is not null
            && _status.CanUseOwnershipStore
            && (_canUninstallForGame?.Invoke() ?? true);
        var help = InstallationActionsHelp;
        foreach (var row in _installedMods)
        {
            row.RefreshUninstallAvailability(canUninstall, help);
        }

        Integrity.Refresh();
        Recovery.Refresh();
        Profiles.Refresh();
        OnPropertyChanged(nameof(InstallationActionsHelp));
        OnPropertyChanged(nameof(ShowInstallationActionsHelp));
    }

    private static string PrerequisiteWarning(InstalledModAssessment entry, RequiredGameStatus status)
    {
        var format = status.State == RequiredGameState.Missing
            ? AppStrings.InstalledPrerequisiteMissing
            : AppStrings.InstalledPrerequisiteUnverifiable;
        return AppStrings.Format(
            format,
            entry.Mod?.DisplayName ?? entry.Installed.ModId,
            ModTexts.RequiredGameName(status));
    }
}
