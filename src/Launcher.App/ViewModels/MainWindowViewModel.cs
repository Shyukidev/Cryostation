using System.Windows.Input;
using Avalonia.Threading;
using Launcher.App.Library;
using Launcher.App.Resources;
using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Core.Installations;
using Launcher.Core.Launching;
using Launcher.Core.Mods;
using Launcher.Core.Profiles;
using Launcher.Infrastructure.Logging;
using Launcher.Infrastructure.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Launcher.App.ViewModels;

public sealed class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly ILogger<MainWindowViewModel> _logger;
    private readonly ILoggingStatus _loggingStatus;
    private readonly ICrashReportStatus? _crashReports;
    private readonly Dictionary<string, PageScreenViewModel> _screens;
    private readonly SettingsScreenViewModel _settings;
    private readonly BrowseModsScreenViewModel _browse;
    private readonly DownloadsScreenViewModel _downloads;
    private readonly ModStatusModel _status;
    private readonly IModInstallationService? _installation;
    private readonly IBepInExLoaderService? _loaderService;
    private readonly IInstallationVerificationService? _verification;
    private readonly GameChangeGate _gate = new();
    private NavigationPage? _selectedPage;
    private GameViewModel? _selectedGame;
    private GameOverviewViewModel? _overview;
    private ModDetailsViewModel? _modDetails;

    /// <param name="catalog">The configured catalog, or null when this run has no catalog source.</param>
    /// <param name="downloads">The download queue, or null when this run has no catalog source.</param>
    /// <param name="launcher">The game launch service, or null when this run cannot launch games.</param>
    /// <param name="assessor">
    /// Decides what may be downloaded. When null, no required game can be verified, so every mod is blocked.
    /// </param>
    /// <param name="installedMods">The installed mods to show, or null when none are tracked.</param>
    /// <param name="modRemoval">Restores every managed game, or null when this run cannot change game files.</param>
    /// <param name="diagnosticsExporter">The local diagnostics export, or null when this run has none.</param>
    /// <param name="verification">Compares installed files with the ownership records, or null when this run has no records.</param>
    /// <param name="modRepair">Repairs a mod through the existing uninstall and install, or null when this run cannot change game files.</param>
    /// <param name="profiles">Named profiles (ADR 0011), or null when this run has no installation records.</param>
    /// <param name="profileSwitch">Switches a game to a profile through the existing uninstall and install, or null.</param>
    /// <param name="repairRecords">The notes repairs keep while they run (UML-F5a), or null when this run keeps none.</param>
    public MainWindowViewModel(
        ILogger<MainWindowViewModel> logger,
        ILoggingStatus loggingStatus,
        IGameLibrarySource librarySource,
        ICatalogService? catalog = null,
        IDownloadQueue? downloads = null,
        IGameLaunchService? launcher = null,
        ModAssessor? assessor = null,
        IInstalledModsSource? installedMods = null,
        IModInstallationService? installation = null,
        IBepInExLoaderService? loaderService = null,
        ICrashReportStatus? crashReports = null,
        IManagedModRemovalService? modRemoval = null,
        IDiagnosticsExporter? diagnosticsExporter = null,
        IInstallationVerificationService? verification = null,
        IModRepairService? modRepair = null,
        IModProfileService? profiles = null,
        IProfileSwitchService? profileSwitch = null,
        IRepairRecordStore? repairRecords = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(loggingStatus);
        ArgumentNullException.ThrowIfNull(librarySource);
        _logger = logger;
        _loggingStatus = loggingStatus;
        _crashReports = crashReports;
        _installation = installation;
        _loaderService = loaderService;
        _verification = verification;
        _status = new ModStatusModel(
            installedMods,
            assessor ?? new ModAssessor(new UnverifiableRequiredGameDetector()),
            logger);
        Pages = Array.AsReadOnly(
        [
            new NavigationPage("library", AppStrings.Library, AppStrings.LibraryHeading,
                AppStrings.LibraryDescription, AppStrings.LibraryNextStep),
            new NavigationPage("browse", AppStrings.Browse, AppStrings.BrowseHeading,
                AppStrings.BrowseDescription, AppStrings.BrowseNextStep),
            new NavigationPage("downloads", AppStrings.Downloads, AppStrings.DownloadsHeading,
                AppStrings.DownloadsDescription, AppStrings.DownloadsNextStep),
            new NavigationPage("installed", AppStrings.Installed, AppStrings.InstalledHeading,
                AppStrings.InstalledDescription, AppStrings.InstalledNextStep),
            new NavigationPage("settings", AppStrings.Settings, AppStrings.SettingsHeading,
                AppStrings.SettingsDescription, AppStrings.SettingsNextStep)
        ]);
        if (profiles is not null && profileSwitch is not null)
        {
            // Decision D10: a switch that another launcher window runs blocks that game's actions
            // and Launch here too. Set before the games are built, so their first state sees it.
            _gate.ProbedGameIds = librarySource.GetGames().Select(game => game.Id).Where(profileSwitch.SupportsGame).ToList();
            _gate.OtherWindowSwitchProbe = profiles.IsSwitchRunningElsewhere;
        }

        if (repairRecords is not null)
        {
            // A repair in another window holds its note; Launch of that game waits for it (ADR 0012).
            _gate.OtherWindowRepairProbe = repairRecords.IsRunningElsewhere;
        }

        var games = new List<GameViewModel>();
        foreach (var libraryGame in librarySource.GetGames())
        {
            GameViewModel? gameViewModel = null;
            var mods = new GameModsViewModel(
                libraryGame.Id,
                libraryGame.Title,
                _status,
                modId => OpenInstalledMod(libraryGame.Id, modId),
                CheckForUpdates,
                _installation is null ? null : UninstallInstalledModAsync,
                () => CanUninstallForGame(libraryGame.Id, gameViewModel),
                () => GetUninstallUnavailableReason(libraryGame.Id, gameViewModel),
                new ModIntegrityViewModel(
                    libraryGame.Id,
                    libraryGame.Title,
                    () => gameViewModel?.InstallationRootPath,
                    verification,
                    modRepair,
                    () => gameViewModel?.CanInstallMods == true && _status.CanUseOwnershipStore,
                    () => GetRecordsUnavailableReason(gameViewModel),
                    _gate,
                    logger,
                    repairRecords,
                    () => gameViewModel?.Launch is { } launch
                        && (launch.IsStarting || launch.RunState is GameRunState.Running or GameRunState.Starting)),
                () => _gate.CurrentBlockedReason,
                profiles is null || profileSwitch is null
                    ? null
                    : new GameProfilesViewModel(
                        libraryGame.Id,
                        libraryGame.Title,
                        profiles,
                        profileSwitch,
                        () => gameViewModel?.InstallationRootPath,
                        () => gameViewModel?.CanInstallMods == true && _status.CanUseOwnershipStore,
                        () => GetRecordsUnavailableReason(gameViewModel),
                        () => gameViewModel?.Launch is { } launch
                            && (launch.IsStarting || launch.RunState is GameRunState.Running or GameRunState.Starting),
                        modId => SignedCatalogTitle(catalog, modId),
                        _gate,
                        logger),
                new InstallationRecoveryViewModel(
                    libraryGame.Id,
                    libraryGame.Title,
                    () => gameViewModel?.InstallationRootPath,
                    _installation,
                    () => gameViewModel?.CanInstallMods == true && _status.CanUseOwnershipStore,
                    () => GetRecordsUnavailableReason(gameViewModel),
                    _gate,
                    () => gameViewModel?.Launch is { } launch
                        && (launch.IsStarting || launch.RunState is GameRunState.Running or GameRunState.Starting),
                    logger));
            gameViewModel = new GameViewModel(
                libraryGame,
                Open,
                librarySource,
                launcher,
                logger,
                mods);
            mods.RefreshInstallationAvailability();
            var gameId = libraryGame.Id;
            gameViewModel.RegistrationBlockedReason = () => _gate.CurrentBlockedReasonFor(gameId);
            // View-model state only: launching itself knows nothing of profiles or repairs (ADR 0011,
            // ADR 0012). A switch or a repair of this game, "Remove all mods", any other operation of
            // this window on this game (ADR 0013, item 32), or a switch of this game in another window
            // disables Launch for this game, whichever launch method is set.
            // An interrupted change that is recorded for the game also waits for "Recover now" (ADR 0013, O7).
            var recovery = mods.Recovery;
            gameViewModel.Launch.LaunchBlockedReason = () => _gate.LaunchBlockReason(gameId)
                ?? (_gate.IsSwitchRunningElsewhere(gameId) ? AppStrings.ProfileSwitchLaunchBlockedElsewhere
                    : _gate.IsRepairRunningElsewhere(gameId) ? AppStrings.RepairLaunchBlockedElsewhere
                    : recovery.LaunchBlockReason);
            var launchViewModel = gameViewModel.Launch;
            recovery.RecordedChanged += (_, _) => launchViewModel.RefreshLaunchAvailability();
            // Read once more immediately before the game is started (fail closed): another launcher
            // window may have recorded a change since the overview read the state. The check goes
            // through the Core installation contract in this view model; launching never sees it.
            launchViewModel.LaunchPrecheck = recovery.CheckBeforeLaunchAsync;
            // A repair is not offered while the game starts or runs; the offer follows its status.
            var integrity = mods.Integrity;
            gameViewModel.Launch.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName is nameof(GameLaunchViewModel.RunState) or nameof(GameLaunchViewModel.IsStarting))
                {
                    integrity.Refresh();
                    recovery.Refresh();
                }
            };
            games.Add(gameViewModel);
        }

        Games = Array.AsReadOnly(games.ToArray());
        _settings = new SettingsScreenViewModel(Pages[4], loggingStatus, crashReports, diagnosticsExporter, logger);
        var removeAll = new RemoveAllModsViewModel(
            modRemoval,
            _status,
            gameId => Games.FirstOrDefault(game => string.Equals(game.Id, gameId, StringComparison.Ordinal))?.Title ?? gameId,
            logger,
            _gate);
        _gate.Changed += OnGameChangeGateChanged;
        // Launch of a game waits while this window runs any operation on that game (ADR 0013, item 32).
        _gate.GameOperationGamesChanged += (_, _) =>
        {
            foreach (var game in Games)
            {
                game.Launch.RefreshLaunchAvailability();
            }
        };
        _downloads = new DownloadsScreenViewModel(Pages[2], downloads ?? new EmptyDownloadQueue(), _gate);
        _browse = new BrowseModsScreenViewModel(
            Pages[1], Games, catalog ?? new UnconfiguredCatalogService(), _downloads, _status, row => OpenModDetails(row), logger, _gate);
        _screens = new Dictionary<string, PageScreenViewModel>(StringComparer.Ordinal)
        {
            [Pages[0].Id] = new LibraryScreenViewModel(Pages[0], Games, librarySource.DiscoveryWarningCount),
            [Pages[1].Id] = _browse,
            [Pages[2].Id] = _downloads,
            [Pages[3].Id] = new InstalledModsScreenViewModel(Pages[3], Games, removeAll),
            [Pages[4].Id] = _settings
        };
        BackCommand = new RelayCommand(Back);
        BrowseModsCommand = new RelayCommand(BrowseModsFromSelectedGame);
        _selectedPage = Pages[0];
        _loggingStatus.BecameUnavailable += OnLoggingUnavailable;
        if (_crashReports is not null)
        {
            _crashReports.BecameUnavailable += OnCrashReportingUnavailable;
        }
        _browse.RowsReplaced += OnBrowseRowsReplaced;
        if (_installation is not null)
        {
            _installation.InstalledStateChanged += OnInstalledStateChanged;
        }

        // Update status needs the catalog, so it is loaded at startup only when something is installed.
        if (_status.HasInstalledMods)
        {
            _browse.Activate();
        }
    }

    public IReadOnlyList<NavigationPage> Pages { get; }

    public IReadOnlyList<GameViewModel> Games { get; }

    public NavigationPage? SelectedPage
    {
        get => _selectedPage;
        set
        {
            if (value is not null && !Pages.Any(page => ReferenceEquals(page, value)))
            {
                throw new ArgumentException("The page must belong to this navigation shell.", nameof(value));
            }

            if (ReferenceEquals(_selectedPage, value))
            {
                // Re-activating a page returns to its root even when it is already highlighted.
                CloseGame();
                return;
            }

            if (ReferenceEquals(_selectedPage, Pages[1]) && !ReferenceEquals(value, Pages[1]))
            {
                _browse.SetTargetGame(null);
            }

            CloseModDetails();
            _selectedPage = value;
            OnPropertyChanged();
            if (_selectedGame is not null)
            {
                SetGame(null);
            }

            if (ReferenceEquals(value, Pages[1]))
            {
                _browse.Activate();
            }

            OnPropertyChanged(nameof(CurrentScreen));

            if (value is not null)
            {
                _logger.LogInformation("Navigation changed to {PageId}", value.Id);
            }
        }
    }

    /// <summary>The game whose overview is open, or null when a page screen is shown.</summary>
    public GameViewModel? SelectedGame
    {
        get => _selectedGame;
        set
        {
            if (value is not null && !Games.Any(game => ReferenceEquals(game, value)))
            {
                throw new ArgumentException("The game must belong to this library.", nameof(value));
            }

            // Choosing a game or the library root leaves any mod details that were open.
            CloseModDetails();
            if (ReferenceEquals(_selectedGame, value))
            {
                return;
            }

            if (value is not null && !ReferenceEquals(_selectedPage, Pages[0]))
            {
                // A game overview lives inside the library, so the library page stays highlighted.
                SelectedPage = Pages[0];
            }

            SetGame(value);
            OnPropertyChanged(nameof(CurrentScreen));
            if (value is not null)
            {
                _logger.LogInformation("Opened game overview for {GameId}", value.Id);
            }
        }
    }

    /// <summary>The mod whose details are open on top of the current screen, or null.</summary>
    public ModDetailsViewModel? SelectedMod => _modDetails;

    public bool IsGameOverviewOpen => _selectedGame is not null;

    /// <summary>True while a game overview or mod details can be left with Back.</summary>
    public bool IsBackAvailable => _modDetails is not null || _selectedGame is not null;

    /// <summary>The page title and description are hidden while a game or mod has its own header.</summary>
    public bool IsPageHeaderVisible => _modDetails is null && _selectedGame is null;

    public ScreenViewModel CurrentScreen =>
        (ScreenViewModel?)_modDetails ?? (ScreenViewModel?)_overview ?? _screens[(_selectedPage ?? Pages[0]).Id];

    public ICommand BackCommand { get; }
    public ICommand BrowseModsCommand { get; }

    public string AppName => AppStrings.AppName;
    public string BrandOverline => AppStrings.BrandOverline;
    public string BrandName => AppStrings.BrandName;
    public string BrandWordmark => AppStrings.BrandWordmark;
    public string NavigationHeading => AppStrings.NavigationHeading;
    public string GamesHeading => AppStrings.GamesHeading;
    public string ScopeNotice => AppStrings.ScopeNotice;
    public string ScopeNoticeShort => AppStrings.ScopeNoticeShort;
    public string LoggingWarning => AppStrings.LoggingWarning;
    public bool IsLoggingUnavailable => _loggingStatus.IsUnavailable;
    public bool IsCrashReportingUnavailable => _crashReports?.IsUnavailable == true;

    public void Dispose()
    {
        _loggingStatus.BecameUnavailable -= OnLoggingUnavailable;
        if (_crashReports is not null)
        {
            _crashReports.BecameUnavailable -= OnCrashReportingUnavailable;
        }
        _browse.RowsReplaced -= OnBrowseRowsReplaced;
        if (_installation is not null)
        {
            _installation.InstalledStateChanged -= OnInstalledStateChanged;
        }
        _modDetails?.Dispose();
        _modDetails = null;
        _browse.Dispose();
        _downloads.Dispose();
        foreach (var game in Games)
        {
            game.Launch.Dispose();
        }
    }

    private void Open(GameViewModel game)
    {
        SelectedGame = game;
    }

    private void CloseGame()
    {
        SelectedGame = null;
    }

    /// <summary>Back leaves mod details first, then the game overview.</summary>
    private void Back()
    {
        if (_modDetails is not null)
        {
            CloseModDetails();
            return;
        }

        CloseGame();
    }

    private void CheckForUpdates() => _browse.CheckForUpdates();

    private void BrowseModsFromSelectedGame()
    {
        var gameId = _selectedGame?.Id;
        if (!ReferenceEquals(_selectedPage, Pages[1]))
        {
            SelectedPage = Pages[1];
            _browse.SetTargetGame(gameId);
        }
    }

    private void OpenModDetails(CatalogModItemViewModel row, string? targetGameId = null)
    {
        _modDetails?.Dispose();
        var preferredTargetGameId = targetGameId ?? _browse.TargetGameId;
        var targetGame = _selectedGame is { } selected
            && row.Mod.SupportedGameIds.Contains(selected.Id, StringComparer.Ordinal)
                ? selected
                : Games.FirstOrDefault(game =>
                    string.Equals(game.Id, preferredTargetGameId, StringComparison.Ordinal)
                    && row.Mod.SupportedGameIds.Contains(game.Id, StringComparer.Ordinal))
                    ?? Games.FirstOrDefault(game => string.Equals(game.Id, row.GameId, StringComparison.Ordinal));
        _modDetails = new ModDetailsViewModel(
            row,
            _status,
            _selectedGame?.Title ?? AppStrings.Browse,
            BackCommand,
            _installation,
            targetGame,
            _logger,
            _gate);
        NotifyModDetailsChanged();
        _logger.LogInformation("Opened mod details for {ModId}", row.Mod.Id);
    }

    /// <summary>Opens the details of an installed mod, which exist only while the loaded catalog lists the mod.</summary>
    private void OpenInstalledMod(string gameId, string modId)
    {
        var row = _browse.Mods.FirstOrDefault(entry => string.Equals(entry.Mod.Id, modId, StringComparison.Ordinal));
        if (row is not null)
        {
            OpenModDetails(row, gameId);
        }
    }

    /// <summary>
    /// A reload replaced the rows. Open details follow the new row of the same mod, because the old row
    /// no longer receives assessments, and close when the mod is no longer listed.
    /// </summary>
    private void OnBrowseRowsReplaced(object? sender, EventArgs args)
    {
        if (_modDetails is null)
        {
            return;
        }

        var modId = _modDetails.Row.Mod.Id;
        var row = _browse.Mods.FirstOrDefault(entry => string.Equals(entry.Mod.Id, modId, StringComparison.Ordinal));
        if (row is null)
        {
            CloseModDetails();
        }
        else
        {
            OpenModDetails(row, _modDetails.TargetGame?.Id);
        }
    }

    /// <summary>Also false while "Recover now" runs for this game (<see cref="GameChangeGate.BlocksGameActionsFor"/>).</summary>
    private bool CanUninstallForGame(string gameId, GameViewModel? game) =>
        _installation?.SupportsGame(gameId) == true
        && game?.CanInstallMods == true
        && _status.CanUseOwnershipStore
        && !_gate.BlocksGameActionsFor(gameId);

    /// <summary>
    /// "Remove all mods" started or ended: the per-game uninstall, install and loader actions
    /// are disabled with their reason while it runs and come back afterwards.
    /// </summary>
    private void OnGameChangeGateChanged(object? sender, EventArgs args)
    {
        foreach (var game in Games)
        {
            game.Mods.RefreshInstallationAvailability();
            game.RefreshRegistrationAvailability();
            game.Launch.RefreshLaunchAvailability();
        }

        // What a run depends on waits too: the catalog is not refreshed and no download is removed.
        _browse.OnGameChangeGateChanged();
        _downloads.OnGameChangeGateChanged();
        _modDetails?.OnGameChangeGateChanged();
        _overview?.BepInExLoader.OnGameChangeGateChanged();
    }

    /// <summary>
    /// The display name this session's loaded catalog gives a mod, only when that catalog grants
    /// install authority (signed); null otherwise or when it does not list the mod. Used by the
    /// profiles section, where an unsigned or fixture catalog must never override a kept name
    /// (security review LOW-2, 2026-12-05).
    /// </summary>
    private static string? SignedCatalogTitle(ICatalogService? catalog, string modId)
    {
        try
        {
            return catalog?.LoadedResult is { Snapshot: { } snapshot } loaded && loaded.Trust.GrantsInstallAuthority()
                ? snapshot.Mods.FirstOrDefault(mod => string.Equals(mod.Id, modId, StringComparison.Ordinal))?.DisplayName
                : null;
        }
#pragma warning disable CA1031 // A name is display only; the kept name or the ID is shown instead.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>Why the files of a game's mods cannot be compared with the records right now.</summary>
    private string GetRecordsUnavailableReason(GameViewModel? game) =>
        !_status.Installed.IsAvailable
            ? AppStrings.InstallationRecordsUnavailable
            : _status.IsDevelopmentPreview
                ? AppStrings.InstallationPreviewReadOnly
                : game?.CanInstallMods == true
                    ? AppStrings.VerifyUnavailable
                    : AppStrings.InstallationGameUnavailable;

    private string GetUninstallUnavailableReason(string gameId, GameViewModel? game)
    {
        if (_installation is null)
        {
            return AppStrings.InstallationActionsUnavailable;
        }

        if (!_installation.SupportsGame(gameId))
        {
            return AppStrings.InstallationUnsupportedGame;
        }

        if (_gate.BlocksGameActionsFor(gameId))
        {
            return _gate.BlockedReasonFor(gameId);
        }

        return game?.CanInstallMods == true
            ? string.Empty
            : AppStrings.InstallationGameUnavailable;
    }

    private async Task<InstallationResult> UninstallInstalledModAsync(InstalledModInfo installed)
    {
        if (_installation is null)
        {
            return new InstallationResult(InstallationOutcome.Rejected, AppStrings.InstallationActionsUnavailable);
        }

        var game = Games.FirstOrDefault(candidate => string.Equals(candidate.Id, installed.GameId, StringComparison.Ordinal));
        if (game?.InstallationRootPath is not { } rootPath)
        {
            return new InstallationResult(InstallationOutcome.Rejected, AppStrings.InstallationGameUnavailable);
        }

        // The row's Uninstall button is disabled during "Remove all mods", but what counts is
        // the gate itself at this moment. It is read and the operation is counted before the
        // first await, so a run cannot start in between, and none can start until this has ended.
        if (_gate.BlocksGameActionsFor(installed.GameId))
        {
            return new InstallationResult(InstallationOutcome.Busy, _gate.BlockedReasonFor(installed.GameId));
        }

        using var operation = _gate.BeginGameOperation(installed.GameId);
        try
        {
            return await _installation.UninstallAsync(
                // Bound to the release the row showed: refused when another window changed the mod meanwhile.
                new ModUninstallCommand(installed.GameId, rootPath, installed.ModId)
                {
                    ExpectedInstalled = new ExpectedInstalledRelease(installed.Version.ToString())
                },
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogError("Mod uninstall failed unexpectedly with {ExceptionType}", exception.GetType().FullName);
            return new InstallationResult(
                InstallationOutcome.Rejected,
                "The mod could not be uninstalled safely. No unowned files were removed.");
        }
    }

    private void OnInstalledStateChanged(object? sender, EventArgs args)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            _ = RefreshInstalledStateAsync();
        }
        else
        {
            Dispatcher.UIThread.Post(() => _ = RefreshInstalledStateAsync());
        }
    }

    private async Task RefreshInstalledStateAsync()
    {
        // A repair offer belongs to the records it was computed from.
        foreach (var game in Games)
        {
            game.Mods.Integrity.OnInstalledStateChanged();
        }

        try
        {
            await _status.RefreshInstalledStateAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogError("Refreshing installed-mod status failed with {ExceptionType}", exception.GetType().FullName);
        }
    }

    private void CloseModDetails()
    {
        if (_modDetails is null)
        {
            return;
        }

        _modDetails.Dispose();
        _modDetails = null;
        NotifyModDetailsChanged();
    }

    private void NotifyModDetailsChanged()
    {
        OnPropertyChanged(nameof(SelectedMod));
        OnPropertyChanged(nameof(CurrentScreen));
        OnPropertyChanged(nameof(IsBackAvailable));
        OnPropertyChanged(nameof(IsPageHeaderVisible));
    }

    private void SetGame(GameViewModel? game)
    {
        _selectedGame = game;
        _overview = game is null
            ? null
            : new GameOverviewViewModel(game, BackCommand, BrowseModsCommand, _loaderService, _logger, _gate, _verification);
        game?.Launch.EnsureProfileLoaded();
        game?.Mods.Profiles.Reload();
        game?.Mods.Integrity.ReloadInterruptedRepairs();
        if (game is not null)
        {
            _ = game.Mods.Recovery.ReloadAsync(clearResult: true);
        }
        OnPropertyChanged(nameof(SelectedGame));
        OnPropertyChanged(nameof(IsGameOverviewOpen));
        OnPropertyChanged(nameof(IsBackAvailable));
        OnPropertyChanged(nameof(IsPageHeaderVisible));
    }

    private void OnLoggingUnavailable(object? sender, EventArgs args)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            NotifyLoggingChanged();
        }
        else
        {
            Dispatcher.UIThread.Post(NotifyLoggingChanged);
        }
    }

    private void NotifyLoggingChanged()
    {
        OnPropertyChanged(nameof(IsLoggingUnavailable));
        _settings.RefreshLoggingStatus();
    }

    private void OnCrashReportingUnavailable(object? sender, EventArgs args)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            NotifyCrashReportingChanged();
        }
        else
        {
            Dispatcher.UIThread.Post(NotifyCrashReportingChanged);
        }
    }

    private void NotifyCrashReportingChanged()
    {
        OnPropertyChanged(nameof(IsCrashReportingUnavailable));
        _settings.RefreshCrashReportStatus();
    }
}
