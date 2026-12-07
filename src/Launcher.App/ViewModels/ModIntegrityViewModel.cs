using System.Windows.Input;
using Avalonia.Threading;
using Launcher.App.Resources;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.ViewModels;

/// <summary>One count of a verification result, shown as a status badge.</summary>
public sealed record VerificationCountRow(string Text, StatusTone Tone);

/// <summary>
/// One file or folder that is not intact, or one conflict. <paramref name="Path"/> is relative to
/// its root, neutralized and isolated as left-to-right text; <paramref name="RootLabel"/> names the
/// root ("Preloader patcher:", "Plugin:") and is shown as its own element, so no path can imitate
/// it. It is empty for the loader's rows, whose paths are relative to the game folder.
/// </summary>
public sealed record VerificationFindingRow(string Path, string StateText, StatusTone Tone, string RootLabel = "")
{
    public bool HasRootLabel => RootLabel.Length > 0;

    /// <summary>The path's grid column: after the label, or from the left edge for a row without one (q92).</summary>
    public int PathColumn => HasRootLabel ? 1 : 0;

    public int PathColumnSpan => HasRootLabel ? 1 : 2;
}

/// <summary>
/// A verification result as display text: a headline, the counts per class and the list of what
/// is not intact. It is immutable and only presents what the verification service reported.
/// </summary>
public sealed class VerificationReportViewModel
{
    public const int MaxFindingsShown = 12;

    private VerificationReportViewModel(
        StatusTone tone,
        string title,
        string message,
        IReadOnlyList<VerificationCountRow> counts,
        IReadOnlyList<VerificationFindingRow> findings,
        int hiddenFindings)
    {
        Tone = tone;
        Title = title;
        Message = message;
        Counts = counts;
        Findings = findings;
        MoreFindingsText = hiddenFindings > 0
            ? AppStrings.Count(hiddenFindings, null, AppStrings.VerifyMoreFindingsOne, AppStrings.VerifyMoreFindingsMany)
            : string.Empty;
    }

    public StatusTone Tone { get; }
    public string Title { get; }
    public string Message { get; }
    public IReadOnlyList<VerificationCountRow> Counts { get; }
    public bool HasCounts => Counts.Count > 0;
    public IReadOnlyList<VerificationFindingRow> Findings { get; }
    public bool HasFindings => Findings.Count > 0;
    public string MoreFindingsText { get; }
    public bool HasMoreFindings => MoreFindingsText.Length > 0;

    /// <param name="isLoader">True for the loader, whose "not installed" means "not installed by Cryostation".</param>
    public static VerificationReportViewModel For(InstallationVerificationReport report, bool isLoader)
    {
        ArgumentNullException.ThrowIfNull(report);
        return report.Status switch
        {
            VerificationStatus.Intact => new VerificationReportViewModel(
                StatusTone.Success,
                AppStrings.VerifyIntactTitle,
                IntactMessage(report),
                CountRows(report),
                [],
                0),
            VerificationStatus.Damaged => new VerificationReportViewModel(
                StatusTone.Warning,
                AppStrings.VerifyDamagedTitle,
                AppStrings.Format(AppStrings.VerifyDamagedMessage, report.NotIntactCount, TotalCount(report)),
                CountRows(report),
                report.Findings.Take(MaxFindingsShown).Select(finding => FindingRow(finding, labelPlugins: !isLoader)).ToList(),
                Math.Max(0, report.Findings.Count - MaxFindingsShown)),
            VerificationStatus.NotInstalled => Plain(
                StatusTone.Neutral,
                AppStrings.VerifyNothingTitle,
                isLoader ? AppStrings.VerifyLoaderNotManagedMessage : AppStrings.VerifyNotInstalledMessage),
            VerificationStatus.Busy => Plain(StatusTone.Warning, AppStrings.VerifyBusyTitle, AppStrings.VerifyBusyMessage),
            VerificationStatus.RecoveryPending => Plain(
                StatusTone.Warning, AppStrings.VerifyRecoveryTitle, AppStrings.VerifyRecoveryMessage),
            VerificationStatus.TargetRejected => Plain(
                StatusTone.Danger, AppStrings.VerifyTargetRejectedTitle, AppStrings.VerifyTargetRejectedMessage),
            VerificationStatus.Cancelled => Plain(
                StatusTone.Neutral, AppStrings.VerifyCancelledTitle, AppStrings.VerifyNothingChangedMessage),
            _ => Failed()
        };
    }

    /// <summary>
    /// "Verify files" from an interrupted-repair notice found an unfinished operation: the user is
    /// told how to finish it. A one-transaction repair (note format 2) is finished or undone by
    /// "Recover now"; a two-step repair of an earlier version by installing the mod again, which
    /// completes or rolls back that operation first.
    /// </summary>
    public static VerificationReportViewModel RecoveryAfterInterruptedRepair(string modTitle, bool oneTransaction) =>
        Plain(
            StatusTone.Warning,
            AppStrings.VerifyRecoveryTitle,
            AppStrings.Format(
                oneTransaction ? AppStrings.VerifyRecoveryAfterOneTransactionRepairMessage : AppStrings.VerifyRecoveryAfterRepairMessage,
                modTitle));

    /// <summary>The check itself failed unexpectedly; nothing is known and nothing was changed.</summary>
    public static VerificationReportViewModel Failed() =>
        Plain(StatusTone.Danger, AppStrings.VerifyUnavailableTitle, AppStrings.VerifyUnavailableMessage);

    private static VerificationReportViewModel Plain(StatusTone tone, string title, string message) =>
        new(tone, title, message, [], [], 0);

    private static int TotalCount(InstallationVerificationReport report) =>
        report.Files.Total + report.Folders.Total + report.OriginalBackups.Total;

    private static string IntactMessage(InstallationVerificationReport report)
    {
        var files = AppStrings.Count(report.Files.Total, null, AppStrings.VerifyFileCountOne, AppStrings.VerifyFileCountMany);
        if (report.OriginalBackups.Total > 0)
        {
            return AppStrings.Format(
                AppStrings.VerifyIntactLoaderMessage,
                files,
                AppStrings.Count(
                    report.OriginalBackups.Total, null, AppStrings.VerifyBackupCountOne, AppStrings.VerifyBackupCountMany));
        }

        return report.Folders.Total > 0
            ? AppStrings.Format(
                AppStrings.VerifyIntactFoldersMessage,
                files,
                AppStrings.Count(report.Folders.Total, null, AppStrings.VerifyFolderCountOne, AppStrings.VerifyFolderCountMany))
            : AppStrings.Format(AppStrings.VerifyIntactMessage, files);
    }

    /// <summary>The four file classes always; folders and saved originals only where something is wrong.</summary>
    private static List<VerificationCountRow> CountRows(InstallationVerificationReport report)
    {
        var rows = new List<VerificationCountRow>
        {
            new(AppStrings.Format(AppStrings.VerifyCountIntact, report.Files.Intact), StatusTone.Success),
            new(
                AppStrings.Format(AppStrings.VerifyCountModified, report.Files.Modified),
                report.Files.Modified > 0 ? StatusTone.Warning : StatusTone.Neutral),
            new(
                AppStrings.Format(AppStrings.VerifyCountMissing, report.Files.Missing),
                report.Files.Missing > 0 ? StatusTone.Warning : StatusTone.Neutral),
            new(
                AppStrings.Format(AppStrings.VerifyCountUnexpected, report.Files.Unexpected),
                report.Files.Unexpected > 0 ? StatusTone.Danger : StatusTone.Neutral)
        };
        if (report.Folders.Missing > 0)
        {
            rows.Add(new(AppStrings.Format(AppStrings.VerifyCountFoldersMissing, report.Folders.Missing), StatusTone.Warning));
        }

        if (report.Folders.Unexpected + report.Folders.Modified > 0)
        {
            rows.Add(new(
                AppStrings.Format(AppStrings.VerifyCountFoldersUnexpected, report.Folders.Unexpected + report.Folders.Modified),
                StatusTone.Danger));
        }

        if (report.OriginalBackups.NotIntact > 0)
        {
            rows.Add(new(
                AppStrings.Format(AppStrings.VerifyCountBackupsNotIntact, report.OriginalBackups.NotIntact),
                StatusTone.Danger));
        }

        return rows;
    }

    /// <param name="labelPlugins">
    /// True for a mod's report, whose plugin paths are labelled "Plugin:"; false for the loader's,
    /// whose paths are relative to the game folder and stay unlabelled.
    /// </param>
    private static VerificationFindingRow FindingRow(VerificationFinding finding, bool labelPlugins)
    {
        var state = finding.State switch
        {
            VerifiedItemState.Missing => finding.Item == VerifiedItemKind.CreatedFolder
                ? AppStrings.VerifyStateFolderMissing
                : AppStrings.VerifyStateMissing,
            VerifiedItemState.Modified => finding.Detail == VerificationDetail.Replaced
                ? AppStrings.VerifyStateReplaced
                : AppStrings.VerifyStateChanged,
            _ => finding.Detail switch
            {
                VerificationDetail.Link => AppStrings.VerifyStateLink,
                VerificationDetail.HardLinked => AppStrings.VerifyStateHardLinked,
                VerificationDetail.InUse => AppStrings.VerifyStateInUse,
                VerificationDetail.Replaced => AppStrings.VerifyStateFolderReplaced,
                VerificationDetail.WrongKind => finding.Item == VerifiedItemKind.CreatedFolder
                    ? AppStrings.VerifyStateFileInPlaceOfFolder
                    : AppStrings.VerifyStateFolderInPlaceOfFile,
                _ => AppStrings.VerifyStateUnreadable
            }
        };
        return new VerificationFindingRow(
            InstallationPathTexts.Shown(finding.Path),
            finding.Item == VerifiedItemKind.OriginalBackup ? AppStrings.Format(AppStrings.VerifyStateSavedOriginal, state) : state,
            finding.State == VerifiedItemState.Unexpected ? StatusTone.Danger : StatusTone.Warning,
            InstallationPathTexts.RootLabel(finding.Base, labelPlugins));
    }
}

/// <summary>
/// "Verify files" and "Repair" for the installed mods of one game. One mod at a time is the
/// subject: its verification result stays visible, with the repair offer when the result allows
/// one. It only presents: the comparison is made by the read-only verification service, and a
/// repair by the Core repair service, which applies one batch transaction (ADR 0013). It lives as
/// long as the game's view model, so a result survives navigation and the rebuilding of the rows.
/// </summary>
public sealed class ModIntegrityViewModel : ObservableObject
{
    private const int MaxBlockingFilesNamed = 5;

    private static readonly string[] StateProperties =
    [
        nameof(IsVisible), nameof(SubjectTitle), nameof(SubjectDetail), nameof(CanVerify), nameof(VerifyHelp),
        nameof(IsVerifying), nameof(IsRepairing), nameof(IsBusy), nameof(BusyText), nameof(Report), nameof(HasReport),
        nameof(ShowRepair), nameof(CanRequestRepair), nameof(RepairHelp), nameof(ShowRepairConfirmation),
        nameof(RepairConfirmationText), nameof(CanConfirmRepair), nameof(ConfirmRepairHelp), nameof(CanCancelRepairRun),
        nameof(HasRepairResult), nameof(RepairResultTone), nameof(RepairResultTitle), nameof(RepairResultMessage),
        nameof(CanClose)
    ];

    private readonly string _gameId;
    private readonly string _gameTitle;
    private readonly Func<string?> _rootPath;
    private readonly IInstallationVerificationService? _verification;
    private readonly IModRepairService? _repair;
    private readonly Func<bool> _canUseRecords;
    private readonly Func<string> _recordsUnavailableReason;
    private readonly GameChangeGate? _gate;
    private readonly ILogger _logger;
    private readonly IRepairRecordStore? _repairRecords;
    private readonly Func<bool> _isGameRunning;
    private readonly HashSet<string> _hiddenForSession = new(StringComparer.Ordinal);
    private IReadOnlyList<InterruptedRepairNoticeViewModel> _interruptedRepairs = [];
    private Phase _phase = Phase.Idle;
    private InstalledModInfo? _subject;
    private string _subjectTitle = string.Empty;
    private InstallationVerificationReport? _result;
    private VerificationReportViewModel? _report;
    private ModRepairOffer? _offer;
    private ModRepairStep _step;
    // The result shown now tells the user to use "Recover now" (ADR 0013, O7).
    private bool _pointsToRecovery;

    /// <summary>
    /// Raised on the UI thread after a result was shown that tells the user to use "Recover now"
    /// on this page: a repair that needs recovery, or the check of a one-change repair that is
    /// still recorded. The owner brings the recovery banner into view.
    /// </summary>
    public event EventHandler? RecoveryPointedTo;
    private CancellationTokenSource? _repairCancellation;
    private string? _repairResultTitle;
    private string _repairResultMessage = string.Empty;

    /// <summary>
    /// The files of the repair result, one per line (<see cref="NameFiles"/>), kept apart from the
    /// sentences so that a sentence added later (cleanup, note left) still comes before the list,
    /// which always ends the message (q97).
    /// </summary>
    private string _repairResultList = string.Empty;
    private StatusTone _repairResultTone = StatusTone.Neutral;

    /// <param name="rootPath">The game's registered folder, or null while none is available.</param>
    /// <param name="verification">The verification service, or null when this run cannot read installation records.</param>
    /// <param name="repair">The repair service, or null when this run cannot change game files.</param>
    /// <param name="canUseRecords">False while the game folder or the ownership records cannot be used.</param>
    /// <param name="recordsUnavailableReason">Why <paramref name="canUseRecords"/> is false.</param>
    /// <param name="gate">
    /// Keeps a verification or repair and the other game-changing actions out of each other's way.
    /// This view model lives as long as the gate.
    /// </param>
    /// <param name="repairRecords">
    /// The notes of repairs that ended with the launcher (UML-F5a), or null when this run keeps none.
    /// </param>
    /// <param name="isGameRunning">
    /// True while the launcher's own status shows the game starting or running; no repair starts
    /// then, as no profile switch does.
    /// </param>
    public ModIntegrityViewModel(
        string gameId,
        string gameTitle,
        Func<string?> rootPath,
        IInstallationVerificationService? verification,
        IModRepairService? repair,
        Func<bool> canUseRecords,
        Func<string> recordsUnavailableReason,
        GameChangeGate? gate,
        ILogger logger,
        IRepairRecordStore? repairRecords = null,
        Func<bool>? isGameRunning = null)
    {
        _repairRecords = repairRecords;
        _isGameRunning = isGameRunning ?? (() => false);
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        ArgumentException.ThrowIfNullOrEmpty(gameTitle);
        ArgumentNullException.ThrowIfNull(rootPath);
        ArgumentNullException.ThrowIfNull(canUseRecords);
        ArgumentNullException.ThrowIfNull(recordsUnavailableReason);
        ArgumentNullException.ThrowIfNull(logger);
        _gameId = gameId;
        _gameTitle = gameTitle;
        _rootPath = rootPath;
        _verification = verification;
        _repair = repair;
        _canUseRecords = canUseRecords;
        _recordsUnavailableReason = recordsUnavailableReason;
        _gate = gate;
        _logger = logger;
        RequestRepairCommand = new RelayCommand(() => _ = RequestRepairAsync());
        ConfirmRepairCommand = new RelayCommand(() => _ = RepairAsync());
        CancelRepairCommand = new RelayCommand(CancelRepair);
        CloseCommand = new RelayCommand(Close);
        if (_gate is not null)
        {
            _gate.Changed += (_, _) => OnGateChanged();
            _gate.GameOperationsChanged += (_, _) => NotifyStateChanged();
        }
    }

    private enum Phase
    {
        Idle,
        Verifying,
        Verified,
        ConfirmingRepair,
        Repairing
    }

    /// <summary>A game without verification: the action is shown disabled with its reason.</summary>
    internal static ModIntegrityViewModel Unavailable(string gameId, string gameTitle) => new(
        gameId,
        gameTitle,
        () => null,
        null,
        null,
        () => false,
        () => AppStrings.VerifyUnavailable,
        null,
        NullLogger.Instance);

    public ICommand RequestRepairCommand { get; }
    public ICommand ConfirmRepairCommand { get; }

    /// <summary>Withdraws an open confirmation, or stops a repair that is still obtaining its package.</summary>
    public ICommand CancelRepairCommand { get; }
    public ICommand CloseCommand { get; }

    /// <summary>True once a mod has been chosen for verification; the panel is shown from then on.</summary>
    public bool IsVisible => _subject is not null;

    public string SubjectTitle => _subjectTitle;

    public string SubjectDetail => _subject is null
        ? string.Empty
        : AppStrings.Format(AppStrings.ModVersion, _subject.Version.ToString());

    public bool IsVerifying => _phase == Phase.Verifying;
    public bool IsRepairing => _phase == Phase.Repairing;
    public bool IsBusy => _phase is Phase.Verifying or Phase.Repairing;

    /// <summary>True when a mod of this game can be verified now.</summary>
    public bool CanVerify => _verification?.SupportsGame(_gameId) == true
        && _rootPath() is not null
        && _canUseRecords()
        && !IsBusy
        && _gate?.BlocksGameActionsFor(_gameId) != true;

    /// <summary>What the action does, or why it is unavailable. Used as tooltip and automation help text.</summary>
    public string VerifyHelp => _verification is null
        ? AppStrings.VerifyUnavailable
        : !_verification.SupportsGame(_gameId)
            ? AppStrings.InstallationUnsupportedGame
            : _rootPath() is null || !_canUseRecords()
                ? _recordsUnavailableReason()
                : _gate?.BlocksGameActionsFor(_gameId) == true && !IsBusy
                    ? _gate.BlockedReasonFor(_gameId)
                    : IsBusy
                        ? AppStrings.VerifyBusyHelp
                        : AppStrings.ModVerifyFilesHelp;

    public string BusyText => _phase switch
    {
        Phase.Verifying => AppStrings.VerifyChecking,
        Phase.Repairing => _step switch
        {
            ModRepairStep.Checking => AppStrings.RepairStepChecking,
            ModRepairStep.FetchingPackage => AppStrings.RepairStepFetching,
            ModRepairStep.Repairing => AppStrings.RepairStepApplying,
            ModRepairStep.Verifying => AppStrings.RepairStepVerifying,
            _ => throw new InvalidOperationException($"Unsupported repair step {_step}.")
        },
        _ => string.Empty
    };

    public VerificationReportViewModel? Report => _report;
    public bool HasReport => _report is not null;

    /// <summary>True when the last verification found damage, so the repair row is shown (enabled or not).</summary>
    public bool ShowRepair => _phase is Phase.Verified or Phase.ConfirmingRepair
        && _result is { Status: VerificationStatus.Damaged };

    public bool CanRequestRepair => _phase == Phase.Verified && CanStartRepair;

    public bool CanConfirmRepair => _phase == Phase.ConfirmingRepair && CanStartRepair;

    /// <summary>Why a repair cannot be confirmed right now, or empty. Used as tooltip and automation help text.</summary>
    public string? ConfirmRepairHelp => CanConfirmRepair ? null : RepairHelp;

    /// <summary>What a repair does, or exactly why it is not offered and what the user can do.</summary>
    public string RepairHelp
    {
        get
        {
            if (_repair is null)
            {
                return AppStrings.InstallationActionsUnavailable;
            }

            if (_rootPath() is null || !_canUseRecords())
            {
                return _recordsUnavailableReason();
            }

            if (_offer is null)
            {
                return AppStrings.RepairNotCheckedHelp;
            }

            if (!_offer.IsAvailable)
            {
                return AvailabilityTextWithFiles(_offer, text => text);
            }

            if (_gate is { IsRemoveAllRunning: true })
            {
                return AppStrings.RemoveAllBlocksActions;
            }

            if (_gate?.IsSwitchRunningElsewhere(_gameId) == true)
            {
                return AppStrings.ProfileSwitchRunningElsewhere;
            }

            if (_isGameRunning())
            {
                return AppStrings.RepairBlockedWhileGameRuns;
            }

            return _gate is { IsGameOperationRunning: true } && !IsBusy
                ? AppStrings.RepairBlockedByGameOperation
                : AppStrings.RepairHelp;
        }
    }

    public bool ShowRepairConfirmation => _phase == Phase.ConfirmingRepair;

    /// <summary>States what the repair will do before it is confirmed.</summary>
    public string RepairConfirmationText
    {
        get
        {
            if (_subject is null || _offer is null)
            {
                return string.Empty;
            }

            var text = AppStrings.Format(
                AppStrings.RepairConfirmation,
                _subjectTitle,
                _offer.Version ?? _subject.Version.ToString(),
                _gameTitle);
            return _offer.PackageDownloaded ? text : text + " " + AppStrings.RepairConfirmationDownload;
        }
    }

    /// <summary>True while a running repair can still be stopped without having changed anything.</summary>
    public bool CanCancelRepairRun => _phase == Phase.Repairing
        && _step is ModRepairStep.Checking or ModRepairStep.FetchingPackage
        && _repairCancellation is { IsCancellationRequested: false };

    public bool HasRepairResult => _repairResultTitle is not null;
    public string RepairResultTitle => _repairResultTitle ?? string.Empty;
    public string RepairResultMessage => _repairResultMessage + _repairResultList;
    public StatusTone RepairResultTone => _repairResultTone;

    public bool CanClose => !IsBusy;

    /// <summary>Repairs of this game that the launcher did not finish because it ended between their steps.</summary>
    public IReadOnlyList<InterruptedRepairNoticeViewModel> InterruptedRepairs => _interruptedRepairs;

    public bool HasInterruptedRepairs => _interruptedRepairs.Count > 0;

    /// <summary>
    /// Looks for repair notes that no running repair holds (read-only). Called when the game's
    /// overview opens, so the first overview after a restart shows them.
    /// </summary>
    internal void ReloadInterruptedRepairs()
    {
        if (_repairRecords is null)
        {
            return;
        }

        InterruptedRepairScan scan;
        try
        {
            scan = _repairRecords.FindInterrupted(_gameId);
        }
#pragma warning disable CA1031 // The notice is information only; a failure is logged by type and shows nothing.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Looking for interrupted repairs of {GameId} failed with {ExceptionType}", _gameId, exception.GetType().FullName);
            scan = InterruptedRepairScan.Unavailable;
        }

        // An unexpected entry that the user dismissed stays hidden until the launcher starts again.
        _interruptedRepairs = scan.Repairs
            .Where(repair => !_hiddenForSession.Contains(repair.Key))
            .Select(repair => new InterruptedRepairNoticeViewModel(this, repair))
            .ToList();
        OnPropertyChanged(nameof(InterruptedRepairs));
        OnPropertyChanged(nameof(HasInterruptedRepairs));
    }

    /// <summary>
    /// "Verify files" of a notice: the normal read-only verification of that mod, shown in the
    /// file-check panel. Once the files were compared, or the records show the mod is no longer
    /// installed, the panel says what is true now and the note has done its job: it is removed.
    /// </summary>
    internal async Task VerifyInterruptedAsync(InterruptedRepairNoticeViewModel notice)
    {
        if (notice.Repair.Record is not { } record || !notice.CanVerify
            || !Launcher.Core.Catalog.SemanticVersion.TryParse(record.Version, out var version))
        {
            return;
        }

        await VerifyAsync(
            new InstalledModInfo(_gameId, record.ModId, version),
            notice.ModTitle,
            fromInterruptedRepair: true,
            oneTransactionRepair: record.IsOneTransaction);
        if (_subject?.ModId == record.ModId
            && _result is { } result
            && (result.WasCompared || result.Status == VerificationStatus.NotInstalled))
        {
            Dismiss(notice);
        }
    }

    /// <summary>Removes a notice and its note. Changes no game file.</summary>
    internal void Dismiss(InterruptedRepairNoticeViewModel notice)
    {
        if (_repairRecords is null || !_interruptedRepairs.Contains(notice))
        {
            return;
        }

        if (notice.Repair.IsUnexpectedEntry)
        {
            // Not a note the launcher wrote: it is left alone, and only the message is hidden.
            _hiddenForSession.Add(notice.Repair.Key);
            _interruptedRepairs = _interruptedRepairs.Where(candidate => !ReferenceEquals(candidate, notice)).ToList();
            OnPropertyChanged(nameof(InterruptedRepairs));
            OnPropertyChanged(nameof(HasInterruptedRepairs));
            return;
        }

        bool removed;
        try
        {
            removed = _repairRecords.Dismiss(_gameId, notice.Repair);
        }
#pragma warning disable CA1031 // The notice stays and says so; nothing else depends on the note.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Dismissing an interrupted repair of {GameId} failed with {ExceptionType}", _gameId, exception.GetType().FullName);
            removed = false;
        }

        if (!removed)
        {
            notice.ShowDismissFailed();
            return;
        }

        _interruptedRepairs = _interruptedRepairs.Where(candidate => !ReferenceEquals(candidate, notice)).ToList();
        OnPropertyChanged(nameof(InterruptedRepairs));
        OnPropertyChanged(nameof(HasInterruptedRepairs));
    }

    private bool CanStartRepair => _repair is not null
        && _subject is not null
        && _offer is { IsAvailable: true }
        && _rootPath() is not null
        && _canUseRecords()
        && _gate is not { IsRemoveAllRunning: true }
        && _gate is not { IsGameOperationRunning: true }
        && _gate?.IsSwitchRunningElsewhere(_gameId) != true
        && !_isGameRunning();

    /// <summary>Compares one installed mod with the ownership records. Changes nothing.</summary>
    internal async Task VerifyAsync(InstalledModInfo mod, string title, bool fromInterruptedRepair = false, bool oneTransactionRepair = false)
    {
        ArgumentNullException.ThrowIfNull(mod);
        if (!CanVerify || _verification is null || _rootPath() is not { } rootPath)
        {
            return;
        }

        _subject = mod;
        _subjectTitle = string.IsNullOrEmpty(title) ? mod.ModId : title;
        _result = null;
        _report = null;
        _offer = null;
        _repairResultTitle = null;
        _phase = Phase.Verifying;
        IDisposable? operation = null;
        try
        {
            // Counted before the first await: "Remove all mods" cannot start while the files are compared.
            operation = _gate?.BeginGameOperation(_gameId);
            NotifyStateChanged();
            var result = await _verification.VerifyModAsync(
                new ModVerificationCommand(_gameId, rootPath, mod.ModId),
                CancellationToken.None);
            _result = result;
            _report = fromInterruptedRepair && result.Status == VerificationStatus.RecoveryPending
                ? VerificationReportViewModel.RecoveryAfterInterruptedRepair(_subjectTitle, oneTransactionRepair)
                : VerificationReportViewModel.For(result, isLoader: false);
            _pointsToRecovery = fromInterruptedRepair && oneTransactionRepair && result.Status == VerificationStatus.RecoveryPending;
            if (result.Status == VerificationStatus.Damaged && _repair is not null)
            {
                // Read-only as well: the catalog already loaded, the download list and the records.
                _offer = await _repair.CheckAsync(CommandFor(rootPath, mod, result), result, CancellationToken.None);
            }
        }
#pragma warning disable CA1031 // The failure is shown and logged by type; a verification never leaves the panel busy.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError(
                "Verifying {ModId} for {GameId} failed unexpectedly with {ExceptionType}",
                mod.ModId,
                _gameId,
                exception.GetType().FullName);
            _report ??= VerificationReportViewModel.Failed();
        }
        finally
        {
            _phase = Phase.Verified;
            EndOperation(operation);
        }

        RaiseRecoveryPointedTo();
    }

    /// <summary>After the gate has opened again, so the recovery state can be read and its banner shown.</summary>
    private void RaiseRecoveryPointedTo()
    {
        if (_pointsToRecovery)
        {
            _pointsToRecovery = false;
            RecoveryPointedTo?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>The game folder, the records or the gate changed: the availability texts are read again.</summary>
    internal void Refresh() => NotifyStateChanged();

    private void OnGateChanged()
    {
        if (_gate is { IsRemoveAllRunning: true } && _phase == Phase.ConfirmingRepair)
        {
            // A confirmation that can no longer be acted on is withdrawn, not left inert.
            _phase = Phase.Verified;
        }

        NotifyStateChanged();
    }

    /// <summary>
    /// The installation records changed (something was installed or uninstalled). An offer was
    /// made for the state before that, so it is dropped and an open confirmation withdrawn; a
    /// new offer needs a new verification. A running verification or repair ends with its own
    /// fresh state.
    /// </summary>
    internal void OnInstalledStateChanged()
    {
        if (IsBusy || _offer is null)
        {
            return;
        }

        _offer = null;
        if (_phase == Phase.ConfirmingRepair)
        {
            _phase = Phase.Verified;
        }

        NotifyStateChanged();
    }

    /// <summary>The repair of exactly the installation that was verified: its version and package hash.</summary>
    private ModRepairCommand CommandFor(string rootPath, InstalledModInfo mod, InstallationVerificationReport report) =>
        new(_gameId, rootPath, mod.ModId, report.Version ?? string.Empty, report.PackageSha256 ?? string.Empty);

    private async Task RequestRepairAsync()
    {
        if (!CanRequestRepair || _repair is null || _subject is not { } mod || _result is not { } report
            || _rootPath() is not { } rootPath)
        {
            return;
        }

        _repairResultTitle = null;
        try
        {
            // The offer is read again, so the confirmation says what is true now: whether the
            // package still has to be downloaded can have changed since the files were verified.
            var offer = await _repair.CheckAsync(CommandFor(rootPath, mod, report), report, CancellationToken.None);
            if (_phase != Phase.Verified || !ReferenceEquals(_result, report))
            {
                return;
            }

            _offer = offer;
            if (CanStartRepair)
            {
                _phase = Phase.ConfirmingRepair;
            }
        }
#pragma warning disable CA1031 // The failure is logged by type; the offer is withdrawn and nothing was changed.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError(
                "Checking the repair of {ModId} for {GameId} failed unexpectedly with {ExceptionType}",
                mod.ModId,
                _gameId,
                exception.GetType().FullName);
            _offer = null;
        }

        NotifyStateChanged();
    }

    private void CancelRepair()
    {
        if (_phase == Phase.ConfirmingRepair)
        {
            _phase = Phase.Verified;
            NotifyStateChanged();
        }
        else if (CanCancelRepairRun)
        {
            _repairCancellation?.Cancel();
            NotifyStateChanged();
        }
    }

    private void Close()
    {
        if (!CanClose)
        {
            return;
        }

        _subject = null;
        _subjectTitle = string.Empty;
        _result = null;
        _report = null;
        _offer = null;
        _repairResultTitle = null;
        _phase = Phase.Idle;
        NotifyStateChanged();
    }

    private async Task RepairAsync()
    {
        if (!CanConfirmRepair || _repair is null || _subject is not { } mod || _result is not { } verified
            || _rootPath() is not { } rootPath)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _repairCancellation = cancellation;
        _step = ModRepairStep.Checking;
        IDisposable? scope = null;
        ModRepairResult? result = null;
        try
        {
            // The gate was read just above and is closed here, before the first await: from now
            // until the repair has reported back, nothing else changes a game.
            _phase = Phase.Repairing;
            _pointsToRecovery = false;
            scope = _gate?.BeginRepair(_gameId);
            NotifyStateChanged();
            // The command names the version and package the user confirmed; the service repairs nothing else.
            result = await _repair.RepairAsync(
                CommandFor(rootPath, mod, verified),
                new StepProgress(this),
                cancellation.Token);
            ShowRepairResult(mod, result);
        }
#pragma warning disable CA1031 // The failure is shown and logged by type; a repair never leaves the gate closed.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError(
                "Repairing {ModId} for {GameId} failed unexpectedly with {ExceptionType}",
                mod.ModId,
                _gameId,
                exception.GetType().FullName);
            SetRepairResult(StatusTone.Danger, AppStrings.RepairFailedTitle, AppStrings.RepairFailedMessage);
            _offer = null;
        }
        finally
        {
            _phase = Phase.Verified;
            _repairCancellation = null;
            cancellation.Dispose();
            EndOperation(scope);
        }

        RaiseRecoveryPointedTo();

        if (result is not null)
        {
            _logger.LogInformation(
                "Repair of {ModId} for {GameId} ended with {Outcome} (availability {Availability}, transaction {Batch}, blocking files {BlockingFiles}, cleanup pending {CleanupPending}, note left {RecordLeft}, exception {ExceptionType})",
                mod.ModId,
                _gameId,
                result.Outcome,
                result.Availability,
                result.Batch?.Outcome,
                result.BlockingFiles.Count,
                result.CleanupPending,
                result.RecordLeft,
                result.ExceptionType);
        }
    }

    private void ShowRepairResult(InstalledModInfo mod, ModRepairResult result)
    {
        var version = mod.Version.ToString();
        var shown = result.After ?? result.Before;
        switch (result.Outcome)
        {
            case ModRepairOutcome.Repaired:
                SetRepairResult(
                    StatusTone.Success,
                    AppStrings.RepairDoneTitle,
                    AppStrings.Format(AppStrings.RepairDoneMessage, _subjectTitle, version));
                // The success message says it all; the old findings are gone.
                shown = null;
                break;
            case ModRepairOutcome.RepairedWithFindings:
                SetRepairResult(StatusTone.Warning, AppStrings.RepairDoneWithFindingsTitle, AppStrings.RepairDoneWithFindingsMessage);
                // The findings shown are those of the final check, never those from before the repair.
                shown = result.After;
                break;
            case ModRepairOutcome.RepairedStateUnconfirmed:
                SetRepairResult(
                    StatusTone.Warning,
                    AppStrings.RepairDoneUnconfirmedTitle,
                    AppStrings.Format(AppStrings.RepairDoneUnconfirmedMessage, _subjectTitle, version));
                // Nothing was compared after the install, and the result from before it no longer applies.
                shown = null;
                break;
            case ModRepairOutcome.NotOffered when result.Availability == ModRepairAvailability.ReinstallWouldFail:
                // The advance check of the installation refused; its own message says why, and a
                // conflict names the files that are in the way.
                SetRepairResult(
                    StatusTone.Warning,
                    AppStrings.RepairNotStartedTitle,
                    InstallationPathTexts.WithPatcherConflictNotes(
                        AppStrings.Format(AppStrings.RepairReinstallWouldFail, result.Preflight?.Message ?? string.Empty),
                        result.BlockingFiles),
                    result.BlockingFiles.Count > 0
                        ? " " + AppStrings.Format(AppStrings.RepairInTheWay, NameFiles(result.BlockingFiles.Select(InstallationPathTexts.Path)))
                        : string.Empty);
                break;
            case ModRepairOutcome.NotOffered:
                var notOffered = new ModRepairOffer(result.Availability, version, false, BlockingFindings(result.Before));
                SetRepairResult(
                    StatusTone.Warning,
                    AppStrings.RepairNotStartedTitle,
                    AppStrings.Format(AppStrings.RepairNothingChanged, AvailabilityText(notOffered)),
                    AvailabilityFiles(notOffered));
                break;
            case ModRepairOutcome.PackageUnavailable:
                SetRepairResult(
                    StatusTone.Warning,
                    AppStrings.RepairNotStartedTitle,
                    AppStrings.Format(AppStrings.RepairPackageUnavailable, version));
                break;
            case ModRepairOutcome.Cancelled:
                SetRepairResult(StatusTone.Neutral, AppStrings.RepairCancelledTitle, AppStrings.RepairCancelledMessage);
                break;
            case ModRepairOutcome.Blocked:
                SetRepairResult(
                    StatusTone.Warning,
                    AppStrings.RepairBlockedTitle,
                    InstallationPathTexts.WithPatcherConflictNotes(AppStrings.RepairBlockedMessage, result.BlockingFiles),
                    NameFiles(result.BlockingFiles.Select(InstallationPathTexts.Path)));
                break;
            case ModRepairOutcome.RepairFailed:
                ShowRepairFailed(result);
                break;
            default:
                throw new InvalidOperationException($"Unsupported repair outcome {result.Outcome}.");
        }

        if (result.CleanupPending)
        {
            // A step is committed, but its temporary files are still there; the next change to the game may be refused.
            // Added to the sentences, so the list of files still ends the message (q97).
            _repairResultMessage += " " + AppStrings.RepairCleanupPending;
        }

        if (result.RecordLeft)
        {
            // Only the launcher's own note is affected; the next start may report this repair as interrupted.
            _repairResultMessage += " " + AppStrings.RepairRecordLeft;
        }

        _result = shown;
        _report = shown is null ? null : VerificationReportViewModel.For(shown, isLoader: false);
        // The offer belonged to the state before the repair; a new one needs a new verification.
        _offer = null;
    }

    /// <summary>
    /// The repair transaction did not commit. It is one transaction (ADR 0013), so the mod is
    /// never left uninstalled: it was rolled back, refused before it changed anything, or the game
    /// needs recovery. After an unexpected exception nothing is known, so nothing is claimed.
    /// </summary>
    private void ShowRepairFailed(ModRepairResult result)
    {
        if (result.ExceptionType is not null || result.Batch is not { } batch)
        {
            SetRepairResult(StatusTone.Danger, AppStrings.RepairFailedTitle, AppStrings.RepairFailedMessage);
            return;
        }

        var message = InstallationResultTexts.Message(batch);
        switch (batch.Outcome)
        {
            case InstallationOutcome.RecoveryRequired:
                SetRepairResult(
                    StatusTone.Danger,
                    AppStrings.RepairNotAppliedTitle,
                    AppStrings.Format(AppStrings.RepairRecoveryRequiredMessage, message));
                _pointsToRecovery = true;
                break;
            case InstallationOutcome.RolledBack:
                SetRepairResult(
                    StatusTone.Warning,
                    AppStrings.RepairNotAppliedTitle,
                    AppStrings.Format(AppStrings.RepairRolledBackMessage, message));
                break;
            case InstallationOutcome.Rejected:
            case InstallationOutcome.Busy:
            case InstallationOutcome.Cancelled:
            case InstallationOutcome.Conflict:
            case InstallationOutcome.PlanChanged:
                // Refused before the transaction changed anything.
                SetRepairResult(
                    StatusTone.Warning,
                    AppStrings.RepairNotAppliedTitle,
                    AppStrings.Format(AppStrings.RepairRefusedMessage, message));
                break;
            case InstallationOutcome.Succeeded:
                throw new InvalidOperationException("A committed repair transaction is not a failed repair.");
            default:
                throw new InvalidOperationException($"Unsupported installation outcome {batch.Outcome}.");
        }
    }

    /// <param name="list">
    /// The files in the way, as <see cref="NameFiles"/> gives them (optionally after "In the way:"),
    /// or empty. It is shown after the message and after any sentence added to it later (q97).
    /// </param>
    private void SetRepairResult(StatusTone tone, string title, string message, string list = "")
    {
        _repairResultTone = tone;
        _repairResultTitle = title;
        _repairResultMessage = message;
        _repairResultList = list;
    }

    private static IReadOnlyList<VerificationFinding> BlockingFindings(InstallationVerificationReport? report) =>
        report is null
            ? []
            : report.Findings
                .Where(finding => finding.Item == VerifiedItemKind.File
                    && finding.State is VerifiedItemState.Modified or VerifiedItemState.Unexpected)
                .ToList();

    private static string AvailabilityText(ModRepairOffer offer) => offer.Availability switch
    {
        ModRepairAvailability.Available => AppStrings.RepairHelp,
        ModRepairAvailability.NothingToRepair => AppStrings.RepairNothingToRepair,
        ModRepairAvailability.NotVerified => AppStrings.RepairNotVerified,
        ModRepairAvailability.BlockedByChangedFiles => AppStrings.RepairBlockedByChangedFiles,
        ModRepairAvailability.SignedCatalogRequired => AppStrings.RepairSignedCatalogRequired,
        ModRepairAvailability.VersionNotInCatalog => AppStrings.Format(AppStrings.RepairVersionNotInCatalog, offer.Version ?? string.Empty),
        ModRepairAvailability.PackageDiffers => AppStrings.Format(AppStrings.RepairPackageDiffers, offer.Version ?? string.Empty),
        ModRepairAvailability.NotEligible => AppStrings.RepairNotEligible,
        ModRepairAvailability.InstalledVersionChanged => AppStrings.RepairInstalledVersionChanged,
        ModRepairAvailability.CatalogChanged => AppStrings.RepairCatalogChanged,
        ModRepairAvailability.RecordUnavailable => AppStrings.RepairRecordUnavailable,
        ModRepairAvailability.RunningElsewhere => AppStrings.RepairRunningElsewhere,
        ModRepairAvailability.RecordsUnavailable => AppStrings.InstallationRecordsUnavailable,
        // Shown with the advance check's own message where it occurs; only a stale offer gets here.
        ModRepairAvailability.ReinstallWouldFail => AppStrings.RepairNotCheckedHelp,
        _ => throw new InvalidOperationException($"Unsupported repair availability {offer.Availability}.")
    };

    /// <summary>
    /// The availability text followed by the files that block the repair, when it has any: the
    /// list is always the last part of the text (q84, L-d), so <paramref name="wrap"/> is applied to
    /// the sentence alone.
    /// </summary>
    private static string AvailabilityTextWithFiles(ModRepairOffer offer, Func<string, string> wrap) =>
        wrap(AvailabilityText(offer)) + AvailabilityFiles(offer);

    /// <summary>The files that block the repair, one per line, or empty when the offer names none.</summary>
    private static string AvailabilityFiles(ModRepairOffer offer) =>
        offer.Availability == ModRepairAvailability.BlockedByChangedFiles
            ? NameFiles(offer.BlockingFindings.Select(InstallationPathTexts.Path))
            : string.Empty;

    /// <summary>
    /// The first few relative paths, one per line, then how many more there are (q84, L-d: a file
    /// name can contain ", ", but never a line break). The list starts with a line break and ends
    /// the text it is appended to.
    /// </summary>
    private static string NameFiles(IEnumerable<string> paths) => AppStrings.Lines(paths, MaxBlockingFilesNamed);

    private void OnStep(ModRepairStep step)
    {
        if (_phase != Phase.Repairing)
        {
            return;
        }

        _step = step;
        NotifyStateChanged();
    }

    /// <summary>Ends the counted operation and refreshes the bindings, also when a gate listener fails.</summary>
    private void EndOperation(IDisposable? operation)
    {
        try
        {
            operation?.Dispose();
        }
#pragma warning disable CA1031 // A failing listener must not leave this panel busy; the gate has already changed its state.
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

        foreach (var notice in _interruptedRepairs)
        {
            notice.Refresh();
        }
    }

    /// <summary>Steps are reported by the service, possibly off the UI thread.</summary>
    private sealed class StepProgress(ModIntegrityViewModel owner) : IProgress<ModRepairStep>
    {
        public void Report(ModRepairStep value)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                owner.OnStep(value);
            }
            else
            {
                Dispatcher.UIThread.Post(() => owner.OnStep(value));
            }
        }
    }
}
