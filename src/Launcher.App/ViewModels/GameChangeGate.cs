using Launcher.App.Resources;

namespace Launcher.App.ViewModels;

/// <summary>
/// Keeps "Remove all mods" and the per-game install, update, uninstall and loader operations
/// out of each other's way, in both directions. While "Remove all mods" runs, the per-game
/// actions are disabled with that reason, so nothing changes a game between two steps of the
/// confirmed list. While a per-game operation is in flight, "Remove all mods" can be neither
/// requested nor confirmed, so a run never starts on a game that is being changed. Each side
/// reads the other's state and sets its own on the UI thread without an await in between, so
/// the check and the start that follows it cannot be interleaved. The removal service checks
/// the records again itself; this only covers the launcher's own buttons.
/// A repair is both: it uninstalls and installs in two steps, so like "Remove all mods" it
/// disables the other per-game actions while it runs (nothing may change the game between its
/// steps), and like a per-game operation it keeps "Remove all mods" from starting.
/// A profile switch (ADR 0011) is a third such state with its own reason; it also disables Launch
/// for the game it switches. A switch that another launcher window runs is seen per game through
/// <see cref="OtherWindowSwitchProbe"/>, which probes that window's lock file at most every
/// <see cref="OtherWindowProbeInterval"/>, and blocks only that game's actions and Launch; the
/// commands read the gate themselves when they run.
/// "Recover now" (ADR 0013, O7) counts as a per-game operation and, like a repair, keeps the
/// install, update, uninstall and loader actions of its game waiting while it runs; the actions
/// of other games stay available.
/// Every per-game operation names its game (ADR 0013, item 32): while this window installs,
/// updates, uninstalls, verifies, plans a switch for, recovers or changes the loader of a game,
/// Launch of that game is disabled with a reason, also before the operation has taken the game's
/// lock; other games stay launchable.
/// </summary>
public sealed class GameChangeGate
{
    private bool _isRemoveAllRunning;
    private int _gameOperations;
    private readonly Dictionary<string, int> _operationGameIds = new(StringComparer.Ordinal);
    private int _operationsOfAnyGame;
    private bool _tellingBeginUndone;
    private int _repairs;
    private readonly List<string?> _repairGameIds = [];
    private readonly List<string> _recoveryGameIds = [];
    private int _switches;
    private string? _switchGameId;
    private readonly Dictionary<string, (long At, bool Running)> _probes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long At, bool Running)> _repairProbes = new(StringComparer.Ordinal);

    /// <summary>True from the moment a confirmed "Remove all mods" run starts until it has reported back.</summary>
    public bool IsRemoveAllRunning => _isRemoveAllRunning;

    /// <summary>True from the moment a confirmed repair starts until it has reported back.</summary>
    public bool IsRepairRunning => _repairs > 0;

    /// <summary>True from the moment a confirmed profile switch starts until it has reported back.</summary>
    public bool IsSwitchRunning => _switches > 0;

    /// <summary>
    /// True while another launcher window holds this game's switch lock (decision D10). Probed per
    /// game at most every <see cref="OtherWindowProbeInterval"/>; a probe that throws counts as
    /// running, so an unknown state blocks only this game's actions.
    /// </summary>
    public bool IsSwitchRunningElsewhere(string gameId)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        if (OtherWindowSwitchProbe is not { } probe)
        {
            return false;
        }

        var now = Environment.TickCount64;
        if (_probes.TryGetValue(gameId, out var cached) && now - cached.At < (long)OtherWindowProbeInterval.TotalMilliseconds)
        {
            return cached.Running;
        }

        bool running;
        try
        {
            running = probe(gameId);
        }
#pragma warning disable CA1031 // A probe that fails is treated as a switch that runs (fail closed, this game only).
        catch (Exception)
#pragma warning restore CA1031
        {
            running = true;
        }

        _probes[gameId] = (now, running);
        return running;
    }

    /// <summary>
    /// True while another launcher window repairs a mod of this game (it holds the repair's note).
    /// Probed per game at most every <see cref="OtherWindowProbeInterval"/>; a probe that throws
    /// counts as running. Only Launch of that game waits for it (ADR 0012, section 6).
    /// </summary>
    public bool IsRepairRunningElsewhere(string gameId)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        if (OtherWindowRepairProbe is not { } probe)
        {
            return false;
        }

        var now = Environment.TickCount64;
        if (_repairProbes.TryGetValue(gameId, out var cached) && now - cached.At < (long)OtherWindowProbeInterval.TotalMilliseconds)
        {
            return cached.Running;
        }

        bool running;
        try
        {
            running = probe(gameId);
        }
#pragma warning disable CA1031 // A probe that fails is treated as a repair that runs (fail closed, this game's Launch only).
        catch (Exception)
#pragma warning restore CA1031
        {
            running = true;
        }

        _repairProbes[gameId] = (now, running);
        return running;
    }

    /// <summary>Asks whether another launcher window repairs a mod of a game; null when this run keeps no repair notes.</summary>
    internal Func<string, bool>? OtherWindowRepairProbe { get; set; }

    /// <summary>True when another launcher window switches any of the probed games; "Remove all mods" waits for it.</summary>
    public bool IsAnySwitchRunningElsewhere => ProbedGameIds.Any(IsSwitchRunningElsewhere);

    /// <summary>Asks whether another launcher window is switching a game; null when profiles are unavailable.</summary>
    internal Func<string, bool>? OtherWindowSwitchProbe { get; set; }

    /// <summary>The games whose switch locks are probed for "Remove all mods".</summary>
    internal IReadOnlyList<string> ProbedGameIds { get; set; } = [];

    internal TimeSpan OtherWindowProbeInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// True while "Remove all mods", a repair or a profile switch runs in this window: the
    /// per-game actions are disabled with the reason. A switch in another window blocks only its
    /// own game: see <see cref="BlocksGameActionsFor"/>.
    /// </summary>
    public bool BlocksGameActions => _isRemoveAllRunning || _repairs > 0 || _switches > 0;

    /// <summary>
    /// True while the actions of this game are blocked: by this window's runs, by a recovery of
    /// the game in this window, or by a switch of the game in another window.
    /// </summary>
    public bool BlocksGameActionsFor(string? gameId) =>
        BlocksGameActions
        || (gameId is { Length: > 0 } && (IsRecoveryRunningFor(gameId) || IsSwitchRunningElsewhere(gameId)));

    /// <summary>Why <see cref="BlocksGameActionsFor"/> is true.</summary>
    public string BlockedReasonFor(string? gameId) => BlocksGameActions
        ? BlockedReason
        : gameId is { Length: > 0 } && IsRecoveryRunningFor(gameId)
            ? AppStrings.RecoveryBlocksActions
            : AppStrings.ProfileSwitchRunningElsewhere;

    /// <summary>True from the moment "Recover now" for this game starts in this window until it has reported back.</summary>
    public bool IsRecoveryRunningFor(string gameId) => _recoveryGameIds.Contains(gameId, StringComparer.Ordinal);

    /// <summary>The reason while this game's actions are blocked, else null.</summary>
    public string? CurrentBlockedReasonFor(string? gameId) => BlocksGameActionsFor(gameId) ? BlockedReasonFor(gameId) : null;

    /// <summary>True while this window's runs disable Launch of the game (<see cref="LaunchBlockReason"/>).</summary>
    public bool BlocksLaunch(string gameId) => LaunchBlockReason(gameId) is not null;

    /// <summary>
    /// Why Launch of this game is disabled by this window's runs, or null (ADR 0012, section 6;
    /// ADR 0013, item 32): a switch or a repair of the game, "Remove all mods", which touches every
    /// game, or any other operation of this window on the game. Whichever launch method is set.
    /// </summary>
    public string? LaunchBlockReason(string gameId)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        if (_switches > 0 && string.Equals(_switchGameId, gameId, StringComparison.Ordinal))
        {
            return AppStrings.ProfileSwitchLaunchBlocked;
        }

        if (_repairGameIds.Any(repairGameId => repairGameId is null || string.Equals(repairGameId, gameId, StringComparison.Ordinal)))
        {
            return AppStrings.RepairLaunchBlocked;
        }

        if (_isRemoveAllRunning)
        {
            return AppStrings.RemoveAllLaunchBlocked;
        }

        // Any other operation of this window on this game (item 32), from before it takes the
        // game's lock until it has reported back.
        return IsGameOperationRunningFor(gameId) ? AppStrings.GameOperationLaunchBlocked : null;
    }

    /// <summary>
    /// True while this window runs a per-game operation on this game (install, update, uninstall,
    /// loader, verify, switch planning, switch, repair or recovery), or one whose game is not known.
    /// </summary>
    public bool IsGameOperationRunningFor(string gameId)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        return _operationsOfAnyGame > 0 || _operationGameIds.ContainsKey(gameId);
    }

    /// <summary>True while at least one per-game install, update, uninstall, loader, verify or repair operation is in flight.</summary>
    public bool IsGameOperationRunning => _gameOperations > 0;

    /// <summary>Why the per-game actions are disabled while <see cref="BlocksGameActions"/> is true.</summary>
    public string BlockedReason => _isRemoveAllRunning
        ? AppStrings.RemoveAllBlocksActions
        : _switches > 0
            ? AppStrings.ProfileSwitchBlocksActions
            : AppStrings.RepairBlocksActions;

    /// <summary>
    /// The reason while the gate is closed, else null. Besides installing and uninstalling, the
    /// actions a run depends on wait as well: refreshing the catalog, removing a finished
    /// download from the list and changing a game's registration.
    /// </summary>
    public string? CurrentBlockedReason => BlocksGameActions ? BlockedReason : null;

    /// <summary>Raised on the UI thread when <see cref="BlocksGameActions"/> may have changed.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised on the UI thread when <see cref="IsGameOperationRunning"/> changed.</summary>
    public event EventHandler? GameOperationsChanged;

    /// <summary>
    /// Raised on the UI thread when a game started or ended having an operation of this window
    /// (<see cref="IsGameOperationRunningFor"/>), so <see cref="LaunchBlockReason"/> may have changed.
    /// </summary>
    public event EventHandler? GameOperationGamesChanged;

    /// <summary>The state is set before anyone is told, so a failing listener cannot leave it behind.</summary>
    internal void SetRemoveAllRunning(bool value)
    {
        if (_isRemoveAllRunning == value)
        {
            return;
        }

        _isRemoveAllRunning = value;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Counts one per-game operation on <paramref name="gameId"/> from now until the returned scope
    /// is disposed; Launch of that game is disabled meanwhile. The caller checks
    /// <see cref="IsRemoveAllRunning"/> first and calls this before its first await.
    /// </summary>
    internal IDisposable BeginGameOperation(string gameId)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        return BeginOperation(gameId);
    }

    /// <param name="gameId">The game, or null when it is not known: then Launch of every game waits.</param>
    private GameOperation BeginOperation(string? gameId)
    {
        _gameOperations++;
        var gameStarted = AddOperationGame(gameId);
        var operationsRaised = false;
        var gamesRaised = false;
        try
        {
            if (_gameOperations == 1)
            {
                operationsRaised = true;
                GameOperationsChanged?.Invoke(this, EventArgs.Empty);
            }

            if (gameStarted)
            {
                gamesRaised = true;
                GameOperationGamesChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch
        {
            // Nobody receives the scope, so nobody could end this operation.
            _gameOperations--;
            var gameEnded = RemoveOperationGame(gameId);
            TellBeginUndone(operationsRaised && _gameOperations == 0, gamesRaised && gameEnded);
            throw;
        }

        return new GameOperation(this, gameId);
    }

    /// <summary>
    /// After a begin whose listener threw was undone: the listeners already told that an operation
    /// (or the game's operation) started are told again, so none of them keeps a state that no
    /// scope will ever end. Never from within itself (a listener that begins and fails again does
    /// not recurse), and a listener that throws now does not replace the original failure.
    /// </summary>
    private void TellBeginUndone(bool operations, bool games)
    {
        if (_tellingBeginUndone || !(operations || games))
        {
            return;
        }

        _tellingBeginUndone = true;
        try
        {
            if (operations)
            {
                Raise(GameOperationsChanged);
            }

            if (games)
            {
                Raise(GameOperationGamesChanged);
            }
        }
        finally
        {
            _tellingBeginUndone = false;
        }

        void Raise(EventHandler? handler)
        {
            try
            {
                handler?.Invoke(this, EventArgs.Empty);
            }
#pragma warning disable CA1031 // The begin already fails with the first listener's exception, which the caller receives.
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }
    }

    /// <summary>True when the game had no operation before.</summary>
    private bool AddOperationGame(string? gameId)
    {
        if (gameId is null)
        {
            return ++_operationsOfAnyGame == 1;
        }

        var count = _operationGameIds.GetValueOrDefault(gameId) + 1;
        _operationGameIds[gameId] = count;
        return count == 1;
    }

    /// <summary>True when the game has no operation any more.</summary>
    private bool RemoveOperationGame(string? gameId)
    {
        if (gameId is null)
        {
            return --_operationsOfAnyGame == 0;
        }

        var count = _operationGameIds.GetValueOrDefault(gameId) - 1;
        if (count > 0)
        {
            _operationGameIds[gameId] = count;
            return false;
        }

        _operationGameIds.Remove(gameId);
        return true;
    }

    /// <summary>
    /// Marks a repair as running until the returned scope is disposed, and counts it as a
    /// per-game operation for the same time. The caller checks <see cref="IsRemoveAllRunning"/>
    /// and <see cref="IsGameOperationRunning"/> first and calls this before its first await.
    /// </summary>
    /// <param name="gameId">The game whose mod is repaired; Launch of that game is disabled meanwhile. Null blocks every game's Launch.</param>
    internal IDisposable BeginRepair(string? gameId = null)
    {
        var operation = BeginOperation(gameId);
        _repairs++;
        _repairGameIds.Add(gameId);
        if (_repairs == 1)
        {
            try
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
            catch
            {
                // Nobody receives the scope, so nobody could end this repair.
                _repairs--;
                _repairGameIds.Remove(gameId);
                operation.Dispose();
                throw;
            }
        }

        return new Repair(this, operation, gameId);
    }

    /// <summary>
    /// Marks a profile switch of the game as running until the returned scope is disposed, and
    /// counts it as a per-game operation for the same time. The caller checks the other states
    /// first and calls this before its first await.
    /// </summary>
    internal IDisposable BeginSwitch(string gameId)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        var operation = BeginGameOperation(gameId);
        _switches++;
        _switchGameId = gameId;
        if (_switches == 1)
        {
            try
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
            catch
            {
                // Nobody receives the scope, so nobody could end this switch.
                _switches--;
                _switchGameId = null;
                operation.Dispose();
                throw;
            }
        }

        return new Switch(this, operation);
    }

    /// <summary>
    /// Marks "Recover now" for the game as running until the returned scope is disposed, and
    /// counts it as a per-game operation for the same time: the game's own actions wait for it
    /// (<see cref="BlocksGameActionsFor"/>), and "Remove all mods", a repair and a switch cannot
    /// start meanwhile. The caller checks the other states first and calls this before its first await.
    /// </summary>
    internal IDisposable BeginRecovery(string gameId)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        var operation = BeginGameOperation(gameId);
        _recoveryGameIds.Add(gameId);
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            // Nobody receives the scope, so nobody could end this recovery.
            _recoveryGameIds.Remove(gameId);
            operation.Dispose();
            throw;
        }

        return new Recovery(this, operation, gameId);
    }

    private void EndRecovery(IDisposable operation, string gameId)
    {
        _recoveryGameIds.Remove(gameId);
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            operation.Dispose();
        }
    }

    private void EndSwitch(IDisposable operation)
    {
        _switches--;
        if (_switches == 0)
        {
            _switchGameId = null;
        }

        try
        {
            if (_switches == 0)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            operation.Dispose();
        }
    }

    private void EndRepair(IDisposable operation, string? gameId)
    {
        _repairs--;
        _repairGameIds.Remove(gameId);
        try
        {
            if (_repairs == 0)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            operation.Dispose();
        }
    }

    private void EndGameOperation(string? gameId)
    {
        _gameOperations--;
        var gameEnded = RemoveOperationGame(gameId);
        try
        {
            if (_gameOperations == 0)
            {
                GameOperationsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            if (gameEnded)
            {
                GameOperationGamesChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private sealed class Repair(GameChangeGate gate, IDisposable operation, string? gameId) : IDisposable
    {
        private bool _ended;

        public void Dispose()
        {
            if (_ended)
            {
                return;
            }

            _ended = true;
            gate.EndRepair(operation, gameId);
        }
    }

    private sealed class Recovery(GameChangeGate gate, IDisposable operation, string gameId) : IDisposable
    {
        private bool _ended;

        public void Dispose()
        {
            if (_ended)
            {
                return;
            }

            _ended = true;
            gate.EndRecovery(operation, gameId);
        }
    }

    private sealed class Switch(GameChangeGate gate, IDisposable operation) : IDisposable
    {
        private bool _ended;

        public void Dispose()
        {
            if (_ended)
            {
                return;
            }

            _ended = true;
            gate.EndSwitch(operation);
        }
    }

    private sealed class GameOperation(GameChangeGate gate, string? gameId) : IDisposable
    {
        private bool _ended;

        public void Dispose()
        {
            if (_ended)
            {
                return;
            }

            _ended = true;
            gate.EndGameOperation(gameId);
        }
    }
}
