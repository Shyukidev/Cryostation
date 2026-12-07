namespace Launcher.Core.Installations;

public enum InstallationTransactionKind
{
    Install,
    Update,
    Uninstall,

    /// <summary>
    /// Several mods of one target in one journaled transaction with one ownership commit
    /// (ADR 0013). Its journal row is format 2 and is owned by
    /// <see cref="IInstallationStore.BatchTransactionOwnerId"/>.
    /// </summary>
    Batch
}

/// <summary>
/// <c>Preparing</c> makes no target changes. <c>Applying</c> and <c>RollingBack</c> may have
/// changed the target and are rolled back by recovery. <c>Committed</c> is the point of no
/// return; recovery only finishes its cleanup.
/// </summary>
public enum InstallationTransactionState
{
    Preparing,
    Applying,
    Committed,
    Completed,
    RollingBack,
    RolledBack,
    RecoveryRequired
}

public enum InstallationOperationKind
{
    /// <summary>Creates a directory that did not exist.</summary>
    CreateDirectory,

    /// <summary>Moves an owned file from the target into the transaction's backup area.</summary>
    BackupFile,

    /// <summary>Moves a staged file from the transaction's staging area into the target.</summary>
    PlaceFile,

    /// <summary>Moves a retained original file from an earlier transaction back into the target.</summary>
    RestoreOriginalFile
}

/// <summary>
/// What a mod path in the records and the journal is relative to (ADR 0015, section 4).
/// </summary>
public enum InstallationPathBase
{
    /// <summary>Relative to <c>BepInEx\plugins</c>: every plugin file and folder, and every row written before ADR 0015.</summary>
    Plugins,

    /// <summary>
    /// Relative to the <c>BepInEx</c> folder, and always inside <c>patchers</c>: the folder itself,
    /// <c>patchers/&lt;modId&gt;</c> and the preloader patcher files below it.
    /// </summary>
    BepInEx
}

public enum InstallationOperationStatus
{
    Pending,
    Started,
    Done,
    Undone
}

/// <summary>
/// One journaled mutation. <see cref="Path"/> is relative to the adapter root; for a mod
/// transaction that root is named by <see cref="Base"/> (the loader's transactions use the game
/// root and keep the default base).
/// <see cref="ObjectId"/> is the identity of the object the operation moves or creates:
/// the original file for a backup, the staged file for a placement, and the created
/// directory once it exists.
/// </summary>
public sealed record InstallationOperation(
    int Sequence,
    InstallationOperationKind Kind,
    string Path,
    string? WorkspaceName,
    string? ObjectId,
    string? Sha256,
    long SizeBytes,
    InstallationOperationStatus Status,
    bool RetainBackup = false,
    long? SourceTransactionId = null,
    string? SourceWorkspaceName = null,
    string? ModId = null,
    InstallationPathBase Base = InstallationPathBase.Plugins);

public sealed record InstallationTransaction(
    long Id,
    string TargetId,
    string ModId,
    InstallationTransactionKind Kind,
    string? FromVersion,
    string? ToVersion,
    InstallationTransactionState State,
    IReadOnlyList<InstallationOperation> Operations,
    int Format = 1,
    IReadOnlyList<BatchTransactionMod>? BatchMods = null)
{
    /// <summary>Journal format 1: one mod (or the loader). Format 2: a batch (ADR 0013).</summary>
    public const int SingleFormat = 1;

    public const int BatchFormat = 2;

    /// <summary>
    /// Not a journal format: the store could not read the row's format, kind, state, batch mods
    /// or operations as written. Such a row is never completed or rolled back; it is kept as
    /// found and blocks the target until it is recovered by hand.
    /// </summary>
    public const int MalformedFormat = 0;

    /// <summary>The journaled mods of a format-2 batch; empty for format 1.</summary>
    public IReadOnlyList<BatchTransactionMod> BatchMods { get; } = BatchMods ?? [];
}

public sealed record InstalledMod(string ModId, string Version, string PackageSha256);

/// <summary>A file the launcher placed and still owns, with the identity and content it placed.</summary>
/// <remarks><see cref="Path"/> is relative to the folder that <see cref="Base"/> names.</remarks>
public sealed record OwnedFile(
    string Path,
    string ModId,
    string Sha256,
    long SizeBytes,
    string ObjectId,
    InstallationPathBase Base = InstallationPathBase.Plugins);

/// <summary>A directory the launcher created and may remove again once it is empty.</summary>
public sealed record CreatedDirectory(string Path, string ObjectId, InstallationPathBase Base = InstallationPathBase.Plugins);

public sealed record InstallationTargetState(
    IReadOnlyList<InstalledMod> Mods,
    IReadOnlyList<OwnedFile> Files,
    IReadOnlyList<CreatedDirectory> Directories);

/// <summary>
/// The ownership state that a transaction's commit applies atomically: the mod's complete
/// new file set, its installed release (none for an uninstall), and newly created directories.
/// </summary>
public sealed record InstallationCommit(
    InstalledMod? Mod,
    IReadOnlyList<OwnedFile> Files,
    IReadOnlyList<CreatedDirectory> CreatedDirectories);

public sealed class InstallationTargetBusyException : Exception
{
    public InstallationTargetBusyException()
        : base("Another installation operation is using this target.")
    {
    }

    public InstallationTargetBusyException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Durable ownership records and the write-ahead journal, kept outside every target.
/// Each call is durable when it returns.
/// </summary>
public interface IInstallationStore
{
    /// <summary>
    /// The reserved owner ID of a batch transaction row (ADR 0013). It cannot be a mod ID
    /// (<c>@</c> and <c>:</c> never occur in one) and differs from the loader's owner ID, so the
    /// resolver keeps rolling a batch back relative to <c>BepInEx\plugins</c>.
    /// </summary>
    const string BatchTransactionOwnerId = "@cryostation:batch";

    /// <summary>
    /// Serializes operations on one target across threads and processes. Throws
    /// <see cref="InstallationTargetBusyException"/> when another holder exists.
    /// </summary>
    IDisposable AcquireTargetLock(string targetId);

    InstallationTargetState LoadTarget(string targetId);

    /// <summary>Transactions that are not <c>Completed</c> or <c>RolledBack</c>, oldest first.</summary>
    IReadOnlyList<InstallationTransaction> LoadUnfinishedTransactions(string targetId);

    /// <summary>Records a new transaction in the <c>Preparing</c> state and returns its ID.</summary>
    long CreateTransaction(
        string targetId,
        string modId,
        InstallationTransactionKind kind,
        string? fromVersion,
        string? toVersion,
        IReadOnlyList<InstallationOperation> operations);

    void SetTransactionState(long transactionId, InstallationTransactionState state);

    void SetOperation(long transactionId, int sequence, InstallationOperationStatus status, string? objectId);

    /// <summary>Applies the ownership changes and marks the transaction <c>Committed</c> in one database transaction.</summary>
    void Commit(long transactionId, InstallationCommit commit);

    /// <summary>
    /// Records a new format-2 batch transaction in the <c>Preparing</c> state, owned by
    /// <see cref="BatchTransactionOwnerId"/>, with one journaled row per mod and every operation
    /// naming the mod it belongs to, and returns its ID.
    /// </summary>
    long CreateBatchTransaction(
        string targetId,
        IReadOnlyList<BatchTransactionMod> mods,
        IReadOnlyList<InstallationOperation> operations);

    /// <summary>
    /// Applies a batch's ownership changes and marks it <c>Committed</c> in one database
    /// transaction. Refused unless the row is an applying format-2 batch and the commit changes
    /// exactly its journaled mods, each in its journaled role and release; never touches the
    /// loader's records.
    /// </summary>
    void CommitBatch(long transactionId, BatchCommit commit);

    /// <summary>Forgets one created directory of the given base; a row of the same path in the other base is kept.</summary>
    void RemoveCreatedDirectory(string targetId, string path, InstallationPathBase pathBase);
}

/// <summary>
/// An installation workspace that the workspace provider opened or created and checked (its owner,
/// its DACL, every entry in it, and that it lies outside the game folder). Only the provider creates
/// one, so code that stages, journals or recovers cannot be handed an arbitrary folder. <see cref="Id"/>
/// is the identity of the checked directory; the installer refuses the workspace when the folder at
/// <see cref="Path"/> is another object by the time it opens it.
/// </summary>
public sealed class VerifiedWorkspace
{
    internal VerifiedWorkspace(string path, FileSystemObjectId id)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Path = path;
        Id = id;
    }

    public string Path { get; }

    public FileSystemObjectId Id { get; }
}

public interface IInstallationWorkspaceProvider
{
    /// <summary>Opens or creates the workspace of the game folder and checks it; see <see cref="VerifiedWorkspace"/>.</summary>
    VerifiedWorkspace GetWorkspaceDirectory(string gameRootPath);
}

public sealed record ModInstallCommand(
    string GameId,
    string GameRootPath,
    string ModId,
    string Version,
    Guid DownloadId)
{
    /// <summary>
    /// When true, the installation is refused if the records already list this mod for the game.
    /// It only adds a refusal.
    /// </summary>
    public bool RequireNotInstalled { get; init; }

    /// <summary>
    /// The installed release the user's confirmation was based on (an update): the installation is
    /// refused with <see cref="InstallationOutcome.PlanChanged"/> when the records, read under the
    /// target lock, now list another release or none. Null adds no check. It only adds a refusal.
    /// </summary>
    public ExpectedInstalledRelease? ExpectedInstalled { get; init; }

    /// <summary>
    /// The package SHA-256 the user confirmed: <see cref="InstallationResult.CheckedPackageSha256"/>
    /// of the advance check whose confirmation was accepted. An installation or update is refused
    /// unless the package it would apply has exactly this hash; null is refused.
    /// </summary>
    public string? AcknowledgedPackageSha256 { get; init; }

    /// <summary>
    /// True when the confirmation the user accepted showed the preloader patcher notice (the check
    /// reported <c>patchers</c> files). A package with preloader patcher files is refused unless
    /// this is true.
    /// </summary>
    public bool AcknowledgedPreloaderPatchers { get; init; }
}

/// <summary>
/// A normal uninstall with the strict rules. Since ADR 0013 phase 2 the repair-path exception of
/// ADR 0006 (an owned file that is provably absent does not stop the uninstall) is reachable only
/// through a batch repair entry (<see cref="ModBatchCommandEntry.ForRepair"/>); no uninstall
/// command can ask for it.
/// </summary>
public sealed record ModUninstallCommand(string GameId, string GameRootPath, string ModId)
{
    /// <summary>
    /// The installed release the user chose to uninstall: the uninstall is refused with
    /// <see cref="InstallationOutcome.PlanChanged"/> when the records, read under the target lock,
    /// now list another release or none. Null adds no check ("remove all mods" removes whatever is
    /// installed). It only adds a refusal.
    /// </summary>
    public ExpectedInstalledRelease? ExpectedInstalled { get; init; }
}

/// <summary>
/// The release of a mod that a confirmation showed as installed. <see cref="PackageSha256"/> is
/// compared too when known (the advance check of an installation reports it); the version is
/// compared as a semantic version, so <c>1.0.0</c> and its stored spelling match.
/// </summary>
public sealed record ExpectedInstalledRelease(string Version, string? PackageSha256 = null)
{
    public static ExpectedInstalledRelease Of(InstalledMod installed)
    {
        ArgumentNullException.ThrowIfNull(installed);
        return new ExpectedInstalledRelease(installed.Version, installed.PackageSha256);
    }

    /// <summary>Whether <paramref name="installed"/> (the records' entry, or null) is this release.</summary>
    public bool Matches(InstalledMod? installed) =>
        installed is not null
        && SameVersion(installed.Version, Version)
        && (PackageSha256 is null || string.Equals(installed.PackageSha256, PackageSha256, StringComparison.OrdinalIgnoreCase));

    private static bool SameVersion(string recorded, string expected) =>
        string.Equals(recorded, expected, StringComparison.Ordinal)
        || (Launcher.Core.Catalog.SemanticVersion.TryParse(recorded, out var left)
            && Launcher.Core.Catalog.SemanticVersion.TryParse(expected, out var right)
            && left.Equals(right));
}

public interface IModInstallationService
{
    event EventHandler? InstalledStateChanged;

    bool SupportsGame(string gameId);

    Task<InstallationResult> InstallAsync(ModInstallCommand command, CancellationToken cancellationToken);

    /// <summary>
    /// Says whether <see cref="InstallAsync"/> of this release would pass every check it makes
    /// before it changes anything, with the mod itself treated as not installed: the signed
    /// catalog, the completed download, the package's bytes, hash and manifest, eligibility
    /// including the manifest's required games, the loader and its version constraint, and the
    /// destinations. It changes nothing in the game folder, the workspace or the records. A
    /// profile switch calls it before its first step. A service that cannot check in advance
    /// refuses, so that nothing is changed on the strength of an unknown answer.
    /// </summary>
    Task<InstallationResult> CheckInstallAsync(ModInstallCommand command, CancellationToken cancellationToken) =>
        Task.FromResult(new InstallationResult(
            InstallationOutcome.Rejected,
            "This installation service cannot check an installation in advance."));

    Task<InstallationResult> UninstallAsync(ModUninstallCommand command, CancellationToken cancellationToken);

    /// <summary>
    /// Applies several changes to one game's mods as one journaled transaction under one target
    /// lock (ADR 0013): either every change is made and committed together, or none is (after
    /// recovery). A service that cannot apply a batch refuses, so that no caller falls back to
    /// separate steps on the strength of an unknown answer.
    /// </summary>
    Task<InstallationResult> ApplyBatchAsync(ModBatchCommand command, CancellationToken cancellationToken) =>
        Task.FromResult(new InstallationResult(
            InstallationOutcome.Rejected,
            "This installation service cannot apply several changes as one transaction."));

    /// <summary>
    /// Says whether <see cref="ApplyBatchAsync"/> would pass every check it makes before it changes
    /// anything, and changes nothing itself; an interrupted operation is reported, not recovered.
    /// A successful check lists, per installing entry, the hash of the package it read and its
    /// number of preloader patcher files (<see cref="InstallationResult.CheckedPackages"/>); applying
    /// an Install or Change entry is refused unless the entry acknowledges that hash and, for a
    /// package with preloader patcher files, the preloader patcher notice (q84). A service that
    /// cannot check in advance refuses.
    /// </summary>
    Task<InstallationResult> CheckBatchAsync(ModBatchCommand command, CancellationToken cancellationToken) =>
        Task.FromResult(new InstallationResult(
            InstallationOutcome.Rejected,
            "This installation service cannot check several changes in advance."));

    /// <summary>
    /// Says whether an interrupted change is recorded for the game (ADR 0013, owner decision O7).
    /// Read-only: it takes the game's lock for the moment of the read, recovers nothing, creates
    /// no workspace and writes nothing. A service that cannot tell answers
    /// <see cref="InstallationRecoveryState.Unavailable"/>.
    /// </summary>
    Task<InstallationRecoveryState> CheckRecoveryAsync(string gameId, string gameRootPath, CancellationToken cancellationToken) =>
        Task.FromResult(InstallationRecoveryState.Unavailable);

    /// <summary>
    /// "Recover now" (ADR 0013, O7): runs the existing recovery of the game's unfinished
    /// transactions, which the next install, uninstall, loader operation or batch would run
    /// first anyway. A committed change is finished; anything else is rolled back from journaled
    /// evidence; what cannot be proven stays <see cref="InstallationOutcome.RecoveryRequired"/>.
    /// It changes no mod beyond that. A service that cannot recover refuses.
    /// </summary>
    Task<InstallationResult> RecoverAsync(string gameId, string gameRootPath, CancellationToken cancellationToken) =>
        Task.FromResult(new InstallationResult(
            InstallationOutcome.Rejected,
            "This installation service cannot recover an interrupted change."));
}

/// <summary>What <see cref="IModInstallationService.CheckRecoveryAsync"/> found for one game.</summary>
public enum InstallationRecoveryState
{
    /// <summary>No unfinished transaction is recorded for the game.</summary>
    NothingRecorded,

    /// <summary>
    /// At least one transaction is recorded as unfinished and no operation holds the game: an
    /// operation was interrupted, and the folder may be partly changed until it is recovered.
    /// </summary>
    InterruptedChangeRecorded,

    /// <summary>Another operation holds the game's lock right now; nothing is known.</summary>
    Busy,

    /// <summary>The records or the game folder could not be read; nothing is known.</summary>
    Unavailable
}
