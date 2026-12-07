using System.Windows.Input;
using Avalonia.Threading;
using Launcher.App.Resources;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.ViewModels;

/// <summary>One game in the "remove all mods" confirmation or in the list of what is still installed.</summary>
public sealed record RemoveAllGameRowViewModel(string GameId, string Title, string Detail);

/// <summary>
/// "Remove all mods" on the Installed Mods page: reads what the ownership records list, asks for
/// confirmation with that list, runs the Core removal service and reports what happened and what
/// remains. It only presents; every change is made by the existing uninstall operations.
/// </summary>
public sealed class RemoveAllModsViewModel : ObservableObject
{
    private static readonly string[] StateProperties =
    [
        nameof(CanRequest), nameof(RequestHelp), nameof(RequestButtonText), nameof(IsChecking),
        nameof(ShowConfirmation), nameof(ConfirmationTitle), nameof(ConfirmationGames),
        nameof(CanConfirm), nameof(ConfirmHelp), nameof(ConfirmBlockedReason),
        nameof(IsRunning), nameof(ProgressText), nameof(ProgressValue), nameof(ProgressMaximum),
        nameof(CanStop), nameof(StopButtonText),
        nameof(HasResult), nameof(ResultTitle), nameof(ResultMessage), nameof(ResultTone),
        nameof(RemainingGames), nameof(HasRemaining)
    ];

    private readonly IManagedModRemovalService? _service;
    private readonly ModStatusModel _status;
    private readonly Func<string, string> _gameTitle;
    private readonly ILogger _logger;
    private readonly GameChangeGate? _gate;
    private State _state = State.Idle;
    private ManagedModRemovalPlan? _confirmedPlan;
    private IReadOnlyList<RemoveAllGameRowViewModel> _confirmationGames = [];
    private IReadOnlyList<RemoveAllGameRowViewModel> _remainingGames = [];
    private CancellationTokenSource? _cancellation;
    private string _progressText = string.Empty;
    private int _progressValue;
    private int _progressMaximum = 1;
    private string? _resultTitle;
    private string _resultMessage = string.Empty;
    private StatusTone _resultTone = StatusTone.Neutral;

    /// <param name="service">The removal service, or null when this run cannot change game files.</param>
    /// <param name="gameTitle">Maps a game ID to its display title.</param>
    /// <param name="gate">
    /// Told while a run is in progress, so that the per-game install, uninstall and loader
    /// actions are disabled for that time, and asked whether one of those operations is in
    /// flight, which disables this action; null when no such actions exist beside this one.
    /// </param>
    public RemoveAllModsViewModel(
        IManagedModRemovalService? service,
        ModStatusModel status,
        Func<string, string> gameTitle,
        ILogger logger,
        GameChangeGate? gate = null)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(gameTitle);
        ArgumentNullException.ThrowIfNull(logger);
        _service = service;
        _status = status;
        _gameTitle = gameTitle;
        _logger = logger;
        _gate = gate;
        RequestCommand = new RelayCommand(() => _ = RequestAsync());
        ConfirmCommand = new RelayCommand(() => _ = ConfirmAsync());
        CancelCommand = new RelayCommand(CancelConfirmation);
        StopCommand = new RelayCommand(Stop);
        _status.Changed += (_, _) =>
        {
            OnPropertyChanged(nameof(CanRequest));
            OnPropertyChanged(nameof(RequestHelp));
        };
        if (_gate is not null)
        {
            // This view model lives as long as the gate, so the subscription is never removed.
            _gate.GameOperationsChanged += (_, _) =>
            {
                OnPropertyChanged(nameof(CanRequest));
                OnPropertyChanged(nameof(RequestHelp));
                OnPropertyChanged(nameof(CanConfirm));
                OnPropertyChanged(nameof(ConfirmHelp));
                OnPropertyChanged(nameof(ConfirmBlockedReason));
            };
        }
    }

    private enum State
    {
        Idle,
        Checking,
        Confirming,
        Running
    }

    /// <summary>A session without an installation service: the action is shown disabled with its reason.</summary>
    internal static RemoveAllModsViewModel Unavailable() => new(
        null,
        new ModStatusModel(null, new ModAssessor(new UnverifiableRequiredGameDetector()), NullLogger.Instance),
        gameId => gameId,
        NullLogger.Instance);

    public ICommand RequestCommand { get; }
    public ICommand ConfirmCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand StopCommand { get; }

    /// <summary>
    /// True when the ownership records can be used, no removal is being prepared or run, and no
    /// per-game install, update, uninstall or loader operation is changing a game right now.
    /// </summary>
    public bool CanRequest => _service is not null
        && _status.CanUseOwnershipStore
        && _state == State.Idle
        && !IsBlockedByGameOperation;

    /// <summary>What the action does, or why it is unavailable. Used as tooltip and automation help text.</summary>
    public string RequestHelp => _service is null
        ? AppStrings.InstallationActionsUnavailable
        : _status.IsDevelopmentPreview
            ? AppStrings.InstallationPreviewReadOnly
            : !_status.CanUseOwnershipStore
                ? AppStrings.InstallationRecordsUnavailable
                : IsBlockedByGameOperation
                    ? BlockingReason
                    : AppStrings.RemoveAllDescription;

    public string RequestButtonText => _state switch
    {
        State.Checking => AppStrings.RemoveAllChecking,
        State.Running => AppStrings.RemoveAllRunning,
        _ => AppStrings.RemoveAllButton
    };

    public bool IsChecking => _state == State.Checking;
    public bool ShowConfirmation => _state == State.Confirming;
    public string ConfirmationTitle => AppStrings.Format(
        AppStrings.RemoveAllConfirmTitle,
        AppStrings.Count(_confirmationGames.Count, null, AppStrings.GameCountOne, AppStrings.GameCountMany));
    public string ConfirmationMessage => AppStrings.RemoveAllConfirmMessage;

    /// <summary>The games and what will be removed from each, exactly as the records list them.</summary>
    public IReadOnlyList<RemoveAllGameRowViewModel> ConfirmationGames => _confirmationGames;

    /// <summary>
    /// True when the shown list can be confirmed. A per-game operation that started while the
    /// confirmation was open has to finish first; the run then checks the list again.
    /// </summary>
    public bool CanConfirm => _state == State.Confirming && !IsBlockedByGameOperation;

    /// <summary>What confirming does, or why it has to wait. Used as automation help text.</summary>
    public string ConfirmHelp => ConfirmBlockedReason ?? AppStrings.RemoveAllConfirmMessage;

    /// <summary>Why the confirmation cannot be given right now, or null. Shown as the tooltip of the disabled button.</summary>
    public string? ConfirmBlockedReason => IsBlockedByGameOperation ? BlockingReason : null;

    /// <summary>A per-game operation in this window, or a profile switch of any game in another window.</summary>
    private bool IsBlockedByGameOperation => _gate is { IsGameOperationRunning: true } || _gate?.IsAnySwitchRunningElsewhere == true;

    private string BlockingReason => _gate is { IsGameOperationRunning: true }
        ? AppStrings.RemoveAllBlockedByGameOperation
        : AppStrings.ProfileSwitchRunningElsewhere;

    public bool IsRunning => _state == State.Running;
    public string ProgressText => _progressText;
    public int ProgressValue => _progressValue;
    public int ProgressMaximum => _progressMaximum;
    public bool CanStop => _state == State.Running && _cancellation is { IsCancellationRequested: false };
    public string StopButtonText => _cancellation is { IsCancellationRequested: true }
        ? AppStrings.RemoveAllStopping
        : AppStrings.RemoveAllStop;

    public bool HasResult => _resultTitle is not null && _state == State.Idle;
    public string ResultTitle => _resultTitle ?? string.Empty;
    public string ResultMessage => _resultMessage;
    public StatusTone ResultTone => _resultTone;

    /// <summary>What the records still list after a run that stopped early.</summary>
    public IReadOnlyList<RemoveAllGameRowViewModel> RemainingGames => _remainingGames;
    public bool HasRemaining => HasResult && _remainingGames.Count > 0;

    /// <summary>Reads what would be removed and shows it for confirmation. Changes nothing.</summary>
    internal async Task RequestAsync()
    {
        if (!CanRequest || _service is null)
        {
            return;
        }

        _resultTitle = null;
        _remainingGames = [];
        SetState(State.Checking);
        ManagedModRemovalPlan plan;
        try
        {
            plan = await _service.PlanAsync(CancellationToken.None);
        }
#pragma warning disable CA1031 // A failed read is shown as unavailable; nothing has been changed.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Reading the remove-all plan failed with {ExceptionType}", exception.GetType().FullName);
            plan = ManagedModRemovalPlan.Unavailable;
        }

        if (!plan.IsAvailable)
        {
            ShowResult(AppStrings.RemoveAllUnavailableTitle, AppStrings.InstallationRecordsUnavailable, StatusTone.Warning, []);
            return;
        }

        if (plan.IsEmpty)
        {
            ShowResult(AppStrings.RemoveAllNothingTitle, AppStrings.RemoveAllNothingMessage, StatusTone.Neutral, []);
            return;
        }

        _confirmedPlan = plan;
        _confirmationGames = Rows(plan);
        SetState(State.Confirming);
    }

    /// <summary>Runs the removal for exactly the list that was confirmed.</summary>
    internal async Task ConfirmAsync()
    {
        // A per-game operation that is in flight blocks the run. Both this check and the gate
        // below happen on the UI thread before the first await, so neither side can slip in between.
        if (!CanConfirm || _service is null || _confirmedPlan is not { } plan)
        {
            return;
        }

        using var cancellation = new CancellationTokenSource();
        ManagedModRemovalResult result;
        try
        {
            _cancellation = cancellation;
            _progressMaximum = Math.Max(1, plan.ModCount + plan.LoaderCount);
            _progressValue = 0;
            _progressText = AppStrings.RemoveAllRunning;
            SetState(State.Running);
            // Nothing else may change a game while the run works through the confirmed list. If
            // closing the gate fails, the per-game actions may not all be disabled, so the run
            // does not start: the service is never called and the failure is reported below.
            _gate?.SetRemoveAllRunning(true);
            result = await _service.RemoveAllAsync(plan, new StepProgress(this), cancellation.Token);
        }
#pragma warning disable CA1031 // The run is reported as failed; the uninstall operations own the file state.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Remove all mods failed unexpectedly with {ExceptionType}", exception.GetType().FullName);
            result = new ManagedModRemovalResult(
                ManagedModRemovalOutcome.Failed, [], 0, 0, null, ManagedModRemovalPlan.Unavailable);
        }
        finally
        {
            _cancellation = null;
            OpenGate();
        }

        _confirmedPlan = null;
        _confirmationGames = [];
        Report(result);
    }

    /// <summary>
    /// Lets the per-game actions back in. The gate changes its state before it tells anyone, so
    /// it is open even when a listener fails; that failure must not keep the result from being shown.
    /// </summary>
    private void OpenGate()
    {
        try
        {
            _gate?.SetRemoveAllRunning(false);
        }
#pragma warning disable CA1031 // Whatever a listener did, the run is over and is reported.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("A listener of the game-change gate failed with {ExceptionType}", exception.GetType().FullName);
        }
    }

    private void CancelConfirmation()
    {
        if (_state != State.Confirming)
        {
            return;
        }

        _confirmedPlan = null;
        _confirmationGames = [];
        SetState(State.Idle);
    }

    /// <summary>
    /// Asks the run to stop before its next uninstall. The one in progress is never cancelled:
    /// it finishes, or fails and rolls back, by its own rules.
    /// </summary>
    private void Stop()
    {
        if (!CanStop)
        {
            return;
        }

        _cancellation?.Cancel();
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(StopButtonText));
    }

    private void OnStep(ManagedModRemovalStep step)
    {
        if (_state != State.Running)
        {
            return;
        }

        _progressMaximum = Math.Max(_progressMaximum, step.Total);
        _progressValue = Math.Clamp(step.Index - 1, 0, _progressMaximum);
        var game = _gameTitle(step.GameId);
        _progressText = step.Kind == ManagedModRemovalStepKind.Loader
            ? AppStrings.Format(AppStrings.RemoveAllProgressLoader, game, step.Index, _progressMaximum)
            : AppStrings.Format(
                AppStrings.RemoveAllProgressMod, _status.ModName(step.ModId ?? string.Empty), game, step.Index, _progressMaximum);
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(ProgressValue));
        OnPropertyChanged(nameof(ProgressMaximum));
    }

    /// <summary>
    /// Shows the result of a run and leaves the running state, whatever happens while the
    /// result is put into words: a result that cannot be described is shown as a failed run.
    /// </summary>
    private void Report(ManagedModRemovalResult result)
    {
        try
        {
            Describe(result);
        }
#pragma warning disable CA1031 // The run is over; a result that cannot be described must not leave it "running".
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Describing the remove-all result failed with {ExceptionType}", exception.GetType().FullName);
            if (_state == State.Running)
            {
                // The summary was never completed. What was removed is known; what remains is not.
                _resultTitle = AppStrings.RemoveAllFailedGenericTitle;
                _resultMessage = AppStrings.Format(AppStrings.RemoveAllFailedGenericMessage, RemovedCounts(result));
                _resultTone = StatusTone.Danger;
                _remainingGames = [];
            }
        }
        finally
        {
            if (_state == State.Running)
            {
                SetState(State.Idle);
            }
        }
    }

    private static string RemovedCounts(ManagedModRemovalResult result) => AppStrings.Format(
        AppStrings.RemoveAllRemovedCounts,
        AppStrings.Count(Math.Max(0, result.RemovedModCount), AppStrings.ModCountZero, AppStrings.ModCountOne, AppStrings.ModCountMany),
        AppStrings.Count(Math.Max(0, result.RemovedLoaderCount), AppStrings.LoaderCountZero, AppStrings.LoaderCountOne, AppStrings.LoaderCountMany));

    private void Describe(ManagedModRemovalResult result)
    {
        var removed = RemovedCounts(result);
        // When the records could not be read again after the run, nothing can be listed, and the
        // summary must not say that what is listed is all that remains.
        var remainingKnown = result.Remaining.IsAvailable;
        var remaining = remainingKnown ? Rows(result.Remaining) : [];
        _logger.LogInformation(
            "Remove all mods finished with {Outcome}: {ModCount} mods and {LoaderCount} loaders removed, {RemainingGames} games remain",
            result.Outcome,
            result.RemovedModCount,
            result.RemovedLoaderCount,
            remaining.Count);
        switch (result.Outcome)
        {
            case ManagedModRemovalOutcome.Completed:
                ShowResult(
                    AppStrings.RemoveAllCompletedTitle,
                    AppStrings.Format(AppStrings.RemoveAllCompletedMessage, removed),
                    StatusTone.Success,
                    remaining);
                break;
            case ManagedModRemovalOutcome.NothingToRemove:
                ShowResult(AppStrings.RemoveAllNothingTitle, AppStrings.RemoveAllNothingMessage, StatusTone.Neutral, remaining);
                break;
            case ManagedModRemovalOutcome.Cancelled:
                ShowResult(
                    AppStrings.RemoveAllCancelledTitle,
                    AppStrings.Format(
                        remainingKnown ? AppStrings.RemoveAllCancelledMessage : AppStrings.RemoveAllCancelledUnknownMessage,
                        removed),
                    StatusTone.Warning,
                    remaining);
                break;
            case ManagedModRemovalOutcome.PlanChanged:
                // Found before anything was removed, or during the run after earlier uninstalls.
                ShowResult(
                    AppStrings.RemoveAllChangedTitle,
                    result.RemovedModCount + result.RemovedLoaderCount == 0
                        ? AppStrings.RemoveAllChangedMessage
                        : AppStrings.Format(
                            remainingKnown
                                ? AppStrings.RemoveAllChangedDuringRunMessage
                                : AppStrings.RemoveAllChangedDuringRunUnknownMessage,
                            removed),
                    StatusTone.Warning,
                    remaining);
                break;
            case ManagedModRemovalOutcome.Unavailable:
                ShowResult(AppStrings.RemoveAllUnavailableTitle, AppStrings.InstallationRecordsUnavailable, StatusTone.Warning, remaining);
                break;
            default:
                ReportFailure(result, removed, remainingKnown, remaining);
                break;
        }
    }

    private void ReportFailure(
        ManagedModRemovalResult result,
        string removed,
        bool remainingKnown,
        IReadOnlyList<RemoveAllGameRowViewModel> remaining)
    {
        if (result.Failure is not { } failure)
        {
            ShowResult(
                AppStrings.RemoveAllFailedGenericTitle,
                AppStrings.Format(AppStrings.RemoveAllFailedGenericMessage, removed),
                StatusTone.Danger,
                remaining);
            return;
        }

        _logger.LogWarning(
            "Remove all mods stopped at {GameId} ({StepKind}) with {InstallationOutcome}; exception type {ExceptionType}",
            failure.GameId,
            failure.Kind,
            failure.Result.Outcome,
            failure.ExceptionType ?? "none");
        var message = InstallationResultTexts.Message(failure.Result);
        var what = failure.Kind == ManagedModRemovalStepKind.Loader
            ? AppStrings.Format(AppStrings.RemoveAllFailedLoader, message)
            : AppStrings.Format(AppStrings.RemoveAllFailedMod, _status.ModName(failure.ModId ?? string.Empty), message);
        ShowResult(
            AppStrings.Format(AppStrings.RemoveAllFailedTitle, _gameTitle(failure.GameId)),
            AppStrings.Format(
                remainingKnown ? AppStrings.RemoveAllFailedMessage : AppStrings.RemoveAllFailedUnknownMessage,
                what,
                removed),
            InstallationResultTexts.Tone(failure.Result.Outcome) == StatusTone.Warning ? StatusTone.Warning : StatusTone.Danger,
            remaining);
    }

    private IReadOnlyList<RemoveAllGameRowViewModel> Rows(ManagedModRemovalPlan plan) =>
        plan.Games.Select(game => new RemoveAllGameRowViewModel(game.GameId, _gameTitle(game.GameId), Detail(game))).ToList();

    private static string Detail(ManagedGameContent game)
    {
        var mods = AppStrings.Count(game.ModIds.Count, AppStrings.ModCountZero, AppStrings.ModCountOne, AppStrings.ModCountMany);
        var detail = game.HasManagedLoader
            ? game.ModIds.Count == 0
                ? AppStrings.RemoveAllGameLoaderOnly
                : AppStrings.Format(AppStrings.RemoveAllGameModsAndLoader, mods)
            : mods;
        // Both notes say what the run may do beyond the counts: remove a loader that only
        // becomes visible later, or stop at this game.
        return game.NeedsRecovery
            ? AppStrings.Format(AppStrings.RemoveAllGameNeedsRecovery, detail)
            : game.LoaderStateUnknown
                ? AppStrings.Format(AppStrings.RemoveAllGameLoaderUnknown, detail)
                : detail;
    }

    private void ShowResult(
        string title,
        string message,
        StatusTone tone,
        IReadOnlyList<RemoveAllGameRowViewModel> remaining)
    {
        _resultTitle = title;
        _resultMessage = message;
        _resultTone = tone;
        _remainingGames = remaining;
        SetState(State.Idle);
    }

    private void SetState(State state)
    {
        _state = state;
        foreach (var property in StateProperties)
        {
            OnPropertyChanged(property);
        }
    }

    /// <summary>Reports each step on the UI thread, in order.</summary>
    private sealed class StepProgress(RemoveAllModsViewModel owner) : IProgress<ManagedModRemovalStep>
    {
        public void Report(ManagedModRemovalStep value)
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
