using System.Security.Cryptography;
using System.Text;
using Launcher.Core.Mods;

namespace Launcher.Core.Installations;

/// <summary>What the launcher's records say it manages in one game. It carries no paths.</summary>
/// <param name="ModIds">The recorded mods, in the order they would be removed.</param>
/// <param name="HasManagedLoader">True when the launcher records a BepInEx loader it installed itself.</param>
/// <param name="NeedsRecovery">
/// True when an interrupted operation is recorded for the game, so the loader state is not known
/// yet. Once the mods are gone the state is read again, and a loader that then turns out to be
/// the launcher's own is removed as well.
/// </param>
public sealed record ManagedGameContent(
    string GameId,
    IReadOnlyList<string> ModIds,
    bool HasManagedLoader,
    bool NeedsRecovery = false)
{
    /// <summary>
    /// True when the loader state could not be read (unavailable or incompatible), so the
    /// records may hold a loader that cannot be seen. The game is listed even without mods, and
    /// a run stops at it unless the state can be read by then.
    /// </summary>
    public bool LoaderStateUnknown { get; init; }

    /// <summary>
    /// Ties this entry to the game folder it was read for: a keyed digest of the normalised
    /// root path, valid only for the service instance that produced the plan. It is not a path
    /// and cannot be turned back into one. Null when the entry was not produced by a plan.
    /// </summary>
    public string? RootBinding { get; init; }
}

/// <summary>Everything "remove all mods" would touch, read from the ownership records.</summary>
/// <param name="IsAvailable">False when the ownership records could not be read; nothing is planned then.</param>
public sealed record ManagedModRemovalPlan(bool IsAvailable, IReadOnlyList<ManagedGameContent> Games)
{
    public static ManagedModRemovalPlan Unavailable { get; } = new(false, []);

    public bool IsEmpty => Games.Count == 0;

    public int ModCount => Games.Sum(game => game.ModIds.Count);

    public int LoaderCount => Games.Count(game => game.HasManagedLoader);
}

public enum ManagedModRemovalStepKind
{
    Mod,
    Loader
}

/// <summary>One uninstall that is about to run. <see cref="Index"/> counts from 1.</summary>
public sealed record ManagedModRemovalStep(
    string GameId,
    ManagedModRemovalStepKind Kind,
    string? ModId,
    int Index,
    int Total);

public enum ManagedModRemovalOutcome
{
    /// <summary>The records list no mod and no managed loader.</summary>
    NothingToRemove,

    /// <summary>Every recorded mod and managed loader was removed by the existing uninstall operations.</summary>
    Completed,

    /// <summary>An uninstall did not succeed. Nothing after it was attempted.</summary>
    Failed,

    /// <summary>The caller cancelled. Nothing after the current step was attempted.</summary>
    Cancelled,

    /// <summary>The ownership records could not be read. Nothing was attempted.</summary>
    Unavailable,

    /// <summary>
    /// The records, a game folder or a loader state no longer match the list that was confirmed.
    /// Nothing that was not confirmed was removed; when this is found during a run, the
    /// uninstalls before it stay done and nothing after it is attempted.
    /// </summary>
    PlanChanged
}

/// <summary>The step that stopped the run, with the uninstall operation's own result.</summary>
/// <param name="ExceptionType">The type name of an unexpected exception, for logging; never its message.</param>
public sealed record ManagedModRemovalFailure(
    string GameId,
    ManagedModRemovalStepKind Kind,
    string? ModId,
    InstallationResult Result,
    string? ExceptionType = null);

/// <param name="RestoredGameIds">Games whose recorded mods and managed loader were all removed in this run.</param>
/// <param name="Remaining">What the records still list after the run; unavailable when they could not be re-read.</param>
public sealed record ManagedModRemovalResult(
    ManagedModRemovalOutcome Outcome,
    IReadOnlyList<string> RestoredGameIds,
    int RemovedModCount,
    int RemovedLoaderCount,
    ManagedModRemovalFailure? Failure,
    ManagedModRemovalPlan Remaining);

/// <summary>
/// Restores every managed game to its original files by running the existing uninstall
/// operations one after another. It adds no way to delete a file.
/// </summary>
public interface IManagedModRemovalService
{
    /// <summary>Reads what would be removed. Changes nothing.</summary>
    Task<ManagedModRemovalPlan> PlanAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Uninstalls every recorded mod and then the managed loader of each game, in plan order.
    /// Stops at the first uninstall that does not succeed and leaves that operation's journal
    /// and rollback state exactly as the uninstall operation left it.
    /// </summary>
    /// <param name="confirmedPlan">
    /// The plan the user confirmed. When the records list anything else by now, or a game is
    /// registered at another folder, nothing is removed and the outcome is
    /// <see cref="ManagedModRemovalOutcome.PlanChanged"/>. Null skips this comparison.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the run between two uninstalls. An uninstall that has started is never cancelled:
    /// it finishes, or fails and rolls back, by its own rules.
    /// </param>
    Task<ManagedModRemovalResult> RemoveAllAsync(
        ManagedModRemovalPlan? confirmedPlan,
        IProgress<ManagedModRemovalStep>? progress,
        CancellationToken cancellationToken);
}

/// <summary>
/// Orchestration only: every change is made by <see cref="IModInstallationService.UninstallAsync"/>
/// or <see cref="IBepInExLoaderService.UninstallAsync"/>, with their ownership, journal and
/// rollback rules. There is no retry, repair, skip or force path. A run removes only what the
/// confirmed plan listed, at the folder it was listed for, and stops as soon as the records,
/// a folder or a loader state say something else.
/// </summary>
public sealed class ManagedModRemovalService : IManagedModRemovalService
{
    private readonly IInstalledModsSource _ownershipRecords;
    private readonly IGameInstallationService _games;
    private readonly IModInstallationService _mods;
    private readonly IBepInExLoaderService _loader;
    private readonly byte[] _bindingKey = RandomNumberGenerator.GetBytes(32);

    /// <param name="ownershipRecords">
    /// The launcher's own installation records. A development preview must never be passed here.
    /// </param>
    public ManagedModRemovalService(
        IInstalledModsSource ownershipRecords,
        IGameInstallationService games,
        IModInstallationService mods,
        IBepInExLoaderService loader)
    {
        ArgumentNullException.ThrowIfNull(ownershipRecords);
        ArgumentNullException.ThrowIfNull(games);
        ArgumentNullException.ThrowIfNull(mods);
        ArgumentNullException.ThrowIfNull(loader);
        _ownershipRecords = ownershipRecords;
        _games = games;
        _mods = mods;
        _loader = loader;
    }

    public async Task<ManagedModRemovalPlan> PlanAsync(CancellationToken cancellationToken)
    {
        var targets = await ReadTargetsAsync(cancellationToken);
        return targets is null
            ? ManagedModRemovalPlan.Unavailable
            : new ManagedModRemovalPlan(true, targets.Select(target => target.Content).ToList());
    }

    public async Task<ManagedModRemovalResult> RemoveAllAsync(
        ManagedModRemovalPlan? confirmedPlan,
        IProgress<ManagedModRemovalStep>? progress,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return await FinishAsync(ManagedModRemovalOutcome.Cancelled, [], 0, 0, null);
        }

        IReadOnlyList<Target>? targets;
        try
        {
            targets = await ReadTargetsAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return await FinishAsync(ManagedModRemovalOutcome.Cancelled, [], 0, 0, null);
        }
#pragma warning disable CA1031 // Nothing has been changed yet; an unreadable state is reported, not thrown.
        catch (Exception)
#pragma warning restore CA1031
        {
            targets = null;
        }

        if (targets is null)
        {
            return new ManagedModRemovalResult(
                ManagedModRemovalOutcome.Unavailable, [], 0, 0, null, ManagedModRemovalPlan.Unavailable);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return await FinishAsync(ManagedModRemovalOutcome.Cancelled, [], 0, 0, null);
        }

        var current = new ManagedModRemovalPlan(true, targets.Select(target => target.Content).ToList());
        if (confirmedPlan is not null && !SameContent(confirmedPlan, current))
        {
            return new ManagedModRemovalResult(ManagedModRemovalOutcome.PlanChanged, [], 0, 0, null, current);
        }

        if (targets.Count == 0)
        {
            return new ManagedModRemovalResult(ManagedModRemovalOutcome.NothingToRemove, [], 0, 0, null, current);
        }

        var total = targets.Sum(target => target.Content.ModIds.Count + (target.Content.HasManagedLoader ? 1 : 0));
        var index = 0;
        var removedMods = 0;
        var removedLoaders = 0;
        var restored = new List<string>();
        foreach (var target in targets)
        {
            var gameId = target.Content.GameId;
            foreach (var modId in target.Content.ModIds)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return await FinishAsync(ManagedModRemovalOutcome.Cancelled, restored, removedMods, removedLoaders, null);
                }

                progress?.Report(new ManagedModRemovalStep(gameId, ManagedModRemovalStepKind.Mod, modId, ++index, total));
                // The uninstall never sees the run's token: stopping takes effect between steps only.
                var failure = await RunAsync(
                    gameId,
                    ManagedModRemovalStepKind.Mod,
                    modId,
                    () => _mods.UninstallAsync(new ModUninstallCommand(gameId, target.RootPath, modId), CancellationToken.None));
                if (failure is not null)
                {
                    return await FinishAsync(ManagedModRemovalOutcome.Failed, restored, removedMods, removedLoaders, failure);
                }

                removedMods++;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return await FinishAsync(ManagedModRemovalOutcome.Cancelled, restored, removedMods, removedLoaders, null);
            }

            // The game's records are read again before its loader is touched and before it counts
            // as restored. A mod installed in the meantime was never confirmed: it stays, and so
            // does the loader it needs.
            IReadOnlyList<string>? recordedNow;
            try
            {
                recordedNow = await ReadRecordedModIdsAsync(gameId);
            }
#pragma warning disable CA1031 // Unreadable records stop the run and are reported; they must not skip a check.
            catch (Exception)
#pragma warning restore CA1031
            {
                recordedNow = null;
            }

            if (recordedNow is null)
            {
                var failure = new ManagedModRemovalFailure(
                    gameId,
                    ManagedModRemovalStepKind.Loader,
                    null,
                    new InstallationResult(
                        InstallationOutcome.Rejected,
                        "The installation records could not be read again, so nothing more was changed."));
                return await FinishAsync(ManagedModRemovalOutcome.Failed, restored, removedMods, removedLoaders, failure);
            }

            if (recordedNow.Count > 0)
            {
                return await FinishAsync(ManagedModRemovalOutcome.PlanChanged, restored, removedMods, removedLoaders, null);
            }

            if (_loader.SupportsGame(gameId))
            {
                // The loader state is read again here: the plan may be stale, and removing the
                // mods can have finished an interrupted operation that hid the loader state.
                BepInExLoaderStatus status;
                try
                {
                    status = await _loader.GetStatusAsync(gameId, target.RootPath, CancellationToken.None);
                }
#pragma warning disable CA1031 // An unexpected failure stops the run and is reported; it must not skip a game.
                catch (Exception exception)
#pragma warning restore CA1031
                {
                    var failure = Unexpected(gameId, ManagedModRemovalStepKind.Loader, null, exception);
                    return await FinishAsync(ManagedModRemovalOutcome.Failed, restored, removedMods, removedLoaders, failure);
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    return await FinishAsync(ManagedModRemovalOutcome.Cancelled, restored, removedMods, removedLoaders, null);
                }

                if (IsManagedLoader(status.State))
                {
                    if (!target.Content.HasManagedLoader && !target.Content.NeedsRecovery)
                    {
                        // The confirmed entry listed no loader and no interrupted operation, so
                        // removing this loader was never confirmed. It stays.
                        return await FinishAsync(ManagedModRemovalOutcome.PlanChanged, restored, removedMods, removedLoaders, null);
                    }

                    progress?.Report(new ManagedModRemovalStep(
                        gameId, ManagedModRemovalStepKind.Loader, null, Math.Min(++index, total), total));
                    var failure = await RunAsync(
                        gameId,
                        ManagedModRemovalStepKind.Loader,
                        null,
                        () => _loader.UninstallAsync(gameId, target.RootPath, CancellationToken.None));
                    if (failure is not null)
                    {
                        return await FinishAsync(ManagedModRemovalOutcome.Failed, restored, removedMods, removedLoaders, failure);
                    }

                    removedLoaders++;
                }
                else if (!IsWithoutManagedLoader(status.State))
                {
                    // Unavailable, incompatible or recovery required: the game cannot be shown to be restored.
                    var failure = new ManagedModRemovalFailure(
                        gameId,
                        ManagedModRemovalStepKind.Loader,
                        null,
                        new InstallationResult(
                            status.State == BepInExLoaderState.RecoveryRequired
                                ? InstallationOutcome.RecoveryRequired
                                : InstallationOutcome.Rejected,
                            "The loader state of this game could not be confirmed, so nothing more was changed."));
                    return await FinishAsync(ManagedModRemovalOutcome.Failed, restored, removedMods, removedLoaders, failure);
                }
            }

            restored.Add(gameId);
        }

        return await FinishAsync(ManagedModRemovalOutcome.Completed, restored, removedMods, removedLoaders, null);
    }

    private static bool SameContent(ManagedModRemovalPlan confirmed, ManagedModRemovalPlan current) =>
        confirmed.IsAvailable == current.IsAvailable
        && confirmed.Games.Count == current.Games.Count
        && confirmed.Games.Zip(current.Games).All(pair =>
            string.Equals(pair.First.GameId, pair.Second.GameId, StringComparison.Ordinal)
            // The same game at another folder is not what was confirmed, even with the same mods.
            && string.Equals(pair.First.RootBinding, pair.Second.RootBinding, StringComparison.Ordinal)
            && pair.First.HasManagedLoader == pair.Second.HasManagedLoader
            && pair.First.NeedsRecovery == pair.Second.NeedsRecovery
            && pair.First.LoaderStateUnknown == pair.Second.LoaderStateUnknown
            && pair.First.ModIds.SequenceEqual(pair.Second.ModIds, StringComparer.Ordinal));

    /// <summary>The states in which the launcher records a loader of its own, changed or not.</summary>
    private static bool IsManagedLoader(BepInExLoaderState state) =>
        state is BepInExLoaderState.InstalledByCryostation
            or BepInExLoaderState.InstalledByCryostationIncompatible
            or BepInExLoaderState.Modified;

    private static bool IsWithoutManagedLoader(BepInExLoaderState state) =>
        state is BepInExLoaderState.NotInstalled
            or BepInExLoaderState.InstalledExternally
            or BepInExLoaderState.UnsupportedGame;

    private static async Task<ManagedModRemovalFailure?> RunAsync(
        string gameId,
        ManagedModRemovalStepKind kind,
        string? modId,
        Func<Task<InstallationResult>> uninstall)
    {
        InstallationResult result;
        try
        {
            result = await uninstall();
        }
        catch (OperationCanceledException)
        {
            // The run never cancels an uninstall, so this came from the operation itself.
            result = new InstallationResult(
                InstallationOutcome.Cancelled, "The operation was cancelled before it changed the game.");
        }
#pragma warning disable CA1031 // An unexpected failure stops the run and is reported; it must not skip a game.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return Unexpected(gameId, kind, modId, exception);
        }

        return result.Succeeded ? null : new ManagedModRemovalFailure(gameId, kind, modId, result);
    }

    private static ManagedModRemovalFailure Unexpected(
        string gameId,
        ManagedModRemovalStepKind kind,
        string? modId,
        Exception exception) =>
        new(
            gameId,
            kind,
            modId,
            new InstallationResult(
                InstallationOutcome.Rejected,
                "The uninstall failed unexpectedly. Nothing more was changed."),
            exception.GetType().FullName);

    private async Task<ManagedModRemovalResult> FinishAsync(
        ManagedModRemovalOutcome outcome,
        IReadOnlyList<string> restored,
        int removedMods,
        int removedLoaders,
        ManagedModRemovalFailure? failure)
    {
        ManagedModRemovalPlan remaining;
        try
        {
            // Read again after the run, so "what remains" is what the records say and not a guess.
            remaining = await PlanAsync(CancellationToken.None);
        }
#pragma warning disable CA1031 // Reporting must not replace the run's outcome with an exception.
        catch (Exception)
#pragma warning restore CA1031
        {
            remaining = ManagedModRemovalPlan.Unavailable;
        }

        return new ManagedModRemovalResult(outcome, restored.ToList(), removedMods, removedLoaders, failure, remaining);
    }

    /// <summary>The games with recorded content and their registered roots, or null when records are unavailable.</summary>
    private async Task<IReadOnlyList<Target>?> ReadTargetsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (snapshot, installations) = await Task.Run(
            () => (_ownershipRecords.GetSnapshot(), _games.GetSnapshot().Installations),
            cancellationToken);
        if (!snapshot.IsAvailable || snapshot.IsDevelopmentPreview)
        {
            return null;
        }

        var targets = new List<Target>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var installation in installations)
        {
            // The uninstall operations act on the first available installation of a game.
            if (!installation.IsAvailable || !seen.Add(installation.GameId))
            {
                continue;
            }

            var modIds = snapshot.ForGame(installation.GameId)
                .Select(mod => mod.ModId)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
            var state = BepInExLoaderState.UnsupportedGame;
            if (_loader.SupportsGame(installation.GameId))
            {
                // A cancelled status read would report "unavailable"; the token is checked between games instead.
                cancellationToken.ThrowIfCancellationRequested();
                state = (await _loader.GetStatusAsync(installation.GameId, installation.RootPath, CancellationToken.None)).State;
            }

            var hasLoader = IsManagedLoader(state);
            var needsRecovery = state == BepInExLoaderState.RecoveryRequired;
            // An unreadable loader state can hide a recorded loader, so the game is never dropped silently.
            var loaderUnknown = state is BepInExLoaderState.Unavailable or BepInExLoaderState.Incompatible;
            if (modIds.Count > 0 || hasLoader || needsRecovery || loaderUnknown)
            {
                targets.Add(new Target(
                    new ManagedGameContent(installation.GameId, modIds, hasLoader, needsRecovery)
                    {
                        LoaderStateUnknown = loaderUnknown,
                        RootBinding = BindRoot(installation.RootPath)
                    },
                    installation.RootPath));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return targets;
    }

    /// <summary>The mods the records list for one game right now, or null when the records are unavailable.</summary>
    private async Task<IReadOnlyList<string>?> ReadRecordedModIdsAsync(string gameId)
    {
        var snapshot = await Task.Run(_ownershipRecords.GetSnapshot);
        return !snapshot.IsAvailable || snapshot.IsDevelopmentPreview
            ? null
            : snapshot.ForGame(gameId).Select(mod => mod.ModId).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// A keyed digest of the normalised root path. Two plans of this service agree on it exactly
    /// when the game is registered at the same folder; the key never leaves this instance.
    /// </summary>
    private string BindRoot(string rootPath)
    {
        var normalised = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath)).ToUpperInvariant();
        return Convert.ToHexStringLower(HMACSHA256.HashData(_bindingKey, Encoding.UTF8.GetBytes(normalised)));
    }

    private sealed record Target(ManagedGameContent Content, string RootPath);
}
