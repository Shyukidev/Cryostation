namespace Launcher.Core.Installations;

/// <summary>
/// Installs or updates one mod from a downloaded package. The expected identity, hash, and
/// size come from the catalog release the installation service checked; this request carries no
/// installation authority by itself. Only that service (and the batch entry it builds) creates or
/// copies one, so other code cannot hand the installer a hash of its own choosing.
/// </summary>
public sealed record ModInstallationRequest
{
    internal ModInstallationRequest(
        string gameId,
        string gameRootPath,
        string packagePath,
        string modId,
        string version,
        string packageSha256,
        long packageSizeBytes,
        IReadOnlyList<string>? catalogRequiredGameIds = null)
    {
        GameId = gameId;
        GameRootPath = gameRootPath;
        PackagePath = packagePath;
        ModId = modId;
        Version = version;
        PackageSha256 = packageSha256;
        PackageSizeBytes = packageSizeBytes;
        CatalogRequiredGameIds = catalogRequiredGameIds is null ? [] : [.. catalogRequiredGameIds];
    }

    public string GameId { get; internal init; }

    public string GameRootPath { get; internal init; }

    public string PackagePath { get; internal init; }

    public string ModId { get; internal init; }

    public string Version { get; internal init; }

    public string PackageSha256 { get; internal init; }

    public long PackageSizeBytes { get; internal init; }

    public IReadOnlyList<string> CatalogRequiredGameIds { get; internal init; }

    /// <summary>
    /// When true, the installation is refused if the records already list this mod for the game,
    /// decided under the target lock. It only adds a refusal.
    /// </summary>
    public bool RequireNotInstalled { get; internal init; }

    /// <summary>
    /// The installed release the confirmation was based on; compared with the records under the
    /// target lock, like a batch entry's expected release. Null adds no check.
    /// </summary>
    public ExpectedInstalledRelease? ExpectedInstalled { get; internal init; }
}

/// <summary>
/// A normal uninstall with the strict rules. The repair-path exception of ADR 0006 is reachable
/// only through a batch repair entry (<see cref="ModBatchRequestEntry.ForRepair"/>, ADR 0013 phase 2).
/// </summary>
public sealed record ModUninstallationRequest(string GameId, string GameRootPath, string ModId)
{
    /// <summary>
    /// The installed release the user chose to uninstall; compared with the records under the
    /// target lock. Null adds no check. It only adds a refusal.
    /// </summary>
    public ExpectedInstalledRelease? ExpectedInstalled { get; init; }
}

public enum InstallationOutcome
{
    Succeeded,
    Rejected,
    Conflict,
    Busy,
    Cancelled,
    RolledBack,
    RecoveryRequired,

    /// <summary>
    /// Batch only (ADR 0013): the records no longer say what the caller confirmed when it planned
    /// the changes (a mod to change is at another release or gone, or a mod to add is installed by
    /// now). Nothing was changed; the caller plans again from the current records.
    /// </summary>
    PlanChanged
}

public enum InstallationConflictKind
{
    UnmanagedFile,
    OwnedByOtherMod,
    ModifiedOwnedFile,
    MissingOwnedFile,
    ReparsePoint,
    UnexpectedDirectory,
    UnexpectedFile,
    HardLinkedFile,
    InUse,

    /// <summary>Two entries of one batch place the same destination (also differing only in letter case).</summary>
    DuplicateDestinationInBatch,

    /// <summary>
    /// A path would change from a file to a directory, or the reverse, inside one batch (ADR 0013,
    /// owner decision O9: refused in phase 1).
    /// </summary>
    PathKindChangeInBatch,

    /// <summary>
    /// ADR 0015, O4: <c>BepInEx\patchers\&lt;modId&gt;</c> exists but the records do not list it as a
    /// folder Cryostation created there (for example an earlier manual copy of the mod).
    /// </summary>
    UnmanagedPatcherFolder,

    /// <summary>
    /// ADR 0015, O5: a file with the same name as one of the package's preloader patcher DLLs
    /// exists elsewhere below <c>BepInEx\patchers</c>, so BepInEx would load both.
    /// </summary>
    DuplicatePatcherElsewhere
}

/// <summary>
/// A conflict at a path relative to the adapter root. <paramref name="EntryModId"/> names the batch
/// entry the conflict was found for; it is null outside a batch. For a mod, <paramref name="Base"/>
/// names the root: <c>BepInEx\plugins</c>, or the <c>BepInEx</c> folder for a path in
/// <c>patchers</c> (ADR 0015).
/// </summary>
public sealed record InstallationConflict(
    string Path,
    InstallationConflictKind Kind,
    string? OwnerModId = null,
    string? EntryModId = null,
    InstallationPathBase Base = InstallationPathBase.Plugins);

/// <summary>An operation's result. Messages and paths never include absolute local paths.</summary>
public sealed record InstallationResult(
    InstallationOutcome Outcome,
    string Message,
    InstallationTransactionKind? Kind = null,
    IReadOnlyList<InstallationConflict>? Conflicts = null)
{
    public IReadOnlyList<InstallationConflict> Conflicts { get; } = Conflicts ?? [];

    public bool Succeeded => Outcome == InstallationOutcome.Succeeded;

    /// <summary>
    /// True when the change is committed but its temporary files could not be removed yet. The
    /// next operation on the game tries again first and is refused until that cleanup works.
    /// </summary>
    public bool CleanupPending { get; init; }

    /// <summary>
    /// ADR 0015, O6: when the checked or applied packages include a preloader patcher, the number of
    /// other <c>.dll</c> files and links below <c>BepInEx\patchers</c> that no record lists. They do
    /// not block; the confirmation names their count. Zero when nothing was listed.
    /// </summary>
    public int UnmanagedPatcherEntries { get; init; }

    /// <summary>
    /// ADR 0015, section 9: the number of files the checked or installed package places below
    /// <c>BepInEx\patchers</c>, read from its inspected manifest once the package passed every
    /// package check. Install and its advance check set it; the confirmation shows the preloader
    /// patcher notice when it is above zero. Zero when the package was not read that far.
    /// </summary>
    public int PreloaderPatcherFiles { get; init; }

    /// <summary>
    /// The lowercase SHA-256 of the package a successful advance check read and inspected; null
    /// otherwise. The confirmation passes it back as
    /// <see cref="ModInstallCommand.AcknowledgedPackageSha256"/>, so the installation is bound to
    /// the package the confirmation described (q78, info item a).
    /// </summary>
    public string? CheckedPackageSha256 { get; init; }

    /// <summary>
    /// For a successful advance check of a single installation: the mod's release the records
    /// listed under the target lock, or null when it was not installed. The confirmation passes it
    /// back (<see cref="ModInstallCommand.ExpectedInstalled"/> or
    /// <see cref="ModInstallCommand.RequireNotInstalled"/>), so the installation is refused when
    /// another window changed the mod in between (security review 2026-12-07, V12).
    /// </summary>
    public InstalledMod? CheckedInstalled { get; init; }

    /// <summary>
    /// For a successful batch check (q84): one row per installing entry, with the package that was
    /// hashed and inspected and its number of <c>patchers</c> files. A profile switch shows the
    /// preloader patcher notice from it and passes each hash back as the entry's acknowledgement.
    /// Empty otherwise.
    /// </summary>
    public IReadOnlyList<InstallationCheckedPackage> CheckedPackages { get; init; } = [];
}

/// <summary>
/// One installing entry of a successful batch check (q84): the lowercase SHA-256 of the package
/// bytes that were hashed and inspected through one handle, and the number of files its manifest
/// places below <c>BepInEx\patchers</c>.
/// </summary>
public sealed record InstallationCheckedPackage(string ModId, string PackageSha256, int PreloaderPatcherFiles);
