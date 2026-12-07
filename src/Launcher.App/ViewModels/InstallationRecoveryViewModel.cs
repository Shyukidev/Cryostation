using System.Windows.Input;
using Avalonia.Threading;
using Launcher.App.Resources;
using Launcher.Core.Installations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.ViewModels;

/// <summary>
/// "An interrupted change is recorded" with "Recover now" for one game (ADR 0013, owner decision
/// O7). It reads through the Core contract whether an unfinished transaction is recorded for the
/// game folder; while one is, the banner is shown and Launch of the game is disabled (view-model
/// state only, as for a profile switch). "Recover now" runs the existing recovery, the same one the
/// next install, uninstall or batch runs first. Nothing here recovers automatically, and the read
/// is not made while this window changes the game.
/// Until a read has given a definite answer the state is unknown, and an unknown state blocks
/// Launch as well (fail closed): "checking" while the read is pending or in flight, "could not
/// check" with a notice after a busy or failed read. Launch itself reads the state once more
/// immediately before it starts the game (<see cref="CheckBeforeLaunchAsync"/>), so a change that
/// another launcher window recorded meanwhile is seen. This window's reads run one at a time and
/// an older result never replaces a newer one, so a slow overview read cannot release a Launch
/// that the launch path's read has just blocked. Each read has a time limit
/// (<see cref="ReadTimeLimit"/>): a read that does not end in time counts as "could not check", so
/// a hanging read never holds up the reads after it, including the launch path's.
/// The view model is used on the UI thread only; its read entry points verify that.
/// </summary>
public sealed class InstallationRecoveryViewModel : ObservableObject
{
    private static readonly string[] StateProperties =
    [
        nameof(IsVisible), nameof(IsRecorded), nameof(IsUncertain), nameof(Message), nameof(CanRecover), nameof(RecoverHelp),
        nameof(IsRecovering), nameof(HasResult), nameof(ResultTone), nameof(ResultTitle), nameof(ResultMessage),
        nameof(CanCheckAgain), nameof(CheckAgainHelp), nameof(IsCheckingAgain)
    ];

    /// <summary>How long one read of the recovery state may take before it counts as unavailable.</summary>
    internal static readonly TimeSpan DefaultReadTimeLimit = TimeSpan.FromSeconds(15);

    /// <summary>What the last definite read said; <see cref="Unknown"/> until there is one.</summary>
    private enum Knowledge
    {
        Unknown,
        NothingRecorded,
        Recorded
    }

    private readonly string _gameId;
    private readonly string _gameTitle;
    private readonly Func<string?> _rootPath;
    private readonly IModInstallationService? _installation;
    private readonly Func<bool> _canUseRecords;
    private readonly Func<string> _recordsUnavailableReason;
    private readonly GameChangeGate? _gate;
    private readonly Func<bool> _isGameRunning;
    private readonly ILogger _logger;
    private Knowledge _knowledge = Knowledge.Unknown;
    // True when a read of an unknown state was busy or failed: "could not check" instead of "checking".
    private bool _readInconclusive;
    private bool _isChecking;
    // True once the overview has asked for the state, also when the read had to wait for the gate:
    // the end of this window's changes then reads it (ADR 0013, decision 23).
    private bool _readRequested;
    // A read was asked for while another was in flight; it runs once more afterwards.
    private bool _readAgain;
    // This window's reads run one after another: each waits for the previous one, so two reads
    // never contend for the game's lock (the loser would report Busy) and they end in the order
    // they started. The UI thread is the only caller, so no lock is needed.
    private Task _lastRead = Task.CompletedTask;
    // Every read gets the next number when it is queued. Only a result newer than the last one
    // applied (or than a recovery's own result) is applied, so an older read can never overwrite
    // a newer answer, such as the launch path's.
    private long _readsQueued;
    private long _newestApplied;
    // Reads of this window that are queued or running (the overview's, "Check again" and the
    // launch path's): "Check again" waits for them instead of queueing one more.
    private int _readsInFlight;
    // A result elsewhere on the page points to "Recover now": the banner is brought into view once it is shown.
    private bool _attentionPending;
    private bool _isRecovering;
    private string? _resultTitle;
    private string _resultMessage = string.Empty;
    private StatusTone _resultTone = StatusTone.Neutral;
    // The game folder the shown result is about: a result about another folder is withdrawn.
    private string? _resultRootPath;
    private TimeSpan _readTimeLimit = DefaultReadTimeLimit;

    /// <param name="rootPath">The game's registered folder, or null while none is available.</param>
    /// <param name="installation">The installation service, or null when this run cannot change game files.</param>
    /// <param name="canUseRecords">False while the game folder or the ownership records cannot be used.</param>
    /// <param name="recordsUnavailableReason">Why <paramref name="canUseRecords"/> is false.</param>
    /// <param name="gate">Keeps a recovery and the other game-changing actions out of each other's way.</param>
    /// <param name="isGameRunning">True while the launcher's own status shows the game starting or running.</param>
    public InstallationRecoveryViewModel(
        string gameId,
        string gameTitle,
        Func<string?> rootPath,
        IModInstallationService? installation,
        Func<bool> canUseRecords,
        Func<string> recordsUnavailableReason,
        GameChangeGate? gate,
        Func<bool> isGameRunning,
        ILogger logger)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        ArgumentException.ThrowIfNullOrEmpty(gameTitle);
        ArgumentNullException.ThrowIfNull(rootPath);
        ArgumentNullException.ThrowIfNull(canUseRecords);
        ArgumentNullException.ThrowIfNull(recordsUnavailableReason);
        ArgumentNullException.ThrowIfNull(isGameRunning);
        ArgumentNullException.ThrowIfNull(logger);
        _gameId = gameId;
        _gameTitle = gameTitle;
        _rootPath = rootPath;
        _installation = installation;
        _canUseRecords = canUseRecords;
        _recordsUnavailableReason = recordsUnavailableReason;
        _gate = gate;
        _isGameRunning = isGameRunning;
        _logger = logger;
        RecoverCommand = new RelayCommand(() => _ = RecoverAsync());
        CheckAgainCommand = new RelayCommand(() => _ = CheckAgainAsync());
        if (_gate is not null)
        {
            _gate.Changed += (_, _) => OnGateChanged();
            _gate.GameOperationsChanged += (_, _) => OnGateChanged();
            _gate.GameOperationGamesChanged += (_, _) => OnGameOperationGamesChanged();
        }
    }

    /// <summary>A game without an installation service: nothing is read and nothing is shown.</summary>
    internal static InstallationRecoveryViewModel Unavailable(string gameId, string gameTitle) => new(
        gameId,
        gameTitle,
        () => null,
        null,
        () => false,
        () => AppStrings.InstallationActionsUnavailable,
        null,
        () => false,
        NullLogger.Instance);

    /// <summary>Raised on the UI thread when <see cref="LaunchBlockReason"/> may have changed.</summary>
    public event EventHandler? RecordedChanged;

    /// <summary>
    /// Raised on the UI thread when a result elsewhere on the page told the user to use "Recover
    /// now" and the banner with that button is shown: the view brings the banner into view.
    /// </summary>
    public event EventHandler? AttentionRequested;

    /// <summary>The banner: shown while an interrupted change is recorded or could not be checked, and with the result of a recovery.</summary>
    public bool IsVisible => IsRecorded || IsUncertain || HasResult;

    /// <summary>True while the last definite read found an unfinished transaction for the game.</summary>
    public bool IsRecorded => _knowledge == Knowledge.Recorded;

    /// <summary>
    /// True when the state is unknown because a read was busy or failed: Launch waits and a notice
    /// says why. Not while the state is merely being read.
    /// </summary>
    public bool IsUncertain => _knowledge == Knowledge.Unknown && _readInconclusive && CanHaveRecords;

    public string Title => AppStrings.RecoveryNoticeTitle;

    public string Message => AppStrings.Format(AppStrings.RecoveryNoticeMessage, _gameTitle);

    public string UncertainTitle => AppStrings.RecoveryUncertainTitle;

    public string UncertainMessage => AppStrings.Format(AppStrings.RecoveryUncertainMessage, _gameTitle);

    public ICommand RecoverCommand { get; }

    /// <summary>
    /// "Check again" on the "could not check" notice (ADR 0013, owner decision D2): one more read
    /// through the same queued read as the overview's, with its number and time limit. No timer
    /// reads again; Launch stays blocked until a read finds nothing recorded.
    /// </summary>
    public ICommand CheckAgainCommand { get; }

    /// <summary>
    /// True when "Check again" can read now: the state could not be checked, no read of this
    /// window is queued or running, and this window is not changing or checking a game (the read
    /// takes the game's lock for a moment).
    /// </summary>
    public bool CanCheckAgain => IsUncertain
        && _readsInFlight == 0
        && !_isRecovering
        && CanReadNow
        && _gate?.BlocksGameActionsFor(_gameId) != true;

    /// <summary>What "Check again" does, or why it is unavailable. Tooltip and automation help text.</summary>
    public string CheckAgainHelp
    {
        get
        {
            if (_readsInFlight > 0)
            {
                return AppStrings.RecoveryCheckAgainRunning;
            }

            if (_gate?.BlocksGameActionsFor(_gameId) == true)
            {
                return _gate.BlockedReasonFor(_gameId);
            }

            return CanReadNow ? AppStrings.RecoveryCheckAgainHelp : AppStrings.RecoveryCheckAgainWaits;
        }
    }

    /// <summary>True while a read of this window runs or waits, so the notice says that it is being checked.</summary>
    public bool IsCheckingAgain => IsUncertain && _readsInFlight > 0;

    public string CheckAgainRunningText => AppStrings.RecoveryCheckAgainRunning;

    public bool IsRecovering => _isRecovering;

    public string RecoveringText => AppStrings.RecoverNowRunning;

    /// <summary>True when "Recover now" can run now.</summary>
    public bool CanRecover => IsRecorded
        && !_isRecovering
        && _installation?.SupportsGame(_gameId) == true
        && _rootPath() is not null
        && _canUseRecords()
        && _gate?.BlocksGameActionsFor(_gameId) != true
        && _gate is not { IsGameOperationRunning: true }
        && !_isGameRunning();

    /// <summary>What "Recover now" does, or why it is unavailable. Tooltip and automation help text.</summary>
    public string RecoverHelp
    {
        get
        {
            if (_installation is null)
            {
                return AppStrings.InstallationActionsUnavailable;
            }

            if (!_installation.SupportsGame(_gameId))
            {
                return AppStrings.InstallationUnsupportedGame;
            }

            if (_rootPath() is null || !_canUseRecords())
            {
                return _recordsUnavailableReason();
            }

            if (_isRecovering)
            {
                return AppStrings.RecoverNowRunning;
            }

            if (_gate?.BlocksGameActionsFor(_gameId) == true)
            {
                return _gate.BlockedReasonFor(_gameId);
            }

            if (_gate is { IsGameOperationRunning: true })
            {
                return AppStrings.RepairBlockedByGameOperation;
            }

            return _isGameRunning() ? AppStrings.RecoveryBlockedWhileGameRuns : AppStrings.RecoverNowHelp;
        }
    }

    public bool HasResult => _resultTitle is not null;
    public string ResultTitle => _resultTitle ?? string.Empty;
    public string ResultMessage => _resultMessage;
    public StatusTone ResultTone => _resultTone;

    /// <summary>
    /// Why Launch of this game waits, or null: an interrupted change is recorded or being recovered,
    /// or the state is not known yet (being checked, or a read was busy or failed). A game this
    /// service cannot change, or that has no folder, has nothing to wait for here.
    /// </summary>
    public string? LaunchBlockReason
    {
        get
        {
            if (_isRecovering || IsRecorded)
            {
                return AppStrings.RecoveryLaunchBlocked;
            }

            if (_knowledge == Knowledge.Unknown && CanHaveRecords)
            {
                return _readInconclusive ? AppStrings.RecoveryLaunchUncertain : AppStrings.RecoveryLaunchChecking;
            }

            return null;
        }
    }

    /// <summary>
    /// How long one read may take (15 s by default; tests set a shorter one). A read that has not
    /// ended by then counts as unavailable: Launch waits with "could not check", the next read
    /// starts, and whatever the abandoned read reports later is never applied.
    /// </summary>
    internal TimeSpan ReadTimeLimit
    {
        get => _readTimeLimit;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, TimeSpan.FromMilliseconds(int.MaxValue - 1));
            _readTimeLimit = value;
        }
    }

    /// <summary>True when this service can change the game and the game has a folder: only then can a change be recorded.</summary>
    private bool CanHaveRecords => _installation?.SupportsGame(_gameId) == true && _rootPath() is not null;

    /// <summary>
    /// Reads whether an interrupted change is recorded. Called when the game's overview opens,
    /// when this window's game-changing operations end and when the records change. It is not
    /// read while this window changes a game (the read takes the game's lock for a moment); the
    /// request is kept and the read follows when those changes end. A busy game or a read that
    /// fails keeps the last definite state, so Launch stays blocked while that state says a change
    /// is recorded; without a definite state Launch waits with "could not check".
    /// </summary>
    /// <param name="clearResult">True when the overview opens: the result of an earlier recovery is withdrawn.</param>
    /// <exception cref="InvalidOperationException">Called off the UI thread.</exception>
    internal Task ReloadAsync(bool clearResult = false)
    {
        // The read queue and the sequence numbers rely on a single caller thread; thrown at once, not in the task.
        Dispatcher.UIThread.VerifyAccess();
        return ReloadOnUiThreadAsync(clearResult);
    }

    private async Task ReloadOnUiThreadAsync(bool clearResult)
    {
        if (clearResult && !_isRecovering && _resultTitle is not null)
        {
            _resultTitle = null;
            Refresh();
        }

        // A running recovery reads the state itself when it ends.
        if (_installation is null || _isRecovering || !CanHaveRecords)
        {
            return;
        }

        _readRequested = true;
        if (_isChecking)
        {
            // The read in flight may have started before what this request is about.
            _readAgain = true;
            return;
        }

        if (!CanReadNow)
        {
            return;
        }

        _isChecking = true;
        try
        {
            do
            {
                _readAgain = false;
                if (_rootPath() is not { } rootPath)
                {
                    return;
                }

                var (state, sequence) = await ReadInTurnAsync(rootPath);
                Apply(state, sequence, fromLaunch: false);
            }
            while (_readAgain && !_isRecovering && CanReadNow);
        }
        finally
        {
            _isChecking = false;
        }
    }

    /// <summary>
    /// The launch path's own read, immediately before the game is started (fail closed): null when
    /// no interrupted change is recorded; otherwise why Launch does not start the game. A change
    /// that is recorded, a busy game and a read that fails all keep the game from starting, and
    /// the state shown on the page follows the answer. Made whatever the last read said, so a
    /// change that another launcher window recorded since then is seen.
    /// </summary>
    /// <exception cref="InvalidOperationException">Called off the UI thread.</exception>
    internal Task<string?> CheckBeforeLaunchAsync()
    {
        // The read queue and the sequence numbers rely on a single caller thread; thrown at once, not in the task.
        Dispatcher.UIThread.VerifyAccess();
        return CheckBeforeLaunchOnUiThreadAsync();
    }

    private async Task<string?> CheckBeforeLaunchOnUiThreadAsync()
    {
        if (_isRecovering)
        {
            return AppStrings.RecoveryLaunchBlocked;
        }

        if (_installation is null || !CanHaveRecords || _rootPath() is not { } rootPath)
        {
            return null;
        }

        // A read already in flight started before Launch was clicked: this read waits for it and is
        // then made afresh, so its answer is the newest one and is not taken from the earlier read.
        var (state, sequence) = await ReadInTurnAsync(rootPath);
        var applied = Apply(state, sequence, fromLaunch: true);
        if (applied && state == InstallationRecoveryState.NothingRecorded && !_isRecovering)
        {
            return null;
        }

        // Recorded, being recovered, busy or unreadable: the game is not started.
        return LaunchBlockReason ?? AppStrings.RecoveryLaunchUncertain;
    }

    /// <summary>
    /// "Check again": one more read of the state through <see cref="ReloadAsync"/> (the queued,
    /// numbered read with its time limit). Does nothing while it is unavailable
    /// (<see cref="CanCheckAgain"/>). A definite answer replaces the notice: nothing recorded
    /// releases Launch, a recorded change shows the banner; a busy or failed read keeps the notice.
    /// </summary>
    /// <exception cref="InvalidOperationException">Called off the UI thread.</exception>
    internal Task CheckAgainAsync()
    {
        Dispatcher.UIThread.VerifyAccess();
        return CanCheckAgain ? ReloadAsync() : Task.CompletedTask;
    }

    /// <summary>
    /// A result elsewhere on the page told the user to use "Recover now". Once the banner with the
    /// button is shown (now, or after the next read), <see cref="AttentionRequested"/> is raised.
    /// </summary>
    internal void RequestAttention()
    {
        _attentionPending = true;
        RaiseAttentionIfShown();
    }

    /// <summary>
    /// The gate, the records, the game's status or its registration changed: the availability
    /// texts are read again. A recovery result about another game folder than the one registered
    /// now (the path was forgotten or another location was chosen) is withdrawn.
    /// </summary>
    internal void Refresh()
    {
        if (_resultTitle is not null && !_isRecovering
            && !string.Equals(_rootPath(), _resultRootPath, StringComparison.Ordinal))
        {
            _resultTitle = null;
        }

        foreach (var property in StateProperties)
        {
            OnPropertyChanged(property);
        }
    }

    /// <summary>The read takes the game's lock for a moment, so it waits while this window changes a game.</summary>
    private bool CanReadNow => _gate is not ({ BlocksGameActions: true } or { IsGameOperationRunning: true });

    /// <summary>
    /// Queues one read behind the read this window made last and gives it the next number. The
    /// number is taken and the read queued before the first await, so the order of the numbers is
    /// the order in which the reads run and end.
    /// </summary>
    private async Task<(InstallationRecoveryState State, long Sequence)> ReadInTurnAsync(string rootPath)
    {
        var sequence = ++_readsQueued;
        var previous = _lastRead;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _lastRead = done.Task;
        _readsInFlight++;
        NotifyCheckAgain();
        try
        {
            // Never faults: every read ends through this finally.
            await previous;
            return (await ReadAsync(rootPath), sequence);
        }
        finally
        {
            _readsInFlight--;
            done.SetResult();
            NotifyCheckAgain();
        }
    }

    /// <summary>
    /// One read through the Core contract; an exception, a value the contract does not define and a
    /// read that does not end within <see cref="ReadTimeLimit"/> are logged and count as unavailable
    /// (fail closed). A read past its limit is asked to stop and then abandoned: this method returns
    /// so the next queued read can start, and the abandoned read's late result goes nowhere.
    /// </summary>
    private async Task<InstallationRecoveryState> ReadAsync(string rootPath)
    {
        using var timeLimit = new CancellationTokenSource(_readTimeLimit);
        Task<InstallationRecoveryState>? read = null;
        try
        {
            read = _installation!.CheckRecoveryAsync(_gameId, rootPath, timeLimit.Token);
            var state = await read.WaitAsync(timeLimit.Token);
            if (!Enum.IsDefined(state))
            {
                _logger.LogError("Reading the recovery state of {GameId} gave an undefined value", _gameId);
                return InstallationRecoveryState.Unavailable;
            }

            return state;
        }
        catch (OperationCanceledException) when (timeLimit.IsCancellationRequested)
        {
            _logger.LogError(
                "Reading the recovery state of {GameId} did not end within {Seconds} s",
                _gameId,
                _readTimeLimit.TotalSeconds);
            ObserveAbandoned(read);
            return InstallationRecoveryState.Unavailable;
        }
#pragma warning disable CA1031 // A failed read is logged by type and treated as "nothing is known" (fail closed).
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Reading the recovery state of {GameId} failed with {ExceptionType}", _gameId, exception.GetType().FullName);
            return InstallationRecoveryState.Unavailable;
        }
    }

    /// <summary>An abandoned read that fails later is observed, so its exception is not reported as unobserved.</summary>
    private static void ObserveAbandoned(Task? read)
    {
        if (read is { IsCompleted: false })
        {
            _ = read.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    /// <param name="fromLaunch">
    /// True for the launch path's read: a busy or failed read makes the state unknown, because the
    /// last definite answer can no longer be relied on for starting the game.
    /// </param>
    /// <returns>False when a newer answer was applied meanwhile: this older result is dropped.</returns>
    private bool Apply(InstallationRecoveryState state, long sequence, bool fromLaunch)
    {
        if (sequence <= _newestApplied)
        {
            return false;
        }

        _newestApplied = sequence;
        switch (state)
        {
            case InstallationRecoveryState.NothingRecorded:
                SetKnowledge(Knowledge.NothingRecorded, inconclusive: false);
                break;
            case InstallationRecoveryState.InterruptedChangeRecorded:
                SetKnowledge(Knowledge.Recorded, inconclusive: false);
                break;
            case InstallationRecoveryState.Busy:
            case InstallationRecoveryState.Unavailable:
                if (_knowledge == Knowledge.Unknown || (fromLaunch && _knowledge == Knowledge.NothingRecorded))
                {
                    // Nothing definite is known: Launch waits with "could not check".
                    SetKnowledge(Knowledge.Unknown, inconclusive: true);
                }

                // Otherwise a recorded change stays recorded and keeps Launch blocked.
                break;
            default:
                throw new InvalidOperationException($"Unsupported recovery state {state}.");
        }

        return true;
    }

    /// <summary>
    /// When this window's changes of games end, the state is read again for a game whose overview
    /// asked for it, also when that read had to wait for those changes: an install or uninstall
    /// recovers first, and a recovery may have failed.
    /// </summary>
    private void OnGateChanged()
    {
        Refresh();
        if (_readRequested && CanReadNow)
        {
            _ = ReloadAsync();
        }
    }

    /// <summary>
    /// The next operation of this window on this game (install, update, uninstall, loader action,
    /// verification, switch or repair, or one whose game is not known) withdraws a "recovered"
    /// result: it no longer describes the game. A failure or "not recovered" result stays until
    /// a read finds nothing recorded (see <see cref="SetKnowledge"/>), the folder changes or the
    /// overview opens again. Only the result changes: what is recorded and Launch are unaffected.
    /// </summary>
    private void OnGameOperationGamesChanged()
    {
        if (_isRecovering
            || _resultTitle is null
            || _resultTone != StatusTone.Success
            || _gate?.IsGameOperationRunningFor(_gameId) != true)
        {
            return;
        }

        _resultTitle = null;
        Refresh();
    }

    private async Task RecoverAsync()
    {
        if (!CanRecover || _installation is null || _rootPath() is not { } rootPath)
        {
            return;
        }

        IDisposable? operation = null;
        InstallationResult? result = null;
        try
        {
            // Counted before the first await: "Remove all mods", a repair and a switch cannot start
            // meanwhile, and this game's install, update, uninstall and loader actions wait for it.
            _isRecovering = true;
            _resultTitle = null;
            _resultRootPath = rootPath;
            // A read that started before the recovery describes the state before it: its result
            // is not applied over the recovery's own result.
            _newestApplied = _readsQueued;
            operation = _gate?.BeginRecovery(_gameId);
            Refresh();
            result = await _installation.RecoverAsync(_gameId, rootPath, CancellationToken.None);
            ShowResult(result);
        }
#pragma warning disable CA1031 // The failure is shown and logged by type; a recovery never leaves the gate closed.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.LogError("Recovering {GameId} failed unexpectedly with {ExceptionType}", _gameId, exception.GetType().FullName);
            SetResult(StatusTone.Danger, AppStrings.RecoveryFailedTitle, AppStrings.RecoveryUnexpectedMessage);
        }
        finally
        {
            _isRecovering = false;
            try
            {
                operation?.Dispose();
            }
#pragma warning disable CA1031 // A failing listener must not leave the banner busy; the gate has already changed its state.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                _logger.LogError("A game-change listener failed with {ExceptionType}", exception.GetType().FullName);
            }

            Refresh();
            RecordedChanged?.Invoke(this, EventArgs.Empty);
        }

        if (result is not null)
        {
            _logger.LogInformation("Recovery of {GameId} ended with {Outcome}", _gameId, result.Outcome);
        }

        // What is recorded now is read again rather than inferred from the result.
        await ReloadAsync();
    }

    private void ShowResult(InstallationResult result)
    {
        switch (result.Outcome)
        {
            case InstallationOutcome.Succeeded:
                SetKnowledge(Knowledge.NothingRecorded, inconclusive: false);
                SetResult(StatusTone.Success, AppStrings.RecoveryDoneTitle, AppStrings.RecoveryDoneMessage);
                break;
            case InstallationOutcome.RecoveryRequired:
                SetResult(StatusTone.Danger, AppStrings.RecoveryFailedTitle, AppStrings.RecoveryFailedMessage);
                break;
            case InstallationOutcome.Rejected:
            case InstallationOutcome.Conflict:
            case InstallationOutcome.Busy:
            case InstallationOutcome.Cancelled:
            case InstallationOutcome.RolledBack:
            case InstallationOutcome.PlanChanged:
                SetResult(
                    StatusTone.Warning,
                    AppStrings.RecoveryNotDoneTitle,
                    AppStrings.Format(AppStrings.RecoveryNotDoneMessage, InstallationResultTexts.Message(result)));
                break;
            default:
                throw new InvalidOperationException($"Unsupported installation outcome {result.Outcome}.");
        }
    }

    private void SetResult(StatusTone tone, string title, string message)
    {
        _resultTone = tone;
        _resultTitle = title;
        _resultMessage = message;
    }

    private void SetKnowledge(Knowledge knowledge, bool inconclusive)
    {
        if (_knowledge == knowledge && _readInconclusive == inconclusive)
        {
            return;
        }

        _knowledge = knowledge;
        _readInconclusive = inconclusive;
        if (knowledge == Knowledge.NothingRecorded)
        {
            // Nothing to recover: a pending request to show the banner has nothing to show.
            _attentionPending = false;
            if (_resultTone != StatusTone.Success)
            {
                // A stale failure message is withdrawn once nothing is recorded any more.
                _resultTitle = null;
            }
        }

        Refresh();
        RecordedChanged?.Invoke(this, EventArgs.Empty);
        RaiseAttentionIfShown();
    }

    private void NotifyCheckAgain()
    {
        OnPropertyChanged(nameof(CanCheckAgain));
        OnPropertyChanged(nameof(CheckAgainHelp));
        OnPropertyChanged(nameof(IsCheckingAgain));
    }

    private void RaiseAttentionIfShown()
    {
        if (_attentionPending && IsRecorded)
        {
            _attentionPending = false;
            AttentionRequested?.Invoke(this, EventArgs.Empty);
        }
    }
}
