using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Core.Installations;
using Launcher.Core.Mods;

namespace Launcher.Core.Profiles;

public enum ProfileChangeKind
{
    Remove,
    Update,
    Downgrade,
    ReplacePackage,
    Add
}

/// <summary>One step of a switch: what is recorded now and what the target asks for.</summary>
public sealed record ProfileChange(ProfileChangeKind Kind, string ModId, ProfileEntry? Current, ProfileEntry? Target)
{
    public bool Installs => Kind != ProfileChangeKind.Remove;
}

public enum ProfileSwitchOrigin
{
    /// <summary>A switch to a saved profile.</summary>
    Profile,

    /// <summary>"Finish switch": the target list of an unfinished switch.</summary>
    Finish,

    /// <summary>"Undo": the list from before an unfinished switch.</summary>
    Undo
}

/// <param name="GameRootPath">The registered folder the plan is computed for; kept in memory only, never stored.</param>
/// <param name="ProfileName">Shown in texts and stored with the switch record; never logged.</param>
public sealed record ProfileSwitchRequest(
    string GameId,
    string GameRootPath,
    ProfileSwitchOrigin Origin,
    string? ProfileId,
    string? ProfileName,
    IReadOnlyList<ProfileEntry> Target);

public enum ProfileSwitchAvailability
{
    Available,
    NothingToChange,
    InvalidTarget,
    RecordsUnavailable,
    GameUnavailable,
    SignedCatalogRequired,

    /// <summary>A mod that would be removed or changed could not be compared with its records.</summary>
    NotVerified,

    /// <summary>Files of a mod that would be removed or changed were changed, are missing or are unexpected (strict ADR 0006 rule).</summary>
    BlockedByFiles,

    /// <summary>A target release is not exactly available (decision D4): the switch is not offered, nothing is substituted.</summary>
    ReleasesUnavailable,

    /// <summary>
    /// The advance check of the switch's one transaction refused; <see cref="ProfileSwitchPlan.CheckFailure"/>
    /// says why. Nothing was changed.
    /// </summary>
    InstallCheckFailed
}

public enum ProfileEntryUnavailableReason
{
    NotInCatalog,
    PackageDiffers,
    NotEligible
}

public sealed record UnavailableProfileEntry(ProfileEntry Entry, ProfileEntryUnavailableReason Reason);

/// <summary>A mod that blocks the switch, with the verification that found it.</summary>
public sealed record BlockedProfileMod(string ModId, InstallationVerificationReport Report);

public sealed record PendingProfileDownload(string ModId, string Version, long SizeBytes);

/// <summary>
/// What a switch would do, computed without changing anything. The confirmation shows it, and the
/// switch requires that a fresh plan is the same before it changes anything.
/// </summary>
/// <param name="Changes">The steps in the order they run: removals, then version changes, then additions, each by mod ID.</param>
/// <param name="NotRestorable">Recorded releases this switch removes or changes that the signed catalog does not list exactly: an undo could not put them back.</param>
public sealed record ProfileSwitchPlan(
    ProfileSwitchRequest Request,
    ProfileSwitchAvailability Availability,
    IReadOnlyList<ProfileEntry> Before,
    IReadOnlyList<ProfileChange> Changes,
    int UnchangedCount,
    IReadOnlyList<UnavailableProfileEntry> Unavailable,
    IReadOnlyList<BlockedProfileMod> Blocked,
    IReadOnlyList<PendingProfileDownload> Downloads,
    IReadOnlyList<ProfileEntry> NotRestorable)
{
    /// <summary>The advance check that refused, for <see cref="ProfileSwitchAvailability.InstallCheckFailed"/>.</summary>
    public InstallationResult? CheckFailure { get; init; }

    /// <summary>The change the refusal was found for, when the check names exactly one; otherwise null.</summary>
    public string? CheckFailureModId { get; init; }

    /// <summary>
    /// For <see cref="ProfileSwitchAvailability.SignedCatalogRequired"/>: what the catalog service
    /// gave when the switch loaded the catalog itself (owner decision D4), so the refusal can say
    /// why (not configured, could not be loaded, not signed). Null when no load was made.
    /// </summary>
    public CatalogLoadResult? CatalogLoad { get; init; }

    /// <summary>
    /// The type name of an unexpected exception thrown while the switch loaded the catalog itself
    /// (owner decision D4), for logging by the caller; never its message. Null otherwise.
    /// </summary>
    public string? CatalogLoadExceptionType { get; init; }

    /// <summary>Everything the confirmation is bound to: records, folder, catalog revision, steps and package requests.</summary>
    public string Binding { get; init; } = string.Empty;

    internal IReadOnlyDictionary<string, PackageDownloadRequest> Requests { get; init; } =
        new Dictionary<string, PackageDownloadRequest>(StringComparer.Ordinal);

    /// <summary>
    /// The signed catalog's display names of the mods before and after the switch, kept with the
    /// switch record (owner decision D5). Display text only; not part of <see cref="Binding"/>.
    /// </summary>
    internal IReadOnlyDictionary<string, string> ModNames { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// The packages the advance check of the whole transaction read (q84): per installing change,
    /// the hash of the package and its number of preloader patcher files. Empty when the plan was
    /// not checked yet (a package still had to be downloaded) or the check refused.
    /// </summary>
    public IReadOnlyList<InstallationCheckedPackage> CheckedPackages { get; init; } = [];

    /// <summary>The advance check's count of unmanaged files in <c>BepInEx\patchers</c> (ADR 0015, O6).</summary>
    public int UnmanagedPatcherEntries { get; init; }

    /// <summary>
    /// Set by the caller when the confirmation the user accepted showed the preloader patcher
    /// notice for every mod in <see cref="CheckedPackages"/> with preloader patcher files (q84).
    /// Only those mods are acknowledged; a package found with patcher files later is not.
    /// </summary>
    public bool PreloaderPatchersAcknowledged { get; init; }

    /// <summary>True when the checked packages include a preloader patcher: the confirmation shows the notice.</summary>
    public bool HasPreloaderPatchers => CheckedPackages.Any(package => package.PreloaderPatcherFiles > 0);

    public bool IsAvailable => Availability == ProfileSwitchAvailability.Available;

    public long DownloadBytes => Downloads.Sum(download => download.SizeBytes);
}

public enum ProfileSwitchPhase
{
    Checking,
    Downloading,
    Changing,
    Verifying,

    /// <summary>
    /// The switch installs mods and this session has no signed catalog yet: it is loaded through
    /// the catalog service, the same load as Browse Mods (owner decision D4).
    /// </summary>
    LoadingCatalog
}

/// <param name="Total">The number of changes the switch makes, all in one transaction.</param>
public sealed record ProfileSwitchProgress(ProfileSwitchPhase Phase, int Total);

public enum ProfileSwitchOutcome
{
    /// <summary>The switch's transaction committed, the records equal the target and the changed mods were verified intact.</summary>
    Switched,

    /// <summary>The transaction committed and the records equal the target, but the final verification found differences.</summary>
    SwitchedWithFindings,

    /// <summary>The transaction committed and the records equal the target; the final verification could not compare the files.</summary>
    SwitchedUnconfirmed,

    /// <summary>Nothing was changed: the switch is not possible now (<see cref="ProfileSwitchResult.Plan"/> says why).</summary>
    NotOffered,

    /// <summary>
    /// The records, the folder, the catalog or the changes no longer match what was confirmed.
    /// Before or by the transaction (<see cref="InstallationOutcome.PlanChanged"/>): nothing was
    /// changed. After a committed transaction (<see cref="ProfileSwitchResult.GameWasChanged"/>):
    /// the switch was made, but the records read afterwards are not the target, because something
    /// else changed them.
    /// </summary>
    PlanChanged,

    /// <summary>Nothing was changed: a package could not be obtained.</summary>
    PackagesUnavailable,

    /// <summary>Nothing was changed: cancelled before the transaction had prepared its files (owner decision O8).</summary>
    Cancelled,

    /// <summary>Nothing was changed: another launcher window is switching this game.</summary>
    BusyElsewhere,

    /// <summary>Nothing was changed: the switch record could not be written before the transaction.</summary>
    RecordUnavailable,

    /// <summary>
    /// Nothing was changed (q84): the check right before the transaction read a package the
    /// confirmation did not describe: a preloader patcher it did not show (for example in a
    /// package that was downloaded only after the confirmation), another package, or another
    /// number of unmanaged preloader patcher files. <see cref="ProfileSwitchResult.Plan"/> carries
    /// the new check; the user must confirm it again.
    /// </summary>
    ConfirmationRequired,

    /// <summary>
    /// The switch's one transaction did not commit (ADR 0013). The game is never left half
    /// switched: either the transaction changed nothing (refused, or rolled back), or its own
    /// result says that recovery is required, which blocks the game's changes and Launch until it
    /// is recovered. See <see cref="ProfileSwitchResult.Batch"/> and <see cref="ProfileSwitchResult.ExceptionType"/>.
    /// </summary>
    SwitchFailed
}

/// <param name="Batch">The result of the switch's one transaction, once it ran; null before.</param>
/// <param name="After">What the records list once the switch ended, or null when they could not be read.</param>
/// <param name="Differences">Mods whose final verification found differences.</param>
/// <param name="FilesCompared">True when the final verification compared every changed mod.</param>
/// <param name="RecordClosed">False when the end of the switch could not be recorded.</param>
/// <param name="ExceptionType">The type name of an unexpected exception, for logging; never its message.</param>
public sealed record ProfileSwitchResult(
    ProfileSwitchOutcome Outcome,
    ProfileSwitchPlan Plan,
    InstallationResult? Batch,
    IReadOnlyList<ProfileEntry>? After,
    IReadOnlyList<BlockedProfileMod> Differences,
    bool FilesCompared,
    string? SwitchId,
    bool RecordClosed = true,
    string? ExceptionType = null)
{
    /// <summary>True when the switch's transaction committed, so the game folder was changed.</summary>
    public bool GameWasChanged => Batch is { Succeeded: true };

    /// <summary>True when the transaction committed but its temporary files could not be removed yet.</summary>
    public bool CleanupPending => Batch is { CleanupPending: true };
}

public interface IProfileSwitchService
{
    bool SupportsGame(string gameId);

    /// <summary>Computes what a switch would do. Changes nothing.</summary>
    Task<ProfileSwitchPlan> PlanAsync(ProfileSwitchRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Computes what a switch would do and reports <see cref="ProfileSwitchPhase.LoadingCatalog"/>
    /// while it loads the signed catalog the switch needs. Changes nothing in the game.
    /// </summary>
    Task<ProfileSwitchPlan> PlanAsync(
        ProfileSwitchRequest request,
        IProgress<ProfileSwitchProgress>? progress,
        CancellationToken cancellationToken) => PlanAsync(request, cancellationToken);

    /// <summary>
    /// Runs the confirmed plan as one batch transaction (ADR 0013, phase 3), after planning again
    /// and checking the whole transaction in advance.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the switch while it checks and obtains packages, and the transaction until it has
    /// prepared every file (owner decision O8); after that the transaction runs to its end.
    /// </param>
    Task<ProfileSwitchResult> SwitchAsync(
        ProfileSwitchPlan confirmed,
        IProgress<ProfileSwitchProgress>? progress,
        CancellationToken cancellationToken);
}

/// <summary>
/// Switches a game to a profile (ADR 0011). Orchestration only: every change is made by
/// <see cref="IModInstallationService.ApplyBatchAsync"/> with one <c>Remove</c>, <c>Install</c> or
/// <c>Change</c> entry per change (never a repair entry): one journaled transaction under one
/// target lock, with the target validation, ownership checks, signed-catalog rules, rollback and
/// recovery of the batch (ADR 0013). It has no file-system, store or installer reference of its
/// own and never forces, skips or overwrites.
/// <para>
/// The switch is planned and verified before the confirmation, planned again after the downloads,
/// and the whole transaction is checked in advance by
/// <see cref="IModInstallationService.CheckBatchAsync"/>. The transaction then either commits
/// (every change made) or changes nothing (refused, or rolled back now or at the next change of
/// the game); a half-switched game is no longer an outcome. A durable switch record (format 2,
/// owner decision O6) is written before the transaction and closed after it, so another window
/// and the next start can see that it ran.
/// </para>
/// </summary>
public sealed class ProfileSwitchService : IProfileSwitchService
{
    private readonly IInstallationVerificationService _verification;
    private readonly IModInstallationService _mods;
    private readonly ICatalogService _catalog;
    private readonly IDownloadQueue _downloads;
    private readonly IInstalledReleasesSource _releases;
    private readonly ModEligibilityEvaluator _eligibility;
    private readonly IModProfileStore _store;

    /// <param name="releases">The launcher's own ownership records. A development preview must never be passed here.</param>
    public ProfileSwitchService(
        IInstallationVerificationService verification,
        IModInstallationService mods,
        ICatalogService catalog,
        IDownloadQueue downloads,
        IInstalledReleasesSource releases,
        ModEligibilityEvaluator eligibility,
        IModProfileStore store)
    {
        ArgumentNullException.ThrowIfNull(verification);
        ArgumentNullException.ThrowIfNull(mods);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(downloads);
        ArgumentNullException.ThrowIfNull(releases);
        ArgumentNullException.ThrowIfNull(eligibility);
        ArgumentNullException.ThrowIfNull(store);
        _verification = verification;
        _mods = mods;
        _catalog = catalog;
        _downloads = downloads;
        _releases = releases;
        _eligibility = eligibility;
        _store = store;
    }

    /// <summary>
    /// How often the switch's transaction is tried while the game is busy; at least once. A busy
    /// answer is given before the transaction takes the game's lock and changes nothing by contract.
    /// </summary>
    public int BusyAttempts { get; init; } = 20;

    /// <summary>The pause between two tries of a busy transaction.</summary>
    public TimeSpan BusyDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>How often the switch lock is tried before the switch reports another window; a probe holds it only briefly.</summary>
    public int LockAttempts { get; init; } = 40;

    public TimeSpan LockDelay { get; init; } = TimeSpan.FromMilliseconds(50);

    public bool SupportsGame(string gameId) => _mods.SupportsGame(gameId);

    public Task<ProfileSwitchPlan> PlanAsync(ProfileSwitchRequest request, CancellationToken cancellationToken) =>
        PlanAsync(request, null, cancellationToken);

    public Task<ProfileSwitchPlan> PlanAsync(
        ProfileSwitchRequest request,
        IProgress<ProfileSwitchProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return BuildPlanAsync(request, checkInstalls: true, progress, cancellationToken);
    }

    public async Task<ProfileSwitchResult> SwitchAsync(
        ProfileSwitchPlan confirmed,
        IProgress<ProfileSwitchProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(confirmed);
        if (!confirmed.IsAvailable)
        {
            return Unchanged(ProfileSwitchOutcome.NotOffered, confirmed);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Unchanged(ProfileSwitchOutcome.Cancelled, confirmed);
        }

        using var switchLock = await AcquireLockAsync(confirmed.Request.GameId);
        if (switchLock is null)
        {
            return Unchanged(ProfileSwitchOutcome.BusyElsewhere, confirmed);
        }

        var request = confirmed.Request;
        ProfileSwitchPlan plan;
        ModBatchCommand batch;
        try
        {
            Report(progress, new ProfileSwitchProgress(ProfileSwitchPhase.Checking, confirmed.Changes.Count));
            plan = await BuildPlanAsync(request, checkInstalls: false, progress, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!plan.IsAvailable)
            {
                return Unchanged(ProfileSwitchOutcome.NotOffered, plan);
            }

            if (!string.Equals(plan.Binding, confirmed.Binding, StringComparison.Ordinal))
            {
                return Unchanged(ProfileSwitchOutcome.PlanChanged, plan);
            }

            if (plan.Downloads.Count > 0)
            {
                Report(progress, new ProfileSwitchProgress(ProfileSwitchPhase.Downloading, plan.Changes.Count));
                foreach (var change in plan.Changes.Where(change => change.Installs))
                {
                    var obtained = await ObtainPackageAsync(plan.Requests[change.ModId], change.ModId, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (obtained is null)
                    {
                        return Unchanged(ProfileSwitchOutcome.PackagesUnavailable, plan);
                    }
                }

                // The wait for the packages has no upper bound: everything is planned again and must still match.
                plan = await BuildPlanAsync(request, checkInstalls: false, progress, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!plan.IsAvailable)
                {
                    return Unchanged(ProfileSwitchOutcome.NotOffered, plan);
                }

                if (!string.Equals(plan.Binding, confirmed.Binding, StringComparison.Ordinal))
                {
                    return Unchanged(ProfileSwitchOutcome.PlanChanged, plan);
                }

                if (plan.Downloads.Count > 0)
                {
                    return Unchanged(ProfileSwitchOutcome.PackagesUnavailable, plan);
                }
            }

            var downloadIds = CompletedDownloads(plan);
            if (BatchFor(plan, downloadIds, null) is not { } command)
            {
                return Unchanged(ProfileSwitchOutcome.NotOffered, MissingPackage(plan));
            }

            // The whole transaction is checked before anything is recorded or changed.
            var (check, _) = await RunAsync(() => _mods.CheckBatchAsync(command, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (!check.Succeeded)
            {
                return check.Outcome == InstallationOutcome.PlanChanged
                    ? Unchanged(ProfileSwitchOutcome.PlanChanged, plan)
                    : Unchanged(ProfileSwitchOutcome.NotOffered, CheckRefused(plan, check));
            }

            // A package the confirmation did not describe is confirmed again before anything (q84).
            if (NeedsConfirmation(confirmed, check))
            {
                return Unchanged(ProfileSwitchOutcome.ConfirmationRequired, Checked(plan, check));
            }

            // The transaction carries what the user confirmed; the service refuses anything else.
            if (BatchFor(plan, downloadIds, confirmed) is not { } acknowledged)
            {
                return Unchanged(ProfileSwitchOutcome.NotOffered, MissingPackage(plan));
            }

            command = acknowledged;

            // Mods the switch keeps are not entries of the transaction; their records must still be
            // what was planned, so a change made meanwhile by another window is seen before anything.
            if (!RecordsMatch(request, plan.Before))
            {
                return Unchanged(ProfileSwitchOutcome.PlanChanged, plan);
            }

            batch = command;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Unchanged(ProfileSwitchOutcome.Cancelled, confirmed);
        }

        var now = Now();
        var record = new ProfileSwitchRecord(
            ProfileRules.NewId(),
            request.GameId,
            request.Origin == ProfileSwitchOrigin.Undo ? null : request.ProfileId,
            request.ProfileName,
            ProfileSwitchState.Running,
            plan.Changes.Count,
            0,
            null,
            plan.Before,
            ProfileRules.Sorted(request.Target),
            now,
            now,
            IsOneTransaction: true);
        try
        {
            // Written durably before anything changes; without it nothing is changed (owner decision O6).
            // The display names of its mods are kept with it, so the note after an interruption
            // names them even without a catalog (owner decision D5).
            _store.BeginSwitch(record, plan.ModNames);
        }
#pragma warning disable CA1031 // Without a record nothing is changed; the type is reported for logging.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return Unchanged(ProfileSwitchOutcome.RecordUnavailable, plan) with { ExceptionType = exception.GetType().FullName };
        }

        if (cancellationToken.IsCancellationRequested)
        {
            // Cancelled after the record was written and before the transaction: nothing was changed.
            return Ended(ProfileSwitchOutcome.Cancelled, null, ProfileSwitchState.Cancelled, 0, null);
        }

        // One transaction for every change. The token is honoured until the transaction has
        // prepared every file (O8); after that it runs to its end.
        Report(progress, new ProfileSwitchProgress(ProfileSwitchPhase.Changing, plan.Changes.Count));
        var (applied, exceptionType) = await ApplyBatchAsync(batch, cancellationToken);
        if (exceptionType is not null)
        {
            // Nothing is known about the transaction: the record stays open, so the next start and
            // the game's page say that the switch may need recovery; nothing is claimed here.
            return Ended(ProfileSwitchOutcome.SwitchFailed, applied, ProfileSwitchState.Failed, 0, exceptionType);
        }

        switch (applied.Outcome)
        {
            case InstallationOutcome.Succeeded:
                break;
            case InstallationOutcome.Cancelled:
                // Honoured only until the files were prepared; every change was rolled back.
                return Ended(ProfileSwitchOutcome.Cancelled, applied, ProfileSwitchState.Cancelled, 0, null);
            case InstallationOutcome.PlanChanged:
                // The records no longer list what was confirmed; the transaction changed nothing.
                return Ended(ProfileSwitchOutcome.PlanChanged, applied, ProfileSwitchState.NotApplied, 0, null);
            case InstallationOutcome.Rejected:
            case InstallationOutcome.Conflict:
            case InstallationOutcome.Busy:
            case InstallationOutcome.RolledBack:
                // Refused before the first change, or rolled back: nothing was changed.
                return Ended(ProfileSwitchOutcome.SwitchFailed, applied, ProfileSwitchState.NotApplied, 0, null);
            case InstallationOutcome.RecoveryRequired:
                // The journal keeps the transaction; the installer undoes or finishes it before the
                // next change of the game ("Recover now"). The record stays open until then.
                return Ended(ProfileSwitchOutcome.SwitchFailed, applied, ProfileSwitchState.Failed, 0, null);
            default:
                throw new ArgumentOutOfRangeException(nameof(confirmed), applied.Outcome, "Unknown installation outcome.");
        }

        Report(progress, new ProfileSwitchProgress(ProfileSwitchPhase.Verifying, plan.Changes.Count));
        var (afterRecords, differences, compared) = await FinalCheckAsync(request, plan);
        var reached = afterRecords is not null && ProfileRules.SameReleases(afterRecords, record.Target);
        var outcome = !reached
            ? ProfileSwitchOutcome.PlanChanged
            : !compared
                ? ProfileSwitchOutcome.SwitchedUnconfirmed
                : differences.Count > 0
                    ? ProfileSwitchOutcome.SwitchedWithFindings
                    : ProfileSwitchOutcome.Switched;
        // The transaction committed, so nothing of this switch is left to finish or undo: the record
        // is closed either way. Records that then differ (changed by others) are reported in this
        // result and kept as the last outcome, never as an open switch that a restart would show
        // as waiting for recovery.
        var closed = TryUpdate(
            record.Id,
            ProfileSwitchState.Completed,
            plan.Changes.Count,
            reached ? nameof(InstallationOutcome.Succeeded) : nameof(ProfileSwitchOutcome.PlanChanged));
        return new ProfileSwitchResult(outcome, plan, applied, afterRecords, differences, compared, record.Id, closed);

        ProfileSwitchResult Ended(
            ProfileSwitchOutcome ended,
            InstallationResult? result,
            ProfileSwitchState state,
            int done,
            string? exception)
        {
            var lastOutcome = exception is not null
                ? nameof(ProfileSwitchOutcome.SwitchFailed)
                : result?.Outcome.ToString() ?? nameof(ProfileSwitchOutcome.Cancelled);
            var recordClosed = TryUpdate(record.Id, state, done, lastOutcome);
            var after = ReadEntries(request);
            if (ReferenceEquals(after, NotRegistered))
            {
                // The folder is no longer the registered one: what is installed there is not known.
                after = null;
            }

            return new ProfileSwitchResult(ended, plan, result, after, [], false, record.Id, recordClosed, exception);
        }
    }

    private bool TryUpdate(string switchId, ProfileSwitchState state, int done, string lastOutcome)
    {
        try
        {
            _store.UpdateSwitch(switchId, state, done, lastOutcome);
            return true;
        }
#pragma warning disable CA1031 // The result says that the record could not be updated; the records stay the truth.
        catch (Exception)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    private static ProfileSwitchResult Unchanged(ProfileSwitchOutcome outcome, ProfileSwitchPlan plan) =>
        new(outcome, plan, null, plan.Before, [], false, null);

    private async Task<IDisposable?> AcquireLockAsync(string gameId)
    {
        for (var attempt = 1; ; attempt++)
        {
            IDisposable? handle;
            try
            {
                handle = _store.TryAcquireSwitchLock(gameId);
            }
#pragma warning disable CA1031 // A lock that cannot be taken is treated like one that is held.
            catch (Exception)
#pragma warning restore CA1031
            {
                handle = null;
            }

            if (handle is not null || attempt >= LockAttempts)
            {
                return handle;
            }

            await Task.Delay(LockDelay, CancellationToken.None);
        }
    }

    private async Task<ProfileSwitchPlan> BuildPlanAsync(
        ProfileSwitchRequest request,
        bool checkInstalls,
        IProgress<ProfileSwitchProgress>? progress,
        CancellationToken cancellationToken)
    {
        var target = request.Target ?? [];
        ProfileSwitchPlan Refused(ProfileSwitchAvailability availability, IReadOnlyList<ProfileEntry>? before = null) =>
            new(request, availability, before ?? [], [], 0, [], [], [], []);

        if (string.IsNullOrEmpty(request.GameId) || string.IsNullOrEmpty(request.GameRootPath) || !ProfileRules.AreValidEntries(target))
        {
            return Refused(ProfileSwitchAvailability.InvalidTarget);
        }

        if (ReadEntries(request) is not { } before)
        {
            return Refused(ProfileSwitchAvailability.RecordsUnavailable);
        }

        if (ReferenceEquals(before, NotRegistered))
        {
            return Refused(ProfileSwitchAvailability.GameUnavailable);
        }

        var changes = Difference(before, target);
        var unchanged = target.Count(entry => before.Contains(entry));
        if (changes.Count == 0)
        {
            return new ProfileSwitchPlan(request, ProfileSwitchAvailability.NothingToChange, before, [], unchanged, [], [], [], [])
            {
                Binding = BindingFor(request, before, [], null, new Dictionary<string, PackageDownloadRequest>())
            };
        }

        var installs = changes.Where(change => change.Installs).ToList();
        CatalogSnapshot? catalog = null;
        try
        {
            if (_catalog.LoadedResult is { } loaded && loaded.Trust.GrantsInstallAuthority())
            {
                catalog = loaded.Snapshot;
            }
        }
#pragma warning disable CA1031 // A catalog that cannot be read grants nothing.
        catch (Exception)
#pragma warning restore CA1031
        {
            catalog = null;
        }

        CatalogLoadResult? catalogLoad = null;
        string? catalogLoadExceptionType = null;
        if (catalog is null && installs.Count > 0)
        {
            // Owner decision D4: a switch that installs loads the signed catalog itself, through the
            // same catalog service and call as Browse Mods and the installation service (download,
            // signature verification, trust roots, freshness and rollback rules all unchanged). A
            // result loaded earlier in the session is returned as it is; nothing is forced or refreshed.
            Report(progress, new ProfileSwitchProgress(ProfileSwitchPhase.LoadingCatalog, changes.Count));
            (catalog, catalogLoad, catalogLoadExceptionType) = await LoadCatalogAsync(cancellationToken);
            Report(progress, new ProfileSwitchProgress(ProfileSwitchPhase.Checking, changes.Count));
        }

        var unavailable = new List<UnavailableProfileEntry>();
        var requests = new Dictionary<string, PackageDownloadRequest>(StringComparer.Ordinal);
        var downloads = new List<PendingProfileDownload>();
        if (catalog is not null)
        {
            var others = target
                .Select(entry => new InstalledModInfo(request.GameId, entry.ModId, SemanticVersion.Parse(entry.Version)))
                .ToList();
            foreach (var change in installs)
            {
                var entry = change.Target!;
                var mod = catalog.Mods.FirstOrDefault(candidate => string.Equals(candidate.Id, entry.ModId, StringComparison.Ordinal));
                var release = mod?.Releases.FirstOrDefault(
                    candidate => string.Equals(candidate.Version.ToString(), entry.Version, StringComparison.Ordinal));
                if (mod is null || release is null || !mod.SupportedGameIds.Contains(request.GameId, StringComparer.Ordinal))
                {
                    unavailable.Add(new UnavailableProfileEntry(entry, ProfileEntryUnavailableReason.NotInCatalog));
                    continue;
                }

                if (!string.Equals(release.PackageSha256, entry.PackageSha256, StringComparison.Ordinal))
                {
                    // The same version with other bytes is not the pinned release; nothing is substituted.
                    unavailable.Add(new UnavailableProfileEntry(entry, ProfileEntryUnavailableReason.PackageDiffers));
                    continue;
                }

                // Judged against the target set, as the mods will be installed together.
                var withoutThis = others.Where(other => !string.Equals(other.ModId, entry.ModId, StringComparison.Ordinal)).ToList();
                if (_eligibility.Evaluate(catalog, mod, release, request.GameId, withoutThis).IsBlocked)
                {
                    unavailable.Add(new UnavailableProfileEntry(entry, ProfileEntryUnavailableReason.NotEligible));
                    continue;
                }

                var download = PackageDownloadRequest.FromRelease(mod.Id, release);
                requests[entry.ModId] = download;
                if (FindCompleted(download) is null)
                {
                    downloads.Add(new PendingProfileDownload(entry.ModId, entry.Version, release.PackageSizeBytes));
                }
            }
        }

        var blocked = new List<BlockedProfileMod>();
        var notVerified = false;
        foreach (var change in changes.Where(change => change.Current is not null))
        {
            cancellationToken.ThrowIfCancellationRequested();
            InstallationVerificationReport report;
            try
            {
                report = await _verification.VerifyModAsync(
                    new ModVerificationCommand(request.GameId, request.GameRootPath, change.ModId),
                    cancellationToken);
            }
#pragma warning disable CA1031 // A mod that cannot be compared blocks the switch.
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
            {
                report = InstallationVerificationReport.WithoutComparison(VerificationStatus.Unavailable);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var current = change.Current!;
            if (!report.WasCompared
                || !string.Equals(report.Version, current.Version, StringComparison.Ordinal)
                || !string.Equals(report.PackageSha256, current.PackageSha256, StringComparison.Ordinal))
            {
                notVerified = true;
                blocked.Add(new BlockedProfileMod(change.ModId, report));
            }
            else if (report.Status != VerificationStatus.Intact)
            {
                blocked.Add(new BlockedProfileMod(change.ModId, report));
            }
        }

        var notRestorable = changes
            .Where(change => change.Current is not null && !IsListedExactly(catalog, request.GameId, change.Current))
            .Select(change => change.Current!)
            .ToList();
        var availability = installs.Count > 0 && catalog is null
            ? ProfileSwitchAvailability.SignedCatalogRequired
            : notVerified
                ? ProfileSwitchAvailability.NotVerified
                : blocked.Count > 0
                    ? ProfileSwitchAvailability.BlockedByFiles
                    : unavailable.Count > 0
                        ? ProfileSwitchAvailability.ReleasesUnavailable
                        : ProfileSwitchAvailability.Available;
        var plan = new ProfileSwitchPlan(request, availability, before, changes, unchanged, unavailable, blocked, downloads, notRestorable)
        {
            Binding = BindingFor(request, before, changes, catalog, requests),
            Requests = requests,
            CatalogLoad = availability == ProfileSwitchAvailability.SignedCatalogRequired ? catalogLoad : null,
            CatalogLoadExceptionType = catalogLoadExceptionType,
            ModNames = ProfileRules.ModNamesFrom(catalog, before.Concat(target).Select(entry => entry.ModId))
        };
        if (checkInstalls && plan.IsAvailable && downloads.Count == 0)
        {
            // Every package is here already, so the whole transaction can be checked before the confirmation.
            return await CheckBatchAsync(plan, cancellationToken);
        }

        return plan;
    }

    /// <summary>
    /// Loads the catalog through <see cref="ICatalogService.LoadAsync"/> without a refresh, as the
    /// installation service does before an install; only a signed result with a snapshot grants
    /// installation (<see cref="CatalogTrustExtensions.GrantsInstallAuthority"/>). A load that
    /// throws grants nothing and is reported as failed with the exception's type name (for the
    /// caller's log; Core has no logger, and the message is never kept); a cancellation of the
    /// caller is passed on.
    /// </summary>
    private async Task<(CatalogSnapshot? Catalog, CatalogLoadResult Load, string? ExceptionType)> LoadCatalogAsync(
        CancellationToken cancellationToken)
    {
        CatalogLoadResult load;
        try
        {
            load = await _catalog.LoadAsync(refresh: false, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A catalog that cannot be loaded grants nothing; the switch is refused.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return (null, CatalogLoadResult.Failed(CatalogFailureKind.None, CatalogTrust.Unsigned), exception.GetType().FullName);
        }

        return load.Trust.GrantsInstallAuthority() && load.Snapshot is { } snapshot ? (snapshot, load, null) : (null, load, null);
    }

    /// <summary>
    /// The advance check of the switch's one transaction, run before the confirmation when every
    /// package is here. A destination that belongs to a mod the switch removes, or that a changed
    /// mod's new release no longer has, is freed by the same transaction, so the batch check
    /// accepts it; anything else refuses. A check that passed adds the packages it read (q84), so
    /// the confirmation can show the preloader patcher notice and bind to those packages.
    /// </summary>
    private async Task<ProfileSwitchPlan> CheckBatchAsync(ProfileSwitchPlan plan, CancellationToken cancellationToken)
    {
        if (BatchFor(plan, CompletedDownloads(plan), null) is not { } command)
        {
            return MissingPackage(plan);
        }

        var (result, _) = await RunAsync(() => _mods.CheckBatchAsync(command, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        return result.Succeeded ? Checked(plan, result) : CheckRefused(plan, result);
    }

    private static ProfileSwitchPlan Checked(ProfileSwitchPlan plan, InstallationResult check) => plan with
    {
        CheckedPackages = check.CheckedPackages,
        UnmanagedPatcherEntries = check.UnmanagedPatcherEntries,
        PreloaderPatchersAcknowledged = false
    };

    /// <summary>
    /// True when the check right before the transaction read something the accepted confirmation
    /// did not describe (q84): a package with another hash than the one acknowledged, a preloader
    /// patcher that was not shown, or, when a preloader patcher is installed, another count of
    /// unmanaged preloader patcher files than the confirmation named.
    /// </summary>
    private static bool NeedsConfirmation(ProfileSwitchPlan confirmed, InstallationResult check)
    {
        foreach (var package in check.CheckedPackages)
        {
            if (!string.Equals(AcknowledgedHash(confirmed, package.ModId), package.PackageSha256, StringComparison.Ordinal))
            {
                return true;
            }

            if (package.PreloaderPatcherFiles > 0 && !AcknowledgedPatchers(confirmed, package.ModId))
            {
                return true;
            }
        }

        return check.CheckedPackages.Any(package => package.PreloaderPatcherFiles > 0)
            && check.UnmanagedPatcherEntries != confirmed.UnmanagedPatcherEntries;
    }

    /// <summary>
    /// The package hash the user confirmed for a change: the one the advance check read before the
    /// confirmation, or, when the package was downloaded only after it, the signed release's hash
    /// that the confirmed plan names (part of <see cref="ProfileSwitchPlan.Binding"/>).
    /// </summary>
    private static string? AcknowledgedHash(ProfileSwitchPlan confirmed, string modId) =>
        confirmed.CheckedPackages.FirstOrDefault(package => string.Equals(package.ModId, modId, StringComparison.Ordinal)) is { } checkedPackage
            ? checkedPackage.PackageSha256
            : confirmed.Requests.TryGetValue(modId, out var request) ? request.PackageSha256 : null;

    /// <summary>True only for a mod whose preloader patcher the accepted confirmation showed.</summary>
    private static bool AcknowledgedPatchers(ProfileSwitchPlan confirmed, string modId) =>
        confirmed.PreloaderPatchersAcknowledged
        && confirmed.CheckedPackages.Any(package =>
            string.Equals(package.ModId, modId, StringComparison.Ordinal) && package.PreloaderPatcherFiles > 0);

    private static ProfileSwitchPlan MissingPackage(ProfileSwitchPlan plan) => plan with
    {
        Availability = ProfileSwitchAvailability.InstallCheckFailed,
        CheckFailure = new InstallationResult(InstallationOutcome.Rejected, "The verified package of this release is not in this session's downloads."),
        CheckFailureModId = plan.Changes.FirstOrDefault(change => change.Installs && !plan.Requests.ContainsKey(change.ModId))?.ModId
    };

    /// <summary>A refused advance check: nothing was changed. The change it names, when it names exactly one.</summary>
    private static ProfileSwitchPlan CheckRefused(ProfileSwitchPlan plan, InstallationResult result)
    {
        var named = result.Conflicts
            .Select(conflict => conflict.EntryModId)
            .Where(modId => modId is not null)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return plan with
        {
            Availability = ProfileSwitchAvailability.InstallCheckFailed,
            CheckFailure = result,
            CheckFailureModId = named.Count == 1 ? named[0] : null
        };
    }

    /// <summary>
    /// One entry per change, each with the release the plan confirmed: a removal or a change
    /// carries the recorded version and package SHA-256, an addition requires that the mod is not
    /// recorded (a mod installed meanwhile refuses the batch with nothing changed). Never a repair
    /// entry, so the repair-only absent-file rule is never asked for. Null when a package to install
    /// is not a completed download of this session.
    /// </summary>
    /// <param name="confirmed">
    /// The plan the user confirmed, for the transaction: each Install and Change entry then carries
    /// the acknowledged package hash and preloader patcher notice (q84). Null for a check.
    /// </param>
    private static ModBatchCommand? BatchFor(
        ProfileSwitchPlan plan,
        IReadOnlyDictionary<string, Guid> downloadIds,
        ProfileSwitchPlan? confirmed)
    {
        var entries = new List<ModBatchCommandEntry>(plan.Changes.Count);
        foreach (var change in plan.Changes)
        {
            if (change.Kind == ProfileChangeKind.Remove)
            {
                entries.Add(ModBatchCommandEntry.Remove(change.ModId, change.Current!.Version, change.Current.PackageSha256));
                continue;
            }

            if (!downloadIds.TryGetValue(change.ModId, out var downloadId))
            {
                return null;
            }

            var hash = confirmed is null ? null : AcknowledgedHash(confirmed, change.ModId);
            var patchers = confirmed is not null && AcknowledgedPatchers(confirmed, change.ModId);
            entries.Add(change.Kind == ProfileChangeKind.Add
                ? ModBatchCommandEntry.Install(change.ModId, change.Target!.Version, downloadId, hash, patchers)
                : ModBatchCommandEntry.Change(
                    change.ModId, change.Current!.Version, change.Current.PackageSha256, change.Target!.Version, downloadId, hash, patchers));
        }

        return new ModBatchCommand(plan.Request.GameId, plan.Request.GameRootPath, entries);
    }

    /// <summary>
    /// The switch's transaction. A busy answer is given before the transaction takes the game's
    /// lock and changes nothing by contract, so it is tried again for a bounded time (ADR 0013
    /// section 6). No other result is retried.
    /// </summary>
    private async Task<(InstallationResult Result, string? ExceptionType)> ApplyBatchAsync(
        ModBatchCommand batch,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var run = await RunAsync(() => _mods.ApplyBatchAsync(batch, cancellationToken));
            if (run.Result.Outcome != InstallationOutcome.Busy || run.ExceptionType is not null || attempt >= BusyAttempts)
            {
                return run;
            }

            await Task.Delay(BusyDelay, CancellationToken.None);
        }
    }

    private static async Task<(InstallationResult Result, string? ExceptionType)> RunAsync(Func<Task<InstallationResult>> operation)
    {
        try
        {
            return (await operation(), null);
        }
#pragma warning disable CA1031 // An unexpected failure ends the switch and is reported; it is never mistaken for success.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return (new InstallationResult(InstallationOutcome.Rejected, "The operation failed unexpectedly."), exception.GetType().FullName);
        }
    }

    private async Task<(IReadOnlyList<ProfileEntry>? After, IReadOnlyList<BlockedProfileMod> Differences, bool Compared)> FinalCheckAsync(
        ProfileSwitchRequest request,
        ProfileSwitchPlan plan)
    {
        var differences = new List<BlockedProfileMod>();
        var compared = true;
        foreach (var change in plan.Changes.Where(change => change.Installs))
        {
            try
            {
                var report = await _verification.VerifyModAsync(
                    new ModVerificationCommand(request.GameId, request.GameRootPath, change.ModId),
                    CancellationToken.None);
                if (!report.WasCompared)
                {
                    compared = false;
                }
                else if (report.Status != VerificationStatus.Intact)
                {
                    differences.Add(new BlockedProfileMod(change.ModId, report));
                }
            }
#pragma warning disable CA1031 // A final check that fails says nothing about the files.
            catch (Exception)
#pragma warning restore CA1031
            {
                compared = false;
            }
        }

        var after = ReadEntries(request);
        return (ReferenceEquals(after, NotRegistered) ? null : after, differences, compared);
    }

    private bool RecordsMatch(ProfileSwitchRequest request, IEnumerable<ProfileEntry> expected) =>
        ReadEntries(request) is { } current
        && !ReferenceEquals(current, NotRegistered)
        && ProfileRules.SameReleases(current, expected.ToList());

    /// <summary>
    /// The recorded releases of the game at exactly the folder of the request; null when the
    /// records cannot be read, <see cref="NotRegistered"/> when the game is not registered there.
    /// </summary>
    private IReadOnlyList<ProfileEntry>? ReadEntries(ProfileSwitchRequest request)
    {
        InstalledReleasesSnapshot snapshot;
        try
        {
            snapshot = _releases.GetReleases();
        }
#pragma warning disable CA1031 // Records that cannot be read are reported as unavailable.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }

        if (!snapshot.IsAvailable)
        {
            return null;
        }

        if (snapshot.ForGame(request.GameId) is not { } game || !SameFolder(game.RootPath, request.GameRootPath))
        {
            return NotRegistered;
        }

        return ProfileRules.Sorted(game.Releases.Select(release => release.ToEntry()));
    }

    private static readonly IReadOnlyList<ProfileEntry> NotRegistered = new List<ProfileEntry>().AsReadOnly();

    /// <summary>
    /// The registered folder and the folder of the request are both full paths from the game
    /// registration; they are compared as text, case-insensitively, without a trailing separator.
    /// </summary>
    private static bool SameFolder(string left, string right) =>
        string.Equals(left.TrimEnd('\\', '/'), right.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Removals, then version changes, then additions, each by mod ID.</summary>
    private static List<ProfileChange> Difference(IReadOnlyList<ProfileEntry> before, IReadOnlyList<ProfileEntry> target)
    {
        var current = before.ToDictionary(entry => entry.ModId, StringComparer.Ordinal);
        var wanted = target.ToDictionary(entry => entry.ModId, StringComparer.Ordinal);
        var removals = new List<ProfileChange>();
        var changes = new List<ProfileChange>();
        var additions = new List<ProfileChange>();
        foreach (var entry in ProfileRules.Sorted(before))
        {
            if (!wanted.ContainsKey(entry.ModId))
            {
                removals.Add(new ProfileChange(ProfileChangeKind.Remove, entry.ModId, entry, null));
            }
        }

        foreach (var entry in ProfileRules.Sorted(target))
        {
            if (!current.TryGetValue(entry.ModId, out var recorded))
            {
                additions.Add(new ProfileChange(ProfileChangeKind.Add, entry.ModId, null, entry));
                continue;
            }

            if (recorded == entry)
            {
                continue;
            }

            var order = SemanticVersion.Parse(entry.Version).CompareTo(SemanticVersion.Parse(recorded.Version));
            var kind = order > 0
                ? ProfileChangeKind.Update
                : order < 0
                    ? ProfileChangeKind.Downgrade
                    : ProfileChangeKind.ReplacePackage;
            changes.Add(new ProfileChange(kind, entry.ModId, recorded, entry));
        }

        return [.. removals, .. changes, .. additions];
    }

    private static bool IsListedExactly(CatalogSnapshot? catalog, string gameId, ProfileEntry entry) =>
        catalog is not null
        && catalog.Mods.FirstOrDefault(mod => string.Equals(mod.Id, entry.ModId, StringComparison.Ordinal)) is { } mod
        && mod.SupportedGameIds.Contains(gameId, StringComparer.Ordinal)
        && mod.Releases.Any(release => string.Equals(release.Version.ToString(), entry.Version, StringComparison.Ordinal)
            && string.Equals(release.PackageSha256, entry.PackageSha256, StringComparison.Ordinal));

    private static string BindingFor(
        ProfileSwitchRequest request,
        IReadOnlyList<ProfileEntry> before,
        IReadOnlyList<ProfileChange> changes,
        CatalogSnapshot? catalog,
        IReadOnlyDictionary<string, PackageDownloadRequest> requests)
    {
        var parts = new List<string>
        {
            request.GameId,
            request.GameRootPath.TrimEnd('\\', '/').ToUpperInvariant(),
            catalog is null ? "-" : FormattableString.Invariant($"{catalog.Revision}@{catalog.PublishedAt.UtcTicks}")
        };
        parts.AddRange(before.Select(entry => $"b:{entry.ModId}:{entry.Version}:{entry.PackageSha256}"));
        parts.AddRange(changes.Select(change => $"c:{change.Kind}:{change.ModId}:{change.Target?.Version}:{change.Target?.PackageSha256}"));
        parts.AddRange(requests.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair =>
            $"r:{pair.Key}:{pair.Value.Version}:{pair.Value.PackageUri}:{pair.Value.PackageSha256}:{pair.Value.PackageSizeBytes}"));
        return string.Join('|', parts);
    }

    private Dictionary<string, Guid> CompletedDownloads(ProfileSwitchPlan plan)
    {
        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var (modId, request) in plan.Requests)
        {
            if (FindCompleted(request) is { } completed)
            {
                ids[modId] = completed.Id;
            }
        }

        return ids;
    }

    private DownloadSnapshot? FindCompleted(PackageDownloadRequest request) =>
        _downloads.GetItems().FirstOrDefault(item =>
            item is { State: DownloadState.Completed, PackagePath: not null } && item.Request == request);

    /// <summary>
    /// The completed download of exactly this release, queued through the normal download queue
    /// (HTTPS, size, SHA-256, format, cache) when this session does not have it.
    /// </summary>
    private async Task<DownloadSnapshot?> ObtainPackageAsync(PackageDownloadRequest request, string displayName, CancellationToken cancellationToken)
    {
        if (FindCompleted(request) is { } completed)
        {
            return completed;
        }

        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, DownloadQueueChangedEventArgs args)
        {
            if (args.Item.Request == request && (args.Removed || !args.Item.IsActive))
            {
                finished.TrySetResult();
            }
        }

        _downloads.Changed += OnChanged;
        try
        {
            DownloadSnapshot queued;
            try
            {
                queued = _downloads.Enqueue(request, displayName);
            }
            catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException)
            {
                return null;
            }

            if (queued.Request != request)
            {
                return null;
            }

            if (queued.IsActive)
            {
                await finished.Task.WaitAsync(cancellationToken);
            }

            return FindCompleted(request);
        }
        finally
        {
            _downloads.Changed -= OnChanged;
        }
    }

    private static void Report(IProgress<ProfileSwitchProgress>? progress, ProfileSwitchProgress value)
    {
        try
        {
            progress?.Report(value);
        }
#pragma warning disable CA1031 // Progress is display only; a failing listener must not end a switch between steps.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private static DateTimeOffset Now()
    {
        var now = DateTimeOffset.UtcNow;
        return new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
    }
}
