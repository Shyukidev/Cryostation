using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Core.Mods;

namespace Launcher.Core.Installations;

/// <param name="ExpectedVersion">The installed version the user saw when the repair was offered.</param>
/// <param name="ExpectedPackageSha256">The recorded package hash of that installation.</param>
public sealed record ModRepairCommand(
    string GameId,
    string GameRootPath,
    string ModId,
    string ExpectedVersion,
    string ExpectedPackageSha256);

/// <summary>Whether a repair can be offered for a verified mod, and if not, why.</summary>
public enum ModRepairAvailability
{
    /// <summary>The mod is damaged, nothing blocks its repair, and the signed catalog lists the installed release.</summary>
    Available,

    /// <summary>The verification found every file and folder intact.</summary>
    NothingToRepair,

    /// <summary>The files could not be compared (busy, interrupted operation, unreadable folder or records).</summary>
    NotVerified,

    /// <summary>
    /// At least one owned file was changed, replaced or is in an unexpected state. The repair
    /// refuses such a file and nothing overwrites it; the user may delete it, after which it is
    /// missing and a repair can put the original back.
    /// </summary>
    BlockedByChangedFiles,

    /// <summary>This session has not loaded a current signed catalog.</summary>
    SignedCatalogRequired,

    /// <summary>The signed catalog does not list the installed version for this game.</summary>
    VersionNotInCatalog,

    /// <summary>The signed catalog lists the installed version with another package than the one that was installed.</summary>
    PackageDiffers,

    /// <summary>The release may not be installed on this game now (a required game is missing, for example).</summary>
    NotEligible,

    /// <summary>The installation records could not be read.</summary>
    RecordsUnavailable,

    /// <summary>The records list another version or package than the one the repair was offered for.</summary>
    InstalledVersionChanged,

    /// <summary>The signed catalog changed while the repair was being prepared.</summary>
    CatalogChanged,

    /// <summary>
    /// The repair transaction was checked in advance and would fail;
    /// <see cref="ModRepairResult.Preflight"/> says why. Nothing was changed.
    /// </summary>
    ReinstallWouldFail,

    /// <summary>
    /// The repair's note could not be written to the launcher's data folder, so the repair
    /// transaction was not started: without the note, an end of the launcher while it runs would
    /// go unnoticed by the next start.
    /// </summary>
    RecordUnavailable,

    /// <summary>Another launcher window holds a repair note for this mod of this game: a repair runs there.</summary>
    RunningElsewhere
}

/// <param name="Version">The installed version a repair would install again.</param>
/// <param name="PackageDownloaded">True when the verified package of that release is already in this session's downloads.</param>
/// <param name="BlockingFindings">The files that block a repair, for <see cref="ModRepairAvailability.BlockedByChangedFiles"/>.</param>
public sealed record ModRepairOffer(
    ModRepairAvailability Availability,
    string? Version,
    bool PackageDownloaded,
    IReadOnlyList<VerificationFinding> BlockingFindings)
{
    public bool IsAvailable => Availability == ModRepairAvailability.Available;
}

public enum ModRepairStep
{
    Checking,
    FetchingPackage,

    /// <summary>The repair's one batch transaction runs: the damaged release is backed up and placed again.</summary>
    Repairing,
    Verifying
}

public enum ModRepairOutcome
{
    /// <summary>The repair transaction was committed, and every file is intact.</summary>
    Repaired,

    /// <summary>The repair transaction was committed, and the final verification compared the files and still reports findings.</summary>
    RepairedWithFindings,

    /// <summary>
    /// The repair transaction was committed, but the final verification could not compare the
    /// files (busy, unreadable, failed), so nothing is said about their state.
    /// </summary>
    RepairedStateUnconfirmed,

    /// <summary>Nothing was changed: no repair is offered for this state (see <see cref="ModRepairResult.Availability"/>).</summary>
    NotOffered,

    /// <summary>Nothing was changed: the verified package of the installed release could not be obtained.</summary>
    PackageUnavailable,

    /// <summary>Nothing was changed: the caller cancelled before the repair transaction had prepared its files.</summary>
    Cancelled,

    /// <summary>Nothing was changed: the repair transaction refused because of the listed files.</summary>
    Blocked,

    /// <summary>
    /// The repair transaction did not commit. It is one transaction (ADR 0013), so the mod is never
    /// left uninstalled: either every step was rolled back (the mod is installed and damaged as
    /// before), or the transaction's own result says that recovery is required, which blocks the
    /// game until it is recovered. See <see cref="ModRepairResult.Batch"/>.
    /// </summary>
    RepairFailed
}

/// <param name="Availability">Why no repair was offered, for <see cref="ModRepairOutcome.NotOffered"/>.</param>
/// <param name="Before">The verification the repair started from.</param>
/// <param name="Batch">The repair transaction's own result, once it ran.</param>
/// <param name="After">The verification after the repair transaction committed.</param>
/// <param name="BlockingFiles">Paths relative to the mod folder; shown to the user, never logged.</param>
/// <param name="ExceptionType">The type name of an unexpected exception, for logging; never its message.</param>
public sealed record ModRepairResult(
    ModRepairOutcome Outcome,
    ModRepairAvailability Availability,
    InstallationVerificationReport? Before,
    InstallationResult? Batch,
    InstallationVerificationReport? After,
    IReadOnlyList<InstallationConflict> BlockingFiles,
    string? ExceptionType = null)
{
    /// <summary>
    /// The result of the advance check of the repair transaction, when it refused
    /// (<see cref="ModRepairAvailability.ReinstallWouldFail"/> or, when the records changed,
    /// <see cref="ModRepairAvailability.InstalledVersionChanged"/>). Nothing was changed then.
    /// </summary>
    public InstallationResult? Preflight { get; init; }

    /// <summary>True when the repair transaction committed, so the game folder was changed.</summary>
    public bool GameWasChanged => Batch is { Succeeded: true };

    /// <summary>
    /// True when the repair transaction committed but could not remove its temporary files. The
    /// repaired mod is installed; the next operation on the game tries that cleanup first and is
    /// refused until it works.
    /// </summary>
    public bool CleanupPending => Batch is { CleanupPending: true };

    /// <summary>
    /// True when the repair's note could not be removed after the repair ended. The next start
    /// may then report an interrupted repair although this one finished; nothing else depends on it.
    /// </summary>
    public bool RecordLeft { get; init; }
}

/// <summary>
/// Repairs one installed mod by uninstalling it with the repair-only absent-file rule and
/// installing the same release again, in one batch transaction (ADR 0013, phase 2). It adds no way
/// to write, overwrite or delete a file.
/// </summary>
public interface IModRepairService
{
    /// <summary>
    /// Says whether a repair can be offered for this verification result. It changes nothing,
    /// contacts no network and asks no service that creates a folder: it reads the catalog this
    /// session has already loaded, the download list and the installation records.
    /// </summary>
    Task<ModRepairOffer> CheckAsync(
        ModRepairCommand command,
        InstallationVerificationReport report,
        CancellationToken cancellationToken);

    /// <summary>
    /// Verifies the mod again, and only when it is damaged, still the version and package the
    /// command names, and a repair is available: obtains the verified package of the installed
    /// release, checks the repair transaction in advance, and applies it.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the repair while it checks or obtains its package, and the repair transaction until
    /// it has prepared every file (owner decision O8); after that the transaction runs to its end.
    /// </param>
    Task<ModRepairResult> RepairAsync(
        ModRepairCommand command,
        IProgress<ModRepairStep>? progress,
        CancellationToken cancellationToken);
}

/// <summary>
/// Orchestration only. Every change to a game folder is made by
/// <see cref="IModInstallationService.ApplyBatchAsync"/> with one
/// <see cref="ModBatchCommandEntry.ForRepair"/> entry: one journaled transaction under one target
/// lock, with the target validation, ownership checks, signed-catalog rules, rollback and recovery
/// of the batch (ADR 0013). The one difference from a normal uninstall is the repair-path
/// exception of ADR 0006: an owned file that is provably absent does not stop the repair. A
/// changed, replaced, linked or in-use file stops it as always, and nothing here overwrites or
/// deletes such a file.
/// <para>
/// After the package is there (that wait has no upper bound) the service verifies and plans again
/// and requires the same version, package and download request; then
/// <see cref="IModInstallationService.CheckBatchAsync"/> runs every check of the transaction in
/// advance. The transaction either commits (the mod is repaired) or is rolled back (the mod is as
/// it was), now or at the next change of the game; "uninstalled after a repair" is no longer an
/// outcome. A busy game is tried again for a bounded time, because a busy answer changes nothing.
/// </para>
/// <para>
/// Immediately before the transaction a durable note is written to the launcher's data folder
/// (<see cref="IRepairRecordStore"/>, format 2, owner decision O6), and it is removed once the
/// final verification has run. If the note cannot be written, nothing is changed. A note that
/// outlives its repair tells the next start that the launcher ended while the repair ran.
/// </para>
/// </summary>
public sealed class ModRepairService : IModRepairService
{
    private readonly IInstallationVerificationService _verification;
    private readonly IModInstallationService _mods;
    private readonly ICatalogService _catalog;
    private readonly IDownloadQueue _downloads;
    private readonly IInstalledModsSource _ownershipRecords;
    private readonly ModEligibilityEvaluator _eligibility;
    private readonly IRepairRecordStore _records;
    private readonly Func<DateTimeOffset> _clock;

    /// <param name="ownershipRecords">
    /// The launcher's own installation records. A development preview must never be passed here.
    /// </param>
    /// <param name="records">Where the note of a running repair is kept; never a game folder.</param>
    public ModRepairService(
        IInstallationVerificationService verification,
        IModInstallationService mods,
        ICatalogService catalog,
        IDownloadQueue downloads,
        IInstalledModsSource ownershipRecords,
        ModEligibilityEvaluator eligibility,
        IRepairRecordStore records,
        Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(verification);
        ArgumentNullException.ThrowIfNull(mods);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(downloads);
        ArgumentNullException.ThrowIfNull(ownershipRecords);
        ArgumentNullException.ThrowIfNull(eligibility);
        ArgumentNullException.ThrowIfNull(records);
        _verification = verification;
        _mods = mods;
        _catalog = catalog;
        _downloads = downloads;
        _ownershipRecords = ownershipRecords;
        _eligibility = eligibility;
        _records = records;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>How often the repair transaction is tried while the game is busy; at least once.</summary>
    public int BusyAttempts { get; init; } = 20;

    /// <summary>The pause between two tries of a busy repair transaction.</summary>
    public TimeSpan BusyDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    public Task<ModRepairOffer> CheckAsync(
        ModRepairCommand command,
        InstallationVerificationReport report,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(report);
        return cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<ModRepairOffer>(cancellationToken)
            : Task.FromResult(PlanFor(command, report).Offer);
    }

    public async Task<ModRepairResult> RepairAsync(
        ModRepairCommand command,
        IProgress<ModRepairStep>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        InstallationVerificationReport? before = null;
        Plan plan;
        Plan current;
        ModBatchCommand batch;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Report(progress, ModRepairStep.Checking);

            // The repair starts from the files as they are now, not from an earlier report. The
            // services answer a cancelled call with a result, so the token is read after each await.
            before = await VerifyAsync(command, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            plan = PlanFor(command, before);
            if (!plan.Offer.IsAvailable)
            {
                return Unchanged(ModRepairOutcome.NotOffered, plan.Offer.Availability, before);
            }

            Report(progress, ModRepairStep.FetchingPackage);
            var obtained = await ObtainPackageAsync(plan.Request!, plan.DisplayName!, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (obtained is null)
            {
                return Unchanged(ModRepairOutcome.PackageUnavailable, ModRepairAvailability.Available, before);
            }

            // The wait for the package has no upper bound. Whatever was true before it is checked
            // again: the files, the records, the catalog, and that the download is still the one
            // for exactly this release.
            before = await VerifyAsync(command, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            current = PlanFor(command, before);
            if (!current.Offer.IsAvailable)
            {
                return Unchanged(ModRepairOutcome.NotOffered, current.Offer.Availability, before);
            }

            if (current.Request != plan.Request)
            {
                return Unchanged(ModRepairOutcome.NotOffered, ModRepairAvailability.CatalogChanged, before);
            }

            if (FindCompleted(current.Request!) is not { } package)
            {
                return Unchanged(ModRepairOutcome.PackageUnavailable, ModRepairAvailability.Available, before);
            }

            // One repair entry: the confirmed release (version and package SHA-256) is backed up
            // and placed again in one transaction. Nothing is changed unless the advance check passes.
            batch = new ModBatchCommand(
                command.GameId,
                command.GameRootPath,
                [ModBatchCommandEntry.ForRepair(command.ModId, current.Offer.Version!, command.ExpectedPackageSha256, package.Id)]);
            var (preflight, preflightException) = await RunAsync(() => _mods.CheckBatchAsync(batch, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (!preflight.Succeeded)
            {
                return new ModRepairResult(
                    ModRepairOutcome.NotOffered,
                    PreflightAvailability(preflight.Outcome),
                    before,
                    null,
                    null,
                    preflight.Conflicts,
                    preflightException)
                {
                    Preflight = preflight
                };
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Unchanged(ModRepairOutcome.Cancelled, ModRepairAvailability.Available, before);
        }

        // The note is written durably before anything changes; without it nothing is changed.
        // From here on the transaction runs to its end, so the note is removed on every way out
        // except the end of the process itself, which is exactly what it is there to report.
        var (record, refusal) = BeginRecord(command, current, current.Offer.Version!);
        if (record is null)
        {
            return Unchanged(ModRepairOutcome.NotOffered, refusal, before);
        }

        ModRepairResult result;
        try
        {
            result = await ApplyAsync(command, batch, before!, progress, cancellationToken);
        }
        finally
        {
            record.Dispose();
        }

        return record.Completed ? result : result with { RecordLeft = true };
    }

    /// <summary>
    /// A refusal of the advance check changed nothing. Records that no longer say what was
    /// confirmed are reported as such; every other refusal says that the repair would fail.
    /// </summary>
    private static ModRepairAvailability PreflightAvailability(InstallationOutcome outcome) => outcome switch
    {
        InstallationOutcome.PlanChanged => ModRepairAvailability.InstalledVersionChanged,
        InstallationOutcome.Succeeded
            or InstallationOutcome.Rejected
            or InstallationOutcome.Conflict
            or InstallationOutcome.Busy
            or InstallationOutcome.Cancelled
            or InstallationOutcome.RolledBack
            or InstallationOutcome.RecoveryRequired => ModRepairAvailability.ReinstallWouldFail,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown installation outcome.")
    };

    private (RecordScope? Record, ModRepairAvailability Refusal) BeginRecord(ModRepairCommand command, Plan plan, string version)
    {
        try
        {
            var scope = _records.Begin(RepairRecordRules.Create(
                command.GameId,
                command.ModId,
                version,
                command.ExpectedPackageSha256,
                plan.DisplayName,
                _clock(),
                oneTransaction: true));
            return scope is null
                ? (null, ModRepairAvailability.RunningElsewhere)
                : (new RecordScope(scope), ModRepairAvailability.Available);
        }
#pragma warning disable CA1031 // A note that cannot be written stops the repair before it changes anything.
        catch (Exception)
#pragma warning restore CA1031
        {
            return (null, ModRepairAvailability.RecordUnavailable);
        }
    }

    private async Task<ModRepairResult> ApplyAsync(
        ModRepairCommand command,
        ModBatchCommand batch,
        InstallationVerificationReport before,
        IProgress<ModRepairStep>? progress,
        CancellationToken cancellationToken)
    {
        Report(progress, ModRepairStep.Repairing);
        var (applied, exception) = await ApplyBatchAsync(batch, cancellationToken);
        switch (applied.Outcome)
        {
            case InstallationOutcome.Succeeded:
                break;
            case InstallationOutcome.Conflict:
                // Refused before anything was journaled: nothing changed.
                return Ended(ModRepairOutcome.Blocked, ModRepairAvailability.Available);
            case InstallationOutcome.PlanChanged:
                // The records no longer list the confirmed release; nothing changed.
                return Ended(ModRepairOutcome.NotOffered, ModRepairAvailability.InstalledVersionChanged);
            case InstallationOutcome.Cancelled:
                // Honoured only until the files were prepared; every change was rolled back.
                return Ended(ModRepairOutcome.Cancelled, ModRepairAvailability.Available);
            case InstallationOutcome.Rejected:
            case InstallationOutcome.Busy:
            case InstallationOutcome.RolledBack:
            case InstallationOutcome.RecoveryRequired:
                // One transaction: rolled back to the damaged-but-installed mod, refused before it
                // changed anything, or marked for recovery by the installer.
                return Ended(ModRepairOutcome.RepairFailed, ModRepairAvailability.Available);
            default:
                throw new ArgumentOutOfRangeException(nameof(batch), applied.Outcome, "Unknown installation outcome.");
        }

        Report(progress, ModRepairStep.Verifying);
        var after = await VerifyAfterAsync(command);

        // "Repaired" and "with findings" are said only about files that were compared.
        return new ModRepairResult(
            after switch
            {
                { Status: VerificationStatus.Intact } => ModRepairOutcome.Repaired,
                { WasCompared: true } => ModRepairOutcome.RepairedWithFindings,
                _ => ModRepairOutcome.RepairedStateUnconfirmed
            },
            ModRepairAvailability.Available,
            before,
            applied,
            after,
            []);

        ModRepairResult Ended(ModRepairOutcome outcome, ModRepairAvailability availability) =>
            new(outcome, availability, before, applied, null, applied.Conflicts, exception);
    }

    private static ModRepairResult Unchanged(
        ModRepairOutcome outcome,
        ModRepairAvailability availability,
        InstallationVerificationReport? before) =>
        new(outcome, availability, before, null, null, []);

    /// <summary>A listener that fails must not end a repair while its transaction runs.</summary>
    private static void Report(IProgress<ModRepairStep>? progress, ModRepairStep step)
    {
        try
        {
            progress?.Report(step);
        }
#pragma warning disable CA1031 // Progress is display only; the repair's own result says what happened.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private static async Task<(InstallationResult Result, string? ExceptionType)> RunAsync(Func<Task<InstallationResult>> operation)
    {
        try
        {
            return (await operation(), null);
        }
#pragma warning disable CA1031 // An unexpected failure ends the repair and is reported; it must not be mistaken for success.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return (
                new InstallationResult(InstallationOutcome.Rejected, "The operation failed unexpectedly."),
                exception.GetType().FullName);
        }
    }

    /// <summary>
    /// The repair transaction. A busy answer is given before the transaction takes the game's lock
    /// and changes nothing by contract, so it is tried again for a bounded time (ADR 0013 section
    /// 6). No other result is retried.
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

    private Task<InstallationVerificationReport> VerifyAsync(ModRepairCommand command, CancellationToken cancellationToken) =>
        _verification.VerifyModAsync(
            new ModVerificationCommand(command.GameId, command.GameRootPath, command.ModId),
            cancellationToken);

    private async Task<InstallationVerificationReport?> VerifyAfterAsync(ModRepairCommand command)
    {
        try
        {
            return await VerifyAsync(command, CancellationToken.None);
        }
#pragma warning disable CA1031 // The steps before it are done; a failed final check is reported as "state unknown".
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>
    /// Decides, without changing anything, whether a repair of this verification result can be
    /// offered. It awaits nothing: the catalog is the one this session has already loaded, never
    /// a request to the source, and no loader or workspace service is asked.
    /// </summary>
    private Plan PlanFor(ModRepairCommand command, InstallationVerificationReport report)
    {
        if (!report.WasCompared)
        {
            return Plan.Refused(ModRepairAvailability.NotVerified, report.Version);
        }

        if (report.Version is not { Length: > 0 } version || report.PackageSha256 is not { Length: > 0 } packageSha256)
        {
            return Plan.Refused(ModRepairAvailability.RecordsUnavailable, report.Version);
        }

        if (!string.Equals(version, command.ExpectedVersion, StringComparison.Ordinal)
            || !string.Equals(packageSha256, command.ExpectedPackageSha256, StringComparison.Ordinal))
        {
            // Not the installation the repair was offered and confirmed for.
            return Plan.Refused(ModRepairAvailability.InstalledVersionChanged, version);
        }

        if (report.Status == VerificationStatus.Intact)
        {
            return Plan.Refused(ModRepairAvailability.NothingToRepair, version);
        }

        CatalogLoadResult? catalog;
        try
        {
            catalog = _catalog.LoadedResult;
        }
#pragma warning disable CA1031 // A catalog that cannot be read grants nothing.
        catch (Exception)
#pragma warning restore CA1031
        {
            catalog = null;
        }

        if (catalog is null || !catalog.Trust.GrantsInstallAuthority() || catalog.Snapshot is not { } snapshot)
        {
            return Plan.Refused(ModRepairAvailability.SignedCatalogRequired, version);
        }

        var mod = snapshot.Mods.FirstOrDefault(candidate => string.Equals(candidate.Id, command.ModId, StringComparison.Ordinal));
        var release = mod?.Releases.FirstOrDefault(
            candidate => string.Equals(candidate.Version.ToString(), version, StringComparison.Ordinal));
        if (mod is null || release is null || !mod.SupportedGameIds.Contains(command.GameId, StringComparer.Ordinal))
        {
            return Plan.Refused(ModRepairAvailability.VersionNotInCatalog, version);
        }

        if (!string.Equals(release.PackageSha256, packageSha256, StringComparison.Ordinal))
        {
            // The same version number with other bytes is not the release that was installed.
            return Plan.Refused(ModRepairAvailability.PackageDiffers, version);
        }

        var installed = _ownershipRecords.GetSnapshot();
        if (!installed.IsAvailable || installed.IsDevelopmentPreview)
        {
            return Plan.Refused(ModRepairAvailability.RecordsUnavailable, version);
        }

        // Judged as the install will judge it: with this mod no longer installed. The package's
        // own required games and the loader are checked by the advance check of the installation.
        var others = installed.ForGame(command.GameId)
            .Where(entry => !string.Equals(entry.ModId, command.ModId, StringComparison.Ordinal))
            .ToList();
        if (_eligibility.Evaluate(snapshot, mod, release, command.GameId, others).IsBlocked)
        {
            return Plan.Refused(ModRepairAvailability.NotEligible, version);
        }

        var request = PackageDownloadRequest.FromRelease(mod.Id, release);
        var downloaded = FindCompleted(request) is not null;
        var blocking = report.Findings
            .Where(finding => finding.Item == VerifiedItemKind.File
                && finding.State is VerifiedItemState.Modified or VerifiedItemState.Unexpected)
            .ToList();
        if (blocking.Count > 0)
        {
            return new Plan(
                new ModRepairOffer(ModRepairAvailability.BlockedByChangedFiles, version, downloaded, blocking),
                null,
                null);
        }

        return new Plan(new ModRepairOffer(ModRepairAvailability.Available, version, downloaded, []), request, mod.DisplayName);
    }

    private DownloadSnapshot? FindCompleted(PackageDownloadRequest request) =>
        _downloads.GetItems().FirstOrDefault(item =>
            item is { State: DownloadState.Completed, PackagePath: not null } && item.Request == request);

    /// <summary>
    /// Returns the completed download of exactly this release, queueing it through the normal
    /// download queue when this session does not have it yet. The queue verifies size, SHA-256
    /// and package format as for every download; a package already in the cache is not fetched again.
    /// </summary>
    private async Task<DownloadSnapshot?> ObtainPackageAsync(
        PackageDownloadRequest request,
        string displayName,
        CancellationToken cancellationToken)
    {
        if (FindCompleted(request) is { } completed)
        {
            return completed;
        }

        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, DownloadQueueChangedEventArgs args)
        {
            // Raised on a worker thread while the queue holds its lock: only a signal is set here.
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
                // The queue holds another package under this version; it is not what was installed.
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

    private sealed record Plan(ModRepairOffer Offer, PackageDownloadRequest? Request, string? DisplayName)
    {
        public static Plan Refused(ModRepairAvailability availability, string? version) =>
            new(new ModRepairOffer(availability, version, false, []), null, null);
    }

    /// <summary>Removes the note when the repair ends; a note that cannot be removed is reported, never fatal.</summary>
    private sealed class RecordScope(IRepairRecordScope scope) : IDisposable
    {
        public bool Completed { get; private set; }

        public void Dispose()
        {
            try
            {
                scope.Complete();
                Completed = true;
            }
#pragma warning disable CA1031 // The repair has ended; a note left behind only makes the next start report it.
            catch (Exception)
#pragma warning restore CA1031
            {
            }
            finally
            {
                try
                {
                    scope.Dispose();
                }
#pragma warning disable CA1031 // See above.
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }
        }
    }
}
