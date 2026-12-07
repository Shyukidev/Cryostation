using System.Globalization;
using System.Text;
using System.Windows.Input;
using Avalonia.Threading;
using Launcher.App.Resources;
using Launcher.Core.Installations;
using Launcher.Core.Profiles;
using Microsoft.Extensions.Logging;

namespace Launcher.App.ViewModels;

/// <summary>One change of a switch as the confirmation lists it.</summary>
public sealed record ProfileChangeRow(string Title, string Detail, string BadgeText, StatusTone Tone);

/// <summary>
/// A mod that blocks a switch, with the files in its way as separate elements (q92): the view
/// shows each file in its own row after a bullet element, then <see cref="More"/> without one.
/// </summary>
public sealed record ProfileBlockedRow(string Title, IReadOnlyList<string> Files, string? More)
{
    public bool HasFiles => Files.Count > 0;

    public bool HasMore => More is not null;
}

/// <summary>One saved profile (or one that failed its checks) on a game's overview.</summary>
public sealed class ProfileRowViewModel : ObservableObject
{
    private readonly GameProfilesViewModel _owner;
    private bool _isRenaming;
    private bool _isConfirmingDelete;
    private string _renameText = string.Empty;
    private string _renameError = string.Empty;

    internal ProfileRowViewModel(GameProfilesViewModel owner, ModProfile? profile, string? damagedId, bool isCurrent)
    {
        _owner = owner;
        Profile = profile;
        DamagedId = damagedId;
        IsCurrent = isCurrent;
        SwitchCommand = new RelayCommand(() => _ = _owner.RequestSwitchAsync(this));
        RequestRenameCommand = new RelayCommand(() =>
        {
            if (CanEdit && Profile is not null)
            {
                _renameText = Profile.Name;
                _renameError = string.Empty;
                _isRenaming = true;
                _isConfirmingDelete = false;
                Notify();
            }
        });
        SaveRenameCommand = new RelayCommand(() => _owner.Rename(this));
        CancelRenameCommand = new RelayCommand(() =>
        {
            _isRenaming = false;
            _renameError = string.Empty;
            Notify();
        });
        SaveCurrentCommand = new RelayCommand(() => _owner.SaveCurrent(this));
        RequestDeleteCommand = new RelayCommand(() =>
        {
            if (CanEdit)
            {
                _isConfirmingDelete = true;
                _isRenaming = false;
                Notify();
            }
        });
        ConfirmDeleteCommand = new RelayCommand(() => _owner.Delete(this));
        CancelDeleteCommand = new RelayCommand(() =>
        {
            _isConfirmingDelete = false;
            Notify();
        });
    }

    public ModProfile? Profile { get; }

    public string? DamagedId { get; }

    public bool IsDamaged => Profile is null;

    public bool IsCurrent { get; }

    public string Name => Profile?.Name ?? AppStrings.ProfileDamagedName;

    public string Detail => Profile is null
        ? AppStrings.ProfileDamagedDetail
        : AppStrings.Format(
            AppStrings.ProfileDetail,
            AppStrings.Count(Profile.Entries.Count, AppStrings.ProfileModCountZero, AppStrings.ProfileModCountOne, AppStrings.ProfileModCountMany),
            Profile.UpdatedUtc.ToLocalTime().ToString("d", CultureInfo.CurrentCulture));

    public bool CanSwitch => !IsDamaged && _owner.CanStartSwitch;

    public string SwitchHelp => _owner.SwitchHelp;

    public bool CanEdit => _owner.CanEdit;

    public bool CanEditProfile => CanEdit && !IsDamaged;

    public string EditHelp => _owner.EditHelp;

    public bool CanSaveCurrent => CanEditProfile && _owner.RecordsKnown;

    public string SaveCurrentHelp => _owner.RecordsKnown ? _owner.EditHelpOr(AppStrings.ProfileSaveCurrentHelp) : _owner.RecordsUnavailableText;

    public string DeleteName => AppStrings.Format(AppStrings.ProfileDeleteName, Name);

    public string SwitchName => AppStrings.Format(AppStrings.ProfileSwitchName, Name);

    public bool IsRenaming => _isRenaming;

    public bool IsConfirmingDelete => _isConfirmingDelete;

    public bool ShowActions => !_isRenaming && !_isConfirmingDelete;

    public string DeleteConfirmTitle => AppStrings.Format(AppStrings.ProfileDeleteConfirmTitle, Name);

    public string RenameText
    {
        get => _renameText;
        set => SetProperty(ref _renameText, value ?? string.Empty);
    }

    public string RenameError => _renameError;

    public bool HasRenameError => _renameError.Length > 0;

    public ICommand SwitchCommand { get; }
    public ICommand RequestRenameCommand { get; }
    public ICommand SaveRenameCommand { get; }
    public ICommand CancelRenameCommand { get; }
    public ICommand SaveCurrentCommand { get; }
    public ICommand RequestDeleteCommand { get; }
    public ICommand ConfirmDeleteCommand { get; }
    public ICommand CancelDeleteCommand { get; }

    internal void SetRenameError(string error)
    {
        _renameError = error;
        Notify();
    }

    internal void Notify()
    {
        foreach (var property in new[]
        {
            nameof(CanSwitch), nameof(SwitchHelp), nameof(CanEdit), nameof(CanEditProfile), nameof(EditHelp), nameof(CanSaveCurrent),
            nameof(SaveCurrentHelp), nameof(IsRenaming), nameof(IsConfirmingDelete), nameof(ShowActions), nameof(RenameText),
            nameof(RenameError), nameof(HasRenameError)
        })
        {
            OnPropertyChanged(property);
        }
    }
}

/// <summary>
/// Named profiles of one game (ADR 0011): the list, create from the current mods, rename,
/// save-current, delete, and switching with a confirmation that lists every change. It changes
/// game files only through <see cref="IProfileSwitchService"/>, which makes every change of a
/// switch in one batch transaction (ADR 0013, phase 3). Profile names are shown, never logged.
/// </summary>
public sealed class GameProfilesViewModel : ObservableObject
{
    private static readonly string[] StateProperties =
    [
        nameof(IsAvailable), nameof(IsStoreAvailable), nameof(HasStoreProblem), nameof(StoreProblemTitle), nameof(StoreProblemMessage),
        nameof(StoreProblemTone), nameof(CanReset), nameof(IsConfirmingReset), nameof(CurrentText), nameof(Rows), nameof(HasRows),
        nameof(ShowEmpty), nameof(IsCreating), nameof(NewName), nameof(NameError), nameof(HasNameError), nameof(CanRequestCreate),
        nameof(CreateHelp), nameof(CanEdit), nameof(EditHelp), nameof(CanStartSwitch), nameof(SwitchHelp), nameof(HasEditResult),
        nameof(EditResultMessage), nameof(EditResultTone), nameof(IsPlanning), nameof(ShowConfirmation), nameof(ShowPlanBlocked),
        nameof(PlanTitle), nameof(PlanMessage), nameof(PlanTone), nameof(ChangeRows), nameof(HasChangeRows), nameof(PlanNotes),
        nameof(HasPlanNotes), nameof(BlockedLines), nameof(HasBlockedLines), nameof(CanConfirmSwitch), nameof(ConfirmSwitchHelp),
        nameof(IsRunning), nameof(ProgressText), nameof(ProgressValue), nameof(ProgressMaximum), nameof(IsProgressIndeterminate),
        nameof(CanStop), nameof(StopText), nameof(HasResult), nameof(ResultTitle), nameof(ResultMessage), nameof(ResultTone),
        nameof(HasOpenSwitch), nameof(OpenSwitchTitle), nameof(OpenSwitchMessage), nameof(OpenSwitchTone), nameof(ShowOpenSwitchActions),
        nameof(ShowFinishAndUndo), nameof(ShowDismiss), nameof(DismissHelp), nameof(CanFinish), nameof(CanUndo), nameof(CanKeep), nameof(OpenSwitchHelp),
        nameof(IsBusy), nameof(ShowSingleProfileNote), nameof(PlanningText), nameof(CanCancelPlanning),
        nameof(HasPreloaderPatcherNotice), nameof(PreloaderPatcherNoticeText), nameof(PreloaderPatcherNoticeMods),
        nameof(PreloaderPatcherNoticeHelp), nameof(HasUnmanagedPatcherNote), nameof(UnmanagedPatcherNoteText)
    ];

    private readonly string _gameId;
    private readonly string _gameTitle;
    private readonly IModProfileService? _profiles;
    private readonly IProfileSwitchService? _switcher;
    private readonly Func<string?> _rootPath;
    private readonly Func<bool> _canUseRecords;
    private readonly Func<string> _recordsUnavailableReason;
    private readonly Func<bool> _isGameRunning;
    /// <summary>
    /// The display name that this session's signed catalog (one that grants install authority)
    /// gives a mod, or null when there is no such catalog or it does not list the mod.
    /// </summary>
    private readonly Func<string, string?> _signedCatalogTitle;
    private readonly GameChangeGate? _gate;
    private readonly ILogger _logger;
    private GameProfiles? _loaded;
    private IReadOnlyList<ProfileRowViewModel> _rows = [];
    private Phase _phase = Phase.Idle;
    private ProfileSwitchPlan? _plan;
    private ProfileSwitchProgress? _progress;
    private CancellationTokenSource? _cancellation;
    private bool _isCreating;
    private bool _isConfirmingReset;
    private string _newName = string.Empty;
    private string _nameError = string.Empty;
    private string? _editResult;
    private StatusTone _editResultTone = StatusTone.Warning;
    private string? _resultTitle;
    private string _resultMessage = string.Empty;
    private StatusTone _resultTone = StatusTone.Neutral;
    private bool _pointsToRecovery;
    // True while planning loads the signed catalog the switch needs (owner decision D4).
    private bool _loadingCatalog;
    // Cancels the planning (and the catalog load in it); null when no planning runs.
    private CancellationTokenSource? _planCancellation;
    // True while the confirmation shown is one the switch asked for again (q84): the check right
    // before the transaction found something the earlier confirmation did not show.
    private bool _confirmAgain;

    /// <param name="profiles">Profile management, or null when this run has no installation records.</param>
    /// <param name="switcher">The switch service, or null when this run cannot change game files.</param>
    /// <param name="isGameRunning">True while the launcher's own process status shows the game running.</param>
    /// <param name="signedCatalogTitle">
    /// The display name this session's signed catalog gives a mod, or null when there is no catalog
    /// that grants install authority or it does not list the mod. An unsigned or fixture catalog
    /// gives null: its names never replace the kept ones.
    /// </param>
    public GameProfilesViewModel(
        string gameId,
        string gameTitle,
        IModProfileService? profiles,
        IProfileSwitchService? switcher,
        Func<string?> rootPath,
        Func<bool> canUseRecords,
        Func<string> recordsUnavailableReason,
        Func<bool> isGameRunning,
        Func<string, string?> signedCatalogTitle,
        GameChangeGate? gate,
        ILogger logger)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        ArgumentException.ThrowIfNullOrEmpty(gameTitle);
        ArgumentNullException.ThrowIfNull(rootPath);
        ArgumentNullException.ThrowIfNull(canUseRecords);
        ArgumentNullException.ThrowIfNull(recordsUnavailableReason);
        ArgumentNullException.ThrowIfNull(isGameRunning);
        ArgumentNullException.ThrowIfNull(signedCatalogTitle);
        ArgumentNullException.ThrowIfNull(logger);
        _gameId = gameId;
        _gameTitle = gameTitle;
        _profiles = profiles;
        _switcher = switcher;
        _rootPath = rootPath;
        _canUseRecords = canUseRecords;
        _recordsUnavailableReason = recordsUnavailableReason;
        _isGameRunning = isGameRunning;
        _signedCatalogTitle = signedCatalogTitle;
        _gate = gate;
        _logger = logger;
        RequestCreateCommand = new RelayCommand(() =>
        {
            if (CanRequestCreate)
            {
                _isCreating = true;
                _newName = string.Empty;
                _nameError = string.Empty;
                _editResult = null;
                NotifyStateChanged();
            }
        });
        SaveCreateCommand = new RelayCommand(Create);
        CancelCreateCommand = new RelayCommand(() =>
        {
            _isCreating = false;
            _nameError = string.Empty;
            NotifyStateChanged();
        });
        ConfirmSwitchCommand = new RelayCommand(() => _ = SwitchAsync());
        CancelSwitchCommand = new RelayCommand(CancelSwitch);
        CloseResultCommand = new RelayCommand(() =>
        {
            if (_phase is Phase.Confirming or Phase.Blocked)
            {
                _phase = Phase.Idle;
                _plan = null;
            }

            _resultTitle = null;
            NotifyStateChanged();
        });
        FinishCommand = new RelayCommand(() => _ = RequestOpenSwitchAsync(ProfileSwitchOrigin.Finish));
        UndoCommand = new RelayCommand(() => _ = RequestOpenSwitchAsync(ProfileSwitchOrigin.Undo));
        KeepCommand = new RelayCommand(Keep);
        RequestResetCommand = new RelayCommand(() =>
        {
            if (CanReset)
            {
                _isConfirmingReset = true;
                NotifyStateChanged();
            }
        });
        ConfirmResetCommand = new RelayCommand(Reset);
        CancelResetCommand = new RelayCommand(() =>
        {
            _isConfirmingReset = false;
            NotifyStateChanged();
        });
        if (_gate is not null)
        {
            _gate.Changed += (_, _) => OnGateChanged();
            _gate.GameOperationsChanged += (_, _) => NotifyStateChanged();
        }
    }

    private enum Phase
    {
        Idle,
        Planning,
        Confirming,
        Blocked,
        Running
    }

    internal static GameProfilesViewModel Unavailable(string gameId, string gameTitle) => new(
        gameId,
        gameTitle,
        null,
        null,
        () => null,
        () => false,
        () => AppStrings.InstallationActionsUnavailable,
        () => false,
        _ => null,
        null,
        Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

    public ICommand RequestCreateCommand { get; }
    public ICommand SaveCreateCommand { get; }
    public ICommand CancelCreateCommand { get; }
    public ICommand ConfirmSwitchCommand { get; }

    /// <summary>
    /// Cancels the planning (also while it loads the signed catalog), withdraws a confirmation, or
    /// cancels a switch before its transaction. Nothing is changed in any of these cases.
    /// </summary>
    public ICommand CancelSwitchCommand { get; }
    public ICommand CloseResultCommand { get; }
    public ICommand FinishCommand { get; }
    public ICommand UndoCommand { get; }

    /// <summary>"Keep current mods" for a step-by-step record, "Dismiss" for a one-transaction record: closes it, changes nothing.</summary>
    public ICommand KeepCommand { get; }

    /// <summary>
    /// Raised once a switch result that tells the user to use "Recover now" is shown, so the page
    /// can bring that banner into view (ADR 0013, phase 3).
    /// </summary>
    public event EventHandler? RecoveryPointedTo;
    public ICommand RequestResetCommand { get; }
    public ICommand ConfirmResetCommand { get; }
    public ICommand CancelResetCommand { get; }

    /// <summary>False when this run has no profile service or the game is not supported; the section is then hidden.</summary>
    public bool IsAvailable => _profiles is not null && _switcher is not null && _switcher.SupportsGame(_gameId);

    /// <summary>The one-set-of-mods note is true only where profiles do not exist.</summary>
    public bool ShowSingleProfileNote => !IsAvailable;

    public bool IsStoreAvailable => _loaded is { State: ProfileStoreState.Available };

    public bool HasStoreProblem => IsAvailable && _loaded is { State: not ProfileStoreState.Available };

    public string StoreProblemTitle => _loaded?.State switch
    {
        ProfileStoreState.NewerVersion => AppStrings.ProfilesNewerTitle,
        ProfileStoreState.InUse => AppStrings.ProfilesInUseTitle,
        ProfileStoreState.Refused => AppStrings.ProfilesRefusedTitle,
        _ => AppStrings.ProfilesUnreadableTitle
    };

    public string StoreProblemMessage => _loaded?.State switch
    {
        ProfileStoreState.NewerVersion => AppStrings.ProfilesNewerMessage,
        ProfileStoreState.InUse => AppStrings.ProfilesInUseMessage,
        ProfileStoreState.Refused => AppStrings.ProfilesRefusedMessage,
        _ => AppStrings.ProfilesUnreadableMessage
    };

    /// <summary>Warning for a file that is only in use for now; Danger for one that cannot be used.</summary>
    public StatusTone StoreProblemTone => _loaded?.State == ProfileStoreState.InUse ? StatusTone.Warning : StatusTone.Danger;

    /// <summary>"Start with empty profiles" is offered only for an unreadable file, never for a newer one.</summary>
    public bool CanReset => _loaded?.State == ProfileStoreState.Unreadable && !IsBusy;

    public bool IsConfirmingReset => _isConfirmingReset;

    public string CurrentText => _loaded is null || !IsStoreAvailable
        ? string.Empty
        : !_loaded.RecordsAvailable
            ? RecordsUnavailableText
            : _loaded.Matching is { } matching
                ? AppStrings.Format(AppStrings.ProfilesCurrentMatch, matching.Name)
                : AppStrings.ProfilesCurrentNoMatch;

    public IReadOnlyList<ProfileRowViewModel> Rows => _rows;

    public bool HasRows => _rows.Count > 0;

    public bool ShowEmpty => IsStoreAvailable && _rows.Count == 0 && !_isCreating;

    public bool IsCreating => _isCreating;

    public string NewName
    {
        get => _newName;
        set => SetProperty(ref _newName, value ?? string.Empty);
    }

    public string NameError => _nameError;

    public bool HasNameError => _nameError.Length > 0;

    public bool IsBusy => _phase is Phase.Planning or Phase.Running;

    public bool CanEdit => IsAvailable && IsStoreAvailable && !IsBusy && _gate?.BlocksGameActionsFor(_gameId) != true
        && _loaded is not { SwitchRunningElsewhere: true };

    public string EditHelp => EditHelpOr(AppStrings.ProfileEditHelp);

    /// <summary>Why "Dismiss" is disabled, or what it does.</summary>
    public string DismissHelp => EditHelpOr(AppStrings.ProfileDismissHelp);

    public bool CanRequestCreate => CanEdit && RecordsKnown && !_isCreating;

    public string CreateHelp => !RecordsKnown ? RecordsUnavailableText : EditHelpOr(AppStrings.ProfilesSaveAsNewHelp);

    public bool CanStartSwitch => CanEdit
        && _rootPath() is not null
        && _canUseRecords()
        && RecordsKnown
        && !_isGameRunning()
        && _gate is not { IsGameOperationRunning: true }
        && _phase is Phase.Idle or Phase.Blocked;

    public string SwitchHelp
    {
        get
        {
            if (!IsAvailable)
            {
                return AppStrings.InstallationActionsUnavailable;
            }

            if (_rootPath() is null || !_canUseRecords())
            {
                return _recordsUnavailableReason();
            }

            if (!RecordsKnown)
            {
                return RecordsUnavailableText;
            }

            if (_gate?.BlocksGameActionsFor(_gameId) == true && !IsBusy)
            {
                return _gate.BlockedReasonFor(_gameId);
            }

            if (_loaded is { SwitchRunningElsewhere: true })
            {
                return AppStrings.ProfileSwitchRunningElsewhere;
            }

            if (_isGameRunning())
            {
                return AppStrings.ProfileSwitchGameRunning;
            }

            return _gate is { IsGameOperationRunning: true } && !IsBusy
                ? AppStrings.ProfileSwitchBlockedByOperation
                : AppStrings.ProfileSwitchHelp;
        }
    }

    public bool HasEditResult => _editResult is not null;

    public string EditResultMessage => _editResult ?? string.Empty;

    public StatusTone EditResultTone => _editResultTone;

    public bool IsPlanning => _phase == Phase.Planning;

    /// <summary>The caption while a switch is planned: loading the signed catalog, or checking.</summary>
    public string PlanningText => _loadingCatalog ? AppStrings.ProfileProgressLoadingCatalog : AppStrings.ProfileProgressChecking;

    /// <summary>
    /// True while a planning runs that has not been cancelled yet. Planning changes nothing, so a
    /// cancel ends it, releases this game's operation and leaves everything as it was.
    /// </summary>
    public bool CanCancelPlanning => _phase == Phase.Planning && _planCancellation is { IsCancellationRequested: false };

    public bool ShowConfirmation => _phase == Phase.Confirming && _plan is { IsAvailable: true };

    public bool ShowPlanBlocked => _phase == Phase.Blocked && _plan is not null;

    public string PlanTitle => _plan is null ? string.Empty : PlanTitleFor(_plan);

    public string PlanMessage => _plan is null
        ? string.Empty
        : _plan.IsAvailable
            // Asked again (q92): the reason is its own paragraph before the consequences, so it stands out.
            ? (_confirmAgain ? AppStrings.ProfileConfirmAgain + "\n\n" : string.Empty) + AppStrings.ProfileConfirmMessage
            : AvailabilityText(_plan);

    /// <summary>
    /// ADR 0015, section 9 (q84): the confirmation of a switch whose advance check found preloader
    /// patcher files shows the notice, and confirming it acknowledges exactly those mods.
    /// </summary>
    public bool HasPreloaderPatcherNotice => ShowConfirmation && _plan is { HasPreloaderPatchers: true };

    /// <summary>
    /// The notice sentence (q92): for one mod the section 9 sentence word for word, for more the
    /// plural switch variant with the same content. The mods follow as separate elements
    /// (<see cref="PreloaderPatcherNoticeMods"/>), never inside this text.
    /// </summary>
    public string PreloaderPatcherNoticeText => PreloaderPatcherNoticeMods switch
    {
        null => string.Empty,
        { Count: 1 } => AppStrings.PreloaderPatcherNotice,
        _ => AppStrings.ProfilePreloaderPatcherNoticeMany
    };

    /// <summary>The mods whose checked package has preloader patcher files, by name; null without the notice.</summary>
    public IReadOnlyList<string>? PreloaderPatcherNoticeMods
    {
        get
        {
            if (!HasPreloaderPatcherNotice || _plan is not { } plan)
            {
                return null;
            }

            var title = Namer(PlanModIds(plan));
            var mods = PatcherModIds(plan).Select(title).ToList();
            return mods.Count > 0 ? mods : null;
        }
    }

    /// <summary>The notice as one text for the automation help text: the sentence, then the names one per line, escaped.</summary>
    public string PreloaderPatcherNoticeHelp => PreloaderPatcherNoticeMods is { } mods
        ? PreloaderPatcherNoticeText + AppStrings.Lines(mods)
        : string.Empty;

    /// <summary>ADR 0015, O6: only with the notice, when <c>BepInEx\patchers</c> holds files Cryostation does not manage.</summary>
    public bool HasUnmanagedPatcherNote => HasPreloaderPatcherNotice && _plan is { UnmanagedPatcherEntries: > 0 };

    /// <summary>The O6 sentence, singular or plural in files, and "these mods" when the notice lists more than one (q92).</summary>
    public string UnmanagedPatcherNoteText => HasUnmanagedPatcherNote
        ? PreloaderPatcherNoticeMods is { Count: > 1 }
            ? AppStrings.Count(
                _plan!.UnmanagedPatcherEntries, null, AppStrings.ProfileUnmanagedPatcherOneForMods, AppStrings.ProfileUnmanagedPatcherManyForMods)
            : AppStrings.Count(
                _plan!.UnmanagedPatcherEntries, null, AppStrings.PreloaderPatcherUnmanagedOne, AppStrings.PreloaderPatcherUnmanagedMany)
        : string.Empty;

    public StatusTone PlanTone => _plan is { Availability: ProfileSwitchAvailability.NothingToChange } ? StatusTone.Neutral : StatusTone.Warning;

    public IReadOnlyList<ProfileChangeRow> ChangeRows
    {
        get
        {
            if (_plan is not { IsAvailable: true } plan)
            {
                return [];
            }

            var title = Namer(PlanModIds(plan));
            return plan.Changes.Select(change => ChangeRow(change, title)).ToList();
        }
    }

    public bool HasChangeRows => ChangeRows.Count > 0;

    /// <summary>Unchanged mods, downloads and what an undo could not put back.</summary>
    public IReadOnlyList<string> PlanNotes
    {
        get
        {
            if (_plan is not { IsAvailable: true } plan)
            {
                return [];
            }

            var notes = new List<string>();
            if (plan.UnchangedCount > 0)
            {
                notes.Add(AppStrings.Count(plan.UnchangedCount, null, AppStrings.ProfileUnchangedOne, AppStrings.ProfileUnchangedMany));
            }

            if (plan.Downloads.Count > 0)
            {
                notes.Add(AppStrings.Format(
                    plan.Downloads.Count == 1 ? AppStrings.ProfileDownloadOne : AppStrings.ProfileDownloadMany,
                    plan.Downloads.Count,
                    FormatSize(plan.DownloadBytes)));
            }

            if (plan.NotRestorable.Count > 0)
            {
                notes.Add(AppStrings.Format(AppStrings.ProfileNotRestorable, NameEntries(plan.NotRestorable, Namer(PlanModIds(plan)))));
            }

            return notes;
        }
    }

    public bool HasPlanNotes => PlanNotes.Count > 0;

    /// <summary>For a switch blocked by files: one row per mod with the files that block it.</summary>
    public IReadOnlyList<ProfileBlockedRow> BlockedLines => _plan is { Availability: ProfileSwitchAvailability.BlockedByFiles or ProfileSwitchAvailability.NotVerified } plan
        ? plan.Blocked.Select(mod => BlockedLine(mod, Namer(PlanModIds(plan)))).ToList()
        : [];

    public bool HasBlockedLines => BlockedLines.Count > 0;

    public bool CanConfirmSwitch => _phase == Phase.Confirming
        && _plan is { IsAvailable: true }
        && _switcher is not null
        && _gate?.BlocksGameActionsFor(_gameId) != true
        && _gate is not { IsGameOperationRunning: true }
        && !_isGameRunning();

    public string? ConfirmSwitchHelp => CanConfirmSwitch ? null : SwitchHelp;

    public bool IsRunning => _phase == Phase.Running;

    public string ProgressText => _progress switch
    {
        null or { Phase: ProfileSwitchPhase.Checking } => AppStrings.ProfileProgressChecking,
        { Phase: ProfileSwitchPhase.Downloading } => AppStrings.ProfileProgressDownloading,
        { Phase: ProfileSwitchPhase.Changing } changing => AppStrings.Count(
            changing.Total, null, AppStrings.ProfileProgressChangingOne, AppStrings.ProfileProgressChangingMany),
        { Phase: ProfileSwitchPhase.Verifying } => AppStrings.ProfileProgressVerifying,
        { Phase: ProfileSwitchPhase.LoadingCatalog } => AppStrings.ProfileProgressLoadingCatalog,
        { } other => throw new InvalidOperationException($"Unsupported switch phase {other.Phase}.")
    };

    /// <summary>The phases done so far: checked, packages, changes, verification. The changes are one transaction without steps.</summary>
    public double ProgressValue => _progress?.Phase switch
    {
        ProfileSwitchPhase.Downloading => 1,
        ProfileSwitchPhase.Changing => 2,
        ProfileSwitchPhase.Verifying => 3,
        _ => 0
    };

    public double ProgressMaximum => 4;

    /// <summary>True while the one transaction runs: it reports no steps, so the bar shows activity, not a fraction.</summary>
    public bool IsProgressIndeterminate => _progress is { Phase: ProfileSwitchPhase.Changing };

    /// <summary>
    /// True while the run can still be cancelled: while it checks and obtains packages. From the
    /// transaction on, a cancellation may no longer be honoured (owner decision O8: only until the
    /// files are prepared), so "Cancel" is not offered, as for a repair.
    /// </summary>
    public bool CanStop => _phase == Phase.Running
        && _cancellation is { IsCancellationRequested: false }
        && _progress is not { Phase: ProfileSwitchPhase.Changing or ProfileSwitchPhase.Verifying };

    public string StopText => AppStrings.ProfileCancel;

    public bool HasResult => _resultTitle is not null;

    public string ResultTitle => _resultTitle ?? string.Empty;

    public string ResultMessage => _resultMessage;

    public StatusTone ResultTone => _resultTone;

    public bool HasOpenSwitch => IsStoreAvailable && !IsRunning
        && (_loaded is { OpenSwitch: not null } or { SwitchRecordDamaged: true } or { SwitchRunningElsewhere: true });

    public string OpenSwitchTitle
    {
        get
        {
            if (_loaded is null)
            {
                return string.Empty;
            }

            if (_loaded.SwitchRunningElsewhere)
            {
                return AppStrings.ProfileOpenElsewhereTitle;
            }

            if (_loaded.OpenSwitch is not { } record)
            {
                return AppStrings.ProfileOpenDamagedTitle;
            }

            var name = record.ProfileName ?? AppStrings.ProfileEarlierMods;
            return AppStrings.Format(
                _loaded.IsInterrupted
                    ? AppStrings.ProfileOpenInterruptedTitle
                    : record.State == ProfileSwitchState.Stopped
                        ? AppStrings.ProfileOpenStoppedTitle
                        : AppStrings.ProfileOpenFailedTitle,
                name);
        }
    }

    public string OpenSwitchMessage
    {
        get
        {
            if (_loaded is null)
            {
                return string.Empty;
            }

            if (_loaded.SwitchRunningElsewhere)
            {
                return AppStrings.ProfileOpenElsewhereMessage;
            }

            if (_loaded.OpenSwitch is not { } record)
            {
                return AppStrings.ProfileOpenDamagedMessage;
            }

            var summary = _loaded.CurrentEntries is { } current
                ? ProgressSummary(record.Before, record.Target, current)
                : RecordsUnavailableText;

            // A one-transaction switch is never half done (ADR 0013, O6): the installer finishes or
            // undoes it at the next change; the records say what is installed now.
            return record.IsOneTransaction ? AppStrings.Format(AppStrings.ProfileOpenOneTransactionMessage, summary) : summary;
        }
    }

    public StatusTone OpenSwitchTone => _loaded is { SwitchRunningElsewhere: true } ? StatusTone.Info : StatusTone.Warning;

    public bool ShowOpenSwitchActions => _loaded is { SwitchRunningElsewhere: false };

    /// <summary>Finish and Undo exist only for a record of the step-by-step switch; a one-transaction record offers Dismiss (O6).</summary>
    public bool ShowFinishAndUndo => _loaded?.OpenSwitch is { IsOneTransaction: false };

    /// <summary>A one-transaction record is closed with "Dismiss"; a damaged or step-by-step one with "Keep current mods".</summary>
    public bool ShowDismiss => _loaded?.OpenSwitch is { IsOneTransaction: true };

    public bool CanFinish => _loaded?.OpenSwitch is { IsOneTransaction: false } && CanStartSwitch;

    public bool CanUndo => _loaded?.OpenSwitch is { IsOneTransaction: false } && CanStartSwitch;

    public bool CanKeep => _loaded is { SwitchRunningElsewhere: false } and ({ OpenSwitch: not null } or { SwitchRecordDamaged: true }) && CanEdit;

    public string OpenSwitchHelp => SwitchHelp;

    internal bool RecordsKnown => _loaded is { RecordsAvailable: true };

    internal string RecordsUnavailableText => _rootPath() is null || !_canUseRecords()
        ? _recordsUnavailableReason()
        : AppStrings.InstallationRecordsUnavailable;

    internal string EditHelpOr(string help)
    {
        if (!IsAvailable)
        {
            return AppStrings.InstallationActionsUnavailable;
        }

        if (_gate?.BlocksGameActionsFor(_gameId) == true && !IsBusy)
        {
            return _gate.BlockedReasonFor(_gameId);
        }

        if (_loaded is { SwitchRunningElsewhere: true })
        {
            return AppStrings.ProfileSwitchRunningElsewhere;
        }

        return IsBusy ? AppStrings.ProfileBusyHelp : help;
    }

    /// <summary>Reads the profiles and the current records again. Changes nothing.</summary>
    internal void Reload()
    {
        if (!IsAvailable || _profiles is null)
        {
            NotifyStateChanged();
            return;
        }

        try
        {
            _loaded = _profiles.Load(_gameId);
        }
#pragma warning disable CA1031 // A failure is shown as an unreadable file and logged by type.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Reading the profiles of {GameId} failed with {ExceptionType}", _gameId, exception.GetType().FullName);
            _loaded = new GameProfiles(ProfileStoreState.Unreadable, [], [], 0, null, null, null, false, false, false);
        }

        var rows = new List<ProfileRowViewModel>();
        foreach (var profile in _loaded.Profiles.OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            rows.Add(new ProfileRowViewModel(this, profile, null, ReferenceEquals(profile, _loaded.Matching)));
        }

        foreach (var damaged in _loaded.DamagedProfileIds)
        {
            rows.Add(new ProfileRowViewModel(this, null, damaged, false));
        }

        _rows = rows;
        NotifyStateChanged();
    }

    /// <summary>
    /// The installation records changed. A plan was made for the state before that, so an open
    /// confirmation is withdrawn; a running switch ends with its own fresh state.
    /// </summary>
    internal void OnInstalledStateChanged()
    {
        if (IsRunning || !IsAvailable || _loaded is null)
        {
            // Not read yet: the list is read when the game's overview opens.
            return;
        }

        if (_phase == Phase.Confirming)
        {
            _phase = Phase.Idle;
            _plan = null;
        }

        Reload();
    }

    internal void Refresh() => NotifyStateChanged();

    internal async Task RequestSwitchAsync(ProfileRowViewModel row)
    {
        if (!row.CanSwitch || row.Profile is not { } profile)
        {
            return;
        }

        await PlanAsync(ProfileSwitchOrigin.Profile, profile.Id, profile.Name, profile.Entries);
    }

    internal void Rename(ProfileRowViewModel row)
    {
        if (!row.CanEditProfile || row.Profile is not { } profile || _profiles is null)
        {
            return;
        }

        var result = _profiles.Rename(profile.Id, profile.Revision, row.RenameText);
        if (result.Outcome is ProfileWriteOutcome.InvalidName or ProfileWriteOutcome.NameTaken)
        {
            row.SetRenameError(WriteErrorText(result));
            return;
        }

        ShowWriteResult(result);
        Reload();
    }

    internal void SaveCurrent(ProfileRowViewModel row)
    {
        if (!row.CanSaveCurrent || row.Profile is not { } profile || _profiles is null)
        {
            return;
        }

        ShowWriteResult(_profiles.SaveCurrent(_gameId, profile.Id, profile.Revision));
        Reload();
    }

    internal void Delete(ProfileRowViewModel row)
    {
        if (!row.CanEdit || _profiles is null)
        {
            return;
        }

        var result = row.Profile is { } profile
            ? _profiles.Delete(profile.Id, profile.Revision)
            : row.DamagedId is { } damagedId ? _profiles.Delete(damagedId, null) : null;
        if (result is not null)
        {
            ShowWriteResult(result);
        }

        Reload();
    }

    private void Create()
    {
        if (!_isCreating || !CanEdit || _profiles is null)
        {
            return;
        }

        var result = _profiles.CreateFromCurrent(_gameId, _newName);
        if (result.Outcome is ProfileWriteOutcome.InvalidName or ProfileWriteOutcome.NameTaken)
        {
            _nameError = WriteErrorText(result);
            NotifyStateChanged();
            return;
        }

        _isCreating = result.Succeeded ? false : _isCreating;
        _nameError = string.Empty;
        ShowWriteResult(result);
        Reload();
    }

    private void ShowWriteResult(ProfileWriteResult result)
    {
        _editResult = result.Succeeded ? null : WriteErrorText(result);
        _editResultTone = result.Outcome == ProfileWriteOutcome.StoreUnavailable ? StatusTone.Danger : StatusTone.Warning;
        if (!result.Succeeded)
        {
            _logger.LogWarning("A profile change for {GameId} ended with {Outcome}", _gameId, result.Outcome);
        }
    }

    private void Keep()
    {
        if (!CanKeep || _profiles is null)
        {
            return;
        }

        try
        {
            if (!_profiles.KeepCurrentMods(_gameId))
            {
                // A switch holds the lock (this or another window): the record stays open.
                _editResult = AppStrings.ProfileKeepRefused;
                _editResultTone = StatusTone.Warning;
            }
        }
#pragma warning disable CA1031 // A failure is shown; nothing was changed in the game.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Closing the unfinished switch of {GameId} failed with {ExceptionType}", _gameId, exception.GetType().FullName);
            _editResult = AppStrings.ProfileStoreWriteFailed;
            _editResultTone = StatusTone.Danger;
        }

        Reload();
    }

    private void Reset()
    {
        if (!_isConfirmingReset || _profiles is null)
        {
            return;
        }

        _isConfirmingReset = false;
        var reset = false;
        try
        {
            reset = _profiles.ResetUnreadable();
        }
#pragma warning disable CA1031 // A failure is shown; the file is left as it is.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Starting with empty profiles failed with {ExceptionType}", exception.GetType().FullName);
        }

        _editResult = reset ? null : AppStrings.ProfilesResetFailed;
        _editResultTone = StatusTone.Danger;
        Reload();
    }

    private Task RequestOpenSwitchAsync(ProfileSwitchOrigin origin)
    {
        if (_loaded?.OpenSwitch is not { IsOneTransaction: false } record || !CanStartSwitch)
        {
            return Task.CompletedTask;
        }

        return origin == ProfileSwitchOrigin.Undo
            ? PlanAsync(ProfileSwitchOrigin.Undo, null, record.ProfileName, record.Before)
            : PlanAsync(ProfileSwitchOrigin.Finish, record.ProfileId, record.ProfileName, record.Target);
    }

    private async Task PlanAsync(ProfileSwitchOrigin origin, string? profileId, string? name, IReadOnlyList<ProfileEntry> target)
    {
        if (_switcher is null || _rootPath() is not { } rootPath || !CanStartSwitch)
        {
            return;
        }

        _resultTitle = null;
        _editResult = null;
        _plan = null;
        _confirmAgain = false;
        _phase = Phase.Planning;
        _loadingCatalog = false;
        var cancellation = new CancellationTokenSource();
        _planCancellation = cancellation;
        IDisposable? operation = null;
        try
        {
            // Counted before the first await: nothing else starts while the files are compared.
            operation = _gate?.BeginGameOperation(_gameId);
            NotifyStateChanged();
            // A switch that installs loads the signed catalog itself when this session has none
            // (owner decision D4); the caption says so while it loads, and Cancel ends it.
            var plan = await _switcher.PlanAsync(
                new ProfileSwitchRequest(_gameId, rootPath, origin, profileId, name, target),
                new PlanProgress(this),
                cancellation.Token);
            if (plan.CatalogLoadExceptionType is { } loadException)
            {
                // The type only: never the message, which may name a host or a path.
                _logger.LogWarning("Loading the signed catalog for a profile switch of {GameId} failed with {ExceptionType}", _gameId, loadException);
            }

            if (cancellation.IsCancellationRequested)
            {
                // Cancelled while the plan was being returned: it is not shown.
                _phase = Phase.Idle;
                _logger.LogInformation("Planning a profile switch for {GameId} was cancelled", _gameId);
                return;
            }

            _plan = plan;
            _phase = plan.IsAvailable ? Phase.Confirming : Phase.Blocked;
            _logger.LogInformation(
                "Planned a profile switch for {GameId}: {Availability}, {Changes} changes, {Downloads} downloads, {PatcherMods} mods with preloader patcher files, {UnmanagedPatchers} unmanaged patcher entries",
                _gameId,
                plan.Availability,
                plan.Changes.Count,
                plan.Downloads.Count,
                PatcherModIds(plan).Count(),
                plan.UnmanagedPatcherEntries);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Planning changes nothing; the section goes back to the list.
            _phase = Phase.Idle;
            _logger.LogInformation("Planning a profile switch for {GameId} was cancelled", _gameId);
        }
#pragma warning disable CA1031 // The failure is shown and logged by type; nothing was changed.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Planning a profile switch for {GameId} failed with {ExceptionType}", _gameId, exception.GetType().FullName);
            _phase = Phase.Idle;
            SetResult(StatusTone.Danger, AppStrings.ProfileResultNotStartedTitle, AppStrings.ProfilePlanFailed);
        }
        finally
        {
            _loadingCatalog = false;
            _planCancellation = null;
            cancellation.Dispose();
            EndOperation(operation);
        }
    }

    private async Task SwitchAsync()
    {
        if (!CanConfirmSwitch || _switcher is null || _plan is not { } plan)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        _progress = null;
        _pointsToRecovery = false;
        _confirmAgain = false;
        IDisposable? scope = null;
        ProfileSwitchResult? result = null;
        // The confirmation that is accepted now showed the preloader patcher notice exactly when the
        // plan's check found patcher files: only then are they acknowledged (q84).
        var confirmed = plan with { PreloaderPatchersAcknowledged = plan.HasPreloaderPatchers };
        try
        {
            // The gate was read just above and is closed here, before the first await.
            _phase = Phase.Running;
            scope = _gate?.BeginSwitch(_gameId);
            NotifyStateChanged();
            result = await _switcher.SwitchAsync(confirmed, new SwitchProgress(this), cancellation.Token);
            ShowSwitchResult(result);
        }
#pragma warning disable CA1031 // The failure is shown and logged by type; a switch never leaves the gate closed.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("A profile switch for {GameId} failed unexpectedly with {ExceptionType}", _gameId, exception.GetType().FullName);
            SetResult(StatusTone.Danger, AppStrings.ProfileResultNotFinishedTitle, AppStrings.ProfileSwitchFailedUnexpectedly);
            // Nothing is known about the transaction; the recovery banner shows whether one is open.
            _pointsToRecovery = true;
        }
        finally
        {
            _phase = Phase.Idle;
            _plan = null;
            _progress = null;
            _cancellation = null;
            cancellation.Dispose();
            EndOperation(scope);
            Reload();
        }

        if (result is not null)
        {
            _logger.LogInformation(
                "Profile switch for {GameId} ended with {Outcome}: {Changes} changes in one transaction (transaction outcome {BatchOutcome}, record closed {RecordClosed}, exception {ExceptionType})",
                _gameId,
                result.Outcome,
                result.Plan.Changes.Count,
                result.Batch?.Outcome,
                result.RecordClosed,
                result.ExceptionType);
        }

        if (result is { Outcome: ProfileSwitchOutcome.ConfirmationRequired, Plan: { IsAvailable: true } again })
        {
            // Nothing was changed; the new check is shown as a new confirmation (q84).
            _plan = again;
            _phase = Phase.Confirming;
            _confirmAgain = true;
            NotifyStateChanged();
        }

        if (_pointsToRecovery)
        {
            // Raised after the gate was opened again, so the recovery banner can read the state now.
            _pointsToRecovery = false;
            try
            {
                RecoveryPointedTo?.Invoke(this, EventArgs.Empty);
            }
#pragma warning disable CA1031 // Scrolling is a convenience; a failing listener must not hide the result.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                _logger.LogError("A recovery listener failed with {ExceptionType}", exception.GetType().FullName);
            }
        }
    }

    private void CancelSwitch()
    {
        if (CanCancelPlanning)
        {
            // PlanAsync ends the planning and releases the game's operation when it sees the cancel.
            _planCancellation?.Cancel();
            NotifyStateChanged();
        }
        else if (_phase is Phase.Confirming or Phase.Blocked)
        {
            _phase = Phase.Idle;
            _plan = null;
            _confirmAgain = false;
            NotifyStateChanged();
        }
        else if (CanStop)
        {
            _cancellation?.Cancel();
            NotifyStateChanged();
        }
    }

    private void ShowSwitchResult(ProfileSwitchResult result)
    {
        var name = result.Plan.Request.ProfileName ?? AppStrings.ProfileEarlierMods;
        var suffix = (result.RecordClosed ? string.Empty : " " + AppStrings.ProfileRecordNotClosed)
            + (result.CleanupPending ? " " + AppStrings.RepairCleanupPending : string.Empty);
        switch (result.Outcome)
        {
            case ProfileSwitchOutcome.Switched:
                SetResult(StatusTone.Success, AppStrings.Format(AppStrings.ProfileResultSwitchedTitle, name), AppStrings.ProfileResultSwitched + suffix);
                break;
            case ProfileSwitchOutcome.SwitchedWithFindings:
                SetResult(
                    StatusTone.Warning,
                    AppStrings.Format(AppStrings.ProfileResultFindingsTitle, name),
                    AppStrings.Format(
                        AppStrings.ProfileResultFindings,
                        string.Join(", ", result.Differences.Select(mod => mod.ModId).Select(
                            Namer(PlanModIds(result.Plan).Concat(result.Differences.Select(mod => mod.ModId)))))) + suffix);
                break;
            case ProfileSwitchOutcome.SwitchedUnconfirmed:
                SetResult(StatusTone.Success, AppStrings.Format(AppStrings.ProfileResultSwitchedTitle, name), AppStrings.ProfileResultUnconfirmed + suffix);
                break;
            case ProfileSwitchOutcome.Cancelled:
                SetResult(StatusTone.Neutral, AppStrings.ProfileResultCancelledTitle, AppStrings.ProfileNothingChanged + suffix);
                break;
            case ProfileSwitchOutcome.NotOffered:
                SetResult(
                    StatusTone.Warning,
                    AppStrings.ProfileResultNotStartedTitle,
                    AvailabilityText(result.Plan, withConflicts: false) + " " + AppStrings.ProfileNothingChanged
                        + ConflictsInTheWay(result.Plan.CheckFailure));
                break;
            case ProfileSwitchOutcome.PackagesUnavailable:
                SetResult(StatusTone.Warning, AppStrings.ProfileResultNotStartedTitle, AppStrings.ProfileResultPackages);
                break;
            case ProfileSwitchOutcome.BusyElsewhere:
                SetResult(StatusTone.Warning, AppStrings.ProfileResultNotStartedTitle, AppStrings.ProfileSwitchRunningElsewhere + " " + AppStrings.ProfileNothingChanged);
                break;
            case ProfileSwitchOutcome.RecordUnavailable:
                SetResult(StatusTone.Danger, AppStrings.ProfileResultNotStartedTitle, AppStrings.ProfileResultRecordUnavailable);
                break;
            case ProfileSwitchOutcome.ConfirmationRequired when result.Plan.IsAvailable:
                // Shown as a new confirmation once the switch has ended; no result.
                break;
            case ProfileSwitchOutcome.ConfirmationRequired:
                // "Nothing was changed." comes before the files in the way, which end the text (q97).
                SetResult(
                    StatusTone.Warning,
                    AppStrings.ProfileResultNotStartedTitle,
                    AvailabilityText(result.Plan, withConflicts: false) + " " + AppStrings.ProfileNothingChanged
                        + AvailabilityConflicts(result.Plan));
                break;
            case ProfileSwitchOutcome.PlanChanged when !result.GameWasChanged:
                // Before or by the transaction (InstallationOutcome.PlanChanged): nothing was changed.
                SetResult(StatusTone.Warning, AppStrings.ProfileResultNotStartedTitle, AppStrings.ProfileResultPlanChanged + suffix);
                break;
            case ProfileSwitchOutcome.PlanChanged:
                // The transaction committed; the records read afterwards were changed by something else.
                SetResult(
                    StatusTone.Warning,
                    AppStrings.Format(AppStrings.ProfileResultChangedAfterTitle, name),
                    AppStrings.Format(
                        AppStrings.ProfileResultChangedAfter,
                        result.After is { } after
                            ? ChangedAfterText(result.Plan, after)
                            : AppStrings.InstallationRecordsUnavailable) + suffix);
                break;
            case ProfileSwitchOutcome.SwitchFailed:
                ShowSwitchFailed(result, suffix);
                break;
            default:
                throw new InvalidOperationException($"Unsupported switch outcome {result.Outcome}.");
        }
    }

    /// <summary>
    /// The switch's one transaction did not commit (ADR 0013, phase 3), so the game is never half
    /// switched: it changed nothing, was rolled back, or needs recovery. Every outcome of the
    /// transaction is named, and an unknown one throws instead of falling into a default tone
    /// (phase 2 decision 21). After an unexpected exception nothing is known, so nothing is claimed.
    /// </summary>
    private void ShowSwitchFailed(ProfileSwitchResult result, string suffix)
    {
        if (result.ExceptionType is not null || result.Batch is not { } batch)
        {
            // Whether the transaction committed is unknown, so the title claims neither outcome.
            SetResult(StatusTone.Danger, AppStrings.ProfileResultNotFinishedTitle, AppStrings.ProfileResultFailedUnknown + suffix);
            _pointsToRecovery = true;
            return;
        }

        var message = InstallationPathTexts.WithPatcherConflictNotes(InstallationResultTexts.Message(batch), batch.Conflicts);
        // The files in the way end the text, one per line (q84, L-d).
        suffix += ConflictsInTheWay(batch);
        switch (batch.Outcome)
        {
            case InstallationOutcome.RecoveryRequired:
                SetResult(
                    StatusTone.Danger,
                    AppStrings.ProfileResultNotAppliedTitle,
                    AppStrings.Format(AppStrings.ProfileResultRecoveryRequired, message) + suffix);
                _pointsToRecovery = true;
                break;
            case InstallationOutcome.RolledBack:
                SetResult(
                    StatusTone.Warning,
                    AppStrings.ProfileResultNotAppliedTitle,
                    AppStrings.Format(AppStrings.ProfileResultRolledBack, message) + suffix);
                break;
            case InstallationOutcome.Rejected:
            case InstallationOutcome.Busy:
            case InstallationOutcome.Conflict:
            case InstallationOutcome.Cancelled:
            case InstallationOutcome.PlanChanged:
                // Refused before the transaction changed anything.
                SetResult(
                    StatusTone.Warning,
                    AppStrings.ProfileResultNotAppliedTitle,
                    AppStrings.Format(AppStrings.ProfileResultRefused, message) + suffix);
                break;
            case InstallationOutcome.Succeeded:
                throw new InvalidOperationException("A committed switch transaction is not a failed switch.");
            default:
                throw new InvalidOperationException($"Unsupported installation outcome {batch.Outcome}.");
        }
    }

    /// <summary>
    /// After a committed transaction whose records were changed by something else: the switch's own
    /// progress and the mods others added, named together so that equal names are told apart.
    /// </summary>
    private string ChangedAfterText(ProfileSwitchPlan plan, IReadOnlyList<ProfileEntry> after)
    {
        var title = Namer(PlanModIds(plan).Concat(after.Select(entry => entry.ModId)));
        return ProgressSummary(plan.Before, plan.Request.Target, after, title) + AlsoInstalled(plan, after, title);
    }

    /// <summary>"n of m changes were made. Done: … Not done: …", computed from the records, never from a counter.</summary>
    private string ProgressSummary(
        IReadOnlyList<ProfileEntry> before,
        IReadOnlyList<ProfileEntry> target,
        IReadOnlyList<ProfileEntry> current,
        Func<string, string>? title = null)
    {
        title ??= Namer(before.Concat(target).Concat(current).Select(entry => entry.ModId));
        var from = before.ToDictionary(entry => entry.ModId, StringComparer.Ordinal);
        var to = target.ToDictionary(entry => entry.ModId, StringComparer.Ordinal);
        var now = current.ToDictionary(entry => entry.ModId, StringComparer.Ordinal);
        var changed = from.Keys.Union(to.Keys, StringComparer.Ordinal)
            .Where(id => !Equals(from.GetValueOrDefault(id), to.GetValueOrDefault(id)))
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
        var done = changed.Where(id => Equals(now.GetValueOrDefault(id), to.GetValueOrDefault(id))).ToList();
        var open = changed.Except(done, StringComparer.Ordinal).ToList();
        return AppStrings.Format(
            AppStrings.ProfileProgressSummary,
            done.Count,
            changed.Count,
            done.Count == 0 ? AppStrings.ProfileNone : string.Join(", ", done.Select(title)),
            open.Count == 0 ? AppStrings.ProfileNone : string.Join(", ", open.Select(title)));
    }

    /// <summary>
    /// The mods installed now that were neither installed before nor part of the target: added by
    /// someone else after the commit. The progress summary covers only the switch's own changes.
    /// </summary>
    private static string AlsoInstalled(ProfileSwitchPlan plan, IReadOnlyList<ProfileEntry> after, Func<string, string> title)
    {
        var known = plan.Before.Concat(plan.Request.Target).Select(entry => entry.ModId).ToHashSet(StringComparer.Ordinal);
        var others = after.Select(entry => entry.ModId).Where(id => !known.Contains(id)).Order(StringComparer.Ordinal).ToList();
        return others.Count == 0 ? string.Empty : " " + AppStrings.Format(AppStrings.ProfileResultAlsoInstalled, string.Join(", ", others.Select(title)));
    }

    private string PlanTitleFor(ProfileSwitchPlan plan)
    {
        var name = plan.Request.ProfileName ?? AppStrings.ProfileEarlierMods;
        if (!plan.IsAvailable)
        {
            return plan.Availability == ProfileSwitchAvailability.NothingToChange
                ? AppStrings.Format(AppStrings.ProfileAlreadyMatchesTitle, name)
                : AppStrings.ProfilePlanBlockedTitle;
        }

        return AppStrings.Format(
            plan.Request.Origin switch
            {
                ProfileSwitchOrigin.Finish => AppStrings.ProfileFinishConfirmTitle,
                ProfileSwitchOrigin.Undo => AppStrings.ProfileUndoConfirmTitle,
                _ => AppStrings.ProfileConfirmTitle
            },
            _gameTitle,
            name);
    }

    /// <param name="withConflicts">
    /// False when more text follows: the files in the way are then appended by the caller after it,
    /// because a list of paths always ends the text (q84, L-d).
    /// </param>
    private string AvailabilityText(ProfileSwitchPlan plan, bool withConflicts = true)
    {
        var title = Namer(PlanModIds(plan));
        return AvailabilityText(plan, title) + (withConflicts ? AvailabilityConflicts(plan) : string.Empty);
    }

    /// <summary>The files in the way of a plan whose install check failed, as <see cref="ConflictsInTheWay"/>; else empty.</summary>
    private static string AvailabilityConflicts(ProfileSwitchPlan plan) =>
        plan.Availability == ProfileSwitchAvailability.InstallCheckFailed ? ConflictsInTheWay(plan.CheckFailure) : string.Empty;

    /// <summary>" In the way:" and the first five conflict paths, one per line; empty without conflicts.</summary>
    private static string ConflictsInTheWay(InstallationResult? result) =>
        result is { Conflicts.Count: > 0 } conflicts
            ? " " + AppStrings.Format(
                AppStrings.ProfileStepConflicts,
                AppStrings.Lines(conflicts.Conflicts.Take(5).Select(InstallationPathTexts.Path)))
            : string.Empty;

    /// <summary>The changes whose checked package has preloader patcher files, in the plan's order.</summary>
    private static IEnumerable<string> PatcherModIds(ProfileSwitchPlan plan) =>
        plan.Changes
            .Select(change => change.ModId)
            .Where(modId => plan.CheckedPackages.Any(package =>
                string.Equals(package.ModId, modId, StringComparison.Ordinal) && package.PreloaderPatcherFiles > 0));

    private string AvailabilityText(ProfileSwitchPlan plan, Func<string, string> title) => plan.Availability switch
    {
        ProfileSwitchAvailability.NothingToChange => AppStrings.ProfileNothingToChange,
        ProfileSwitchAvailability.InvalidTarget => AppStrings.ProfileInvalidTarget,
        ProfileSwitchAvailability.RecordsUnavailable => AppStrings.InstallationRecordsUnavailable,
        ProfileSwitchAvailability.GameUnavailable => AppStrings.ProfileGameUnavailable,
        ProfileSwitchAvailability.SignedCatalogRequired => CatalogRequiredText(plan.CatalogLoad),
        ProfileSwitchAvailability.NotVerified => AppStrings.Format(
            AppStrings.ProfileNotVerified, string.Join(", ", plan.Blocked.Select(mod => title(mod.ModId)))),
        ProfileSwitchAvailability.BlockedByFiles => AppStrings.Format(
            AppStrings.ProfileBlockedByFiles, string.Join(", ", plan.Blocked.Select(mod => title(mod.ModId)))),
        ProfileSwitchAvailability.ReleasesUnavailable => AppStrings.Format(
            AppStrings.ProfileReleasesUnavailable, string.Join("; ", plan.Unavailable.Select(entry => UnavailableText(entry, title)))),
        ProfileSwitchAvailability.InstallCheckFailed => plan.CheckFailureModId is { } modId
            ? AppStrings.Format(AppStrings.ProfileInstallCheckFailed, title(modId), CheckFailureMessage(plan))
            : AppStrings.Format(AppStrings.ProfileBatchCheckFailed, CheckFailureMessage(plan)),
        _ => AppStrings.ProfileSwitchHelp
    };

    /// <summary>
    /// Why a switch that installs mods has no signed catalog after it tried to load one (owner
    /// decision D4): a load that failed says why and that Check for Updates loads it again; a
    /// catalog that is not signed, or no configured source, cannot authorize installation.
    /// </summary>
    private static string CatalogRequiredText(Launcher.Core.Catalog.CatalogLoadResult? load) =>
        load is { Status: Launcher.Core.Catalog.CatalogLoadStatus.Failed or Launcher.Core.Catalog.CatalogLoadStatus.CachedAfterFailure }
            ? AppStrings.Format(AppStrings.ProfileCatalogLoadFailed, CatalogTexts.CatalogFailureText(load.Failure))
            : AppStrings.ProfileSignedCatalogRequired;

    /// <summary>The advance check's own message; a changed plan gets the launcher's explanation (every outcome named).</summary>
    private static string CheckFailureMessage(ProfileSwitchPlan plan) =>
        plan.CheckFailure is { } check
            ? InstallationPathTexts.WithPatcherConflictNotes(InstallationResultTexts.Message(check), check.Conflicts)
            : string.Empty;

    private static string UnavailableText(UnavailableProfileEntry entry, Func<string, string> title) => AppStrings.Format(
        entry.Reason switch
        {
            ProfileEntryUnavailableReason.PackageDiffers => AppStrings.ProfileUnavailablePackage,
            ProfileEntryUnavailableReason.NotEligible => AppStrings.ProfileUnavailableNotEligible,
            _ => AppStrings.ProfileUnavailableNotListed
        },
        title(entry.Entry.ModId),
        entry.Entry.Version);

    private static ProfileBlockedRow BlockedLine(BlockedProfileMod mod, Func<string, string> title)
    {
        var files = mod.Report.Findings.Select(InstallationPathTexts.Path).ToList();
        // The files as separate elements (q92; q84 L-d): a file name can contain ", " and look-alike
        // bullets, and no file row depends on a line break.
        const int Shown = VerificationReportViewModel.MaxFindingsShown;
        return files.Count == 0
            ? new(AppStrings.Format(AppStrings.ProfileBlockedLine, title(mod.ModId), AppStrings.ProfileBlockedNotCompared), [], null)
            : new(
                AppStrings.Format(AppStrings.ProfileBlockedFilesLine, title(mod.ModId)),
                files.Take(Shown).ToList(),
                files.Count > Shown ? AppStrings.Format(AppStrings.ListMore, files.Count - Shown) : null);
    }

    private static ProfileChangeRow ChangeRow(ProfileChange change, Func<string, string> title) => change.Kind switch
    {
        ProfileChangeKind.Remove => new(title(change.ModId), AppStrings.Format(AppStrings.ModVersion, change.Current!.Version), AppStrings.ProfileChangeRemove, StatusTone.Warning),
        ProfileChangeKind.Add => new(title(change.ModId), AppStrings.Format(AppStrings.ModVersion, change.Target!.Version), AppStrings.ProfileChangeInstall, StatusTone.Info),
        ProfileChangeKind.Update => new(
            title(change.ModId),
            AppStrings.Format(AppStrings.ProfileChangeFromTo, change.Current!.Version, change.Target!.Version),
            AppStrings.Format(AppStrings.ProfileChangeUpdate, change.Target.Version),
            StatusTone.Info),
        ProfileChangeKind.Downgrade => new(
            title(change.ModId),
            AppStrings.Format(AppStrings.ProfileChangeFromTo, change.Current!.Version, change.Target!.Version),
            AppStrings.Format(AppStrings.ProfileChangeDowngrade, change.Target.Version),
            StatusTone.Warning),
        _ => new(
            title(change.ModId),
            AppStrings.Format(AppStrings.ModVersion, change.Target!.Version),
            AppStrings.Format(AppStrings.ProfileChangeReplace, change.Target.Version),
            StatusTone.Warning)
    };

    private static string NameEntries(IReadOnlyList<ProfileEntry> entries, Func<string, string> title) =>
        string.Join(", ", entries.Select(entry => AppStrings.Format(AppStrings.ProfileEntryName, title(entry.ModId), entry.Version)));

    /// <summary>Every mod a plan's texts may name: before, target, changes, blocked, unavailable, not restorable, check failure.</summary>
    private static IEnumerable<string> PlanModIds(ProfileSwitchPlan plan) =>
        plan.Before.Select(entry => entry.ModId)
            .Concat(plan.Request.Target.Select(entry => entry.ModId))
            .Concat(plan.Changes.Select(change => change.ModId))
            .Concat(plan.Blocked.Select(mod => mod.ModId))
            .Concat(plan.Unavailable.Select(entry => entry.Entry.ModId))
            .Concat(plan.NotRestorable.Select(entry => entry.ModId))
            .Concat(plan.CheckFailureModId is { } modId ? [modId] : []);

    /// <summary>
    /// How the mods of one text (a plan, a note, a result) are named (owner decision D5; security
    /// review LOW-2, 2026-12-05). The live signed catalog's name is shown as it is. A name kept in
    /// the profiles file is shown with the mod ID ("Name (mod-id)"), because that file can be
    /// changed outside the launcher and the name is not verified. A mod with no known name is shown
    /// by its ID. When two different mods of the same text would look the same (equal after NFKC
    /// and case folding), both are shown with their IDs. Display text only, never used for matching.
    /// </summary>
    private Func<string, string> Namer(IEnumerable<string> modIds)
    {
        var known = new Dictionary<string, (string? Name, bool Signed)>(StringComparer.Ordinal);
        foreach (var modId in modIds)
        {
            known.TryAdd(modId, KnownName(modId));
        }

        var ambiguous = known
            .GroupBy(pair => LooksLike(pair.Value.Name ?? pair.Key), StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .SelectMany(group => group.Select(pair => pair.Key))
            .ToHashSet(StringComparer.Ordinal);
        return modId => Display(
            modId,
            known.TryGetValue(modId, out var name) ? name : KnownName(modId),
            ambiguous.Contains(modId));
    }

    /// <summary>The live signed catalog's name, else the kept name; null when neither is known.</summary>
    private (string? Name, bool Signed) KnownName(string modId)
    {
        string? signed;
        try
        {
            signed = _signedCatalogTitle(modId);
        }
#pragma warning disable CA1031 // A name is display only; the kept name or the ID is shown instead.
        catch (Exception)
#pragma warning restore CA1031
        {
            signed = null;
        }

        if (signed is not null)
        {
            // Listed by the signed catalog: its name is used even when it equals the ID; a kept name never replaces it.
            return (signed, true);
        }

        return _loaded?.ModNames is { } names && names.TryGetValue(modId, out var kept) ? (kept, false) : (null, false);
    }

    private static string Display(string modId, (string? Name, bool Signed) known, bool ambiguous) =>
        known.Name is not { } name || string.Equals(name, modId, StringComparison.Ordinal)
            ? modId
            : known.Signed && !ambiguous
                ? name
                : AppStrings.Format(AppStrings.ProfileModNameWithId, name, modId);

    /// <summary>What two names are compared by when deciding whether they look the same.</summary>
    private static string LooksLike(string name)
    {
        try
        {
            return name.Normalize(NormalizationForm.FormKC).ToUpperInvariant();
        }
        catch (ArgumentException)
        {
            // A string that cannot be normalized is compared as it is.
            return name.ToUpperInvariant();
        }
    }

    private static string WriteErrorText(ProfileWriteResult result) => result.Outcome switch
    {
        ProfileWriteOutcome.InvalidName => result.NameError switch
        {
            ProfileNameError.TooLong => AppStrings.ProfileNameTooLong,
            ProfileNameError.InvalidCharacter => AppStrings.ProfileNameInvalidCharacter,
            ProfileNameError.DoubleSpace => AppStrings.ProfileNameDoubleSpace,
            ProfileNameError.NeedsLetterOrDigit => AppStrings.ProfileNameNeedsLetterOrDigit,
            _ => AppStrings.ProfileNameEmpty
        },
        ProfileWriteOutcome.NameTaken => AppStrings.ProfileNameTaken,
        ProfileWriteOutcome.LimitReached => AppStrings.ProfileLimitReached,
        ProfileWriteOutcome.InvalidEntries => AppStrings.ProfileInvalidEntries,
        ProfileWriteOutcome.Conflict => AppStrings.ProfileConflict,
        ProfileWriteOutcome.NotFound => AppStrings.ProfileNotFound,
        ProfileWriteOutcome.RecordsUnavailable => AppStrings.ProfileRecordsUnavailableWrite,
        _ => AppStrings.ProfileStoreWriteFailed
    };

    private static string FormatSize(long bytes) => bytes >= 1024 * 1024
        ? AppStrings.Format(AppStrings.ProfileSizeMegabytes, Math.Round(bytes / 1048576.0, 1))
        : AppStrings.Format(AppStrings.ProfileSizeKilobytes, Math.Max(1, (long)Math.Ceiling(bytes / 1024.0)));

    private void SetResult(StatusTone tone, string title, string message)
    {
        _resultTone = tone;
        _resultTitle = title;
        _resultMessage = message;
    }

    private void OnGateChanged()
    {
        if (_gate?.BlocksGameActionsFor(_gameId) == true && _phase == Phase.Confirming)
        {
            // A confirmation that can no longer be acted on is withdrawn, not left inert.
            _phase = Phase.Idle;
            _plan = null;
        }

        NotifyStateChanged();
    }

    private void OnProgress(ProfileSwitchProgress progress)
    {
        if (_phase != Phase.Running)
        {
            return;
        }

        _progress = progress;
        NotifyStateChanged();
    }

    private void OnPlanProgress(ProfileSwitchProgress progress)
    {
        if (_phase != Phase.Planning)
        {
            return;
        }

        _loadingCatalog = progress.Phase == ProfileSwitchPhase.LoadingCatalog;
        NotifyStateChanged();
    }

    private void EndOperation(IDisposable? operation)
    {
        try
        {
            operation?.Dispose();
        }
#pragma warning disable CA1031 // A failing listener must not leave this section busy; the gate has already changed its state.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("A game-change listener failed with {ExceptionType}", exception.GetType().FullName);
        }
        finally
        {
            NotifyStateChanged();
        }
    }

    private void NotifyStateChanged()
    {
        foreach (var property in StateProperties)
        {
            OnPropertyChanged(property);
        }

        foreach (var row in _rows)
        {
            row.Notify();
        }
    }

    /// <summary>Progress of planning (loading the catalog, checking), possibly reported off the UI thread.</summary>
    private sealed class PlanProgress(GameProfilesViewModel owner) : IProgress<ProfileSwitchProgress>
    {
        public void Report(ProfileSwitchProgress value)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                owner.OnPlanProgress(value);
            }
            else
            {
                Dispatcher.UIThread.Post(() => owner.OnPlanProgress(value));
            }
        }
    }

    /// <summary>Progress is reported by the service, possibly off the UI thread.</summary>
    private sealed class SwitchProgress(GameProfilesViewModel owner) : IProgress<ProfileSwitchProgress>
    {
        public void Report(ProfileSwitchProgress value)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                owner.OnProgress(value);
            }
            else
            {
                Dispatcher.UIThread.Post(() => owner.OnProgress(value));
            }
        }
    }
}
