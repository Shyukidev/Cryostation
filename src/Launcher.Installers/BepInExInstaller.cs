using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using Launcher.Catalog;
using Launcher.Core.Catalog;
using Launcher.Core.Installations;
using Launcher.Core.Mods;

namespace Launcher.Installers;

/// <summary>
/// Installs, updates, and uninstalls dependency-free BepInEx 5 plugin packages for Windows
/// Unity Mono games. Only declared files are written, only below <c>BepInEx\plugins</c> and, for
/// a package's preloader patchers, below <c>BepInEx\patchers\&lt;modId&gt;</c> (ADR 0015), and only
/// through held, link-checked handles. Every change is journaled and either committed
/// or rolled back, including after a crash. The caller supplies the trust decision: this
/// backend grants no installation authority to any catalog.
/// </summary>
public sealed class BepInExInstaller
{
    private const int BufferSize = 81920;

    private readonly IInstallationFileSystem _fileSystem;
    private readonly IInstallationStore _store;
    private readonly VerifiedWorkspace? _workspace;
    private readonly IInstallationCheckpointObserver? _observer;
    private readonly IRequiredGameDetector? _requiredGames;
    private readonly Func<string, long> _availableFreeSpace;
    private readonly TransactionResolver _resolver;
    private readonly UmodPackageInspector _inspector = new();

    /// <summary>
    /// An installer that may change a game folder. It stages and journals only in a workspace the
    /// workspace provider checked; the read-only checks without one are <see cref="BepInExInstallationChecker"/>.
    /// </summary>
    public BepInExInstaller(
        IInstallationFileSystem fileSystem,
        IInstallationStore store,
        VerifiedWorkspace workspace,
        IInstallationCheckpointObserver? observer = null,
        IRequiredGameDetector? requiredGames = null,
        Func<string, long>? availableFreeSpace = null)
        : this(fileSystem, store, workspace ?? throw new ArgumentNullException(nameof(workspace)), observer, requiredGames, availableFreeSpace, checksOnly: false)
    {
    }

    /// <summary>For <see cref="BepInExInstallationChecker"/>: no workspace, so only the read-only checks run.</summary>
    internal BepInExInstaller(
        IInstallationFileSystem fileSystem,
        IInstallationStore store,
        VerifiedWorkspace? workspace,
        IInstallationCheckpointObserver? observer,
        IRequiredGameDetector? requiredGames,
        Func<string, long>? availableFreeSpace,
        bool checksOnly)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(store);
        if (workspace is null != checksOnly)
        {
            throw new ArgumentException("A changing installer needs a checked workspace; a checking one has none.", nameof(workspace));
        }

        _fileSystem = fileSystem;
        _store = store;
        _workspace = workspace;
        _observer = observer;
        _requiredGames = requiredGames;
        _availableFreeSpace = availableFreeSpace ?? AvailableFreeSpace;
        _resolver = new TransactionResolver(store, observer);
    }

    public InstallationResult Install(ModInstallationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Run(() =>
        {
            ValidateRequest(request);
            using var session = TargetSession.Open(_fileSystem, _store, Workspace, request.GameRootPath);
            if (RecoverUnfinished(session) is { Succeeded: false } blocked)
            {
                return blocked;
            }

            using var layout = BepInExPluginDirectory.Open(session.Root, verifyLoader: true);
            using var package = OpenPackage(request.PackagePath);
            var manifest = VerifyPackage(package, request, cancellationToken);
            ValidatePolicy(manifest, request, layout.LoaderVersion!, _requiredGames);

            var state = _store.LoadTarget(session.TargetId);
            var installed = state.Mods.FirstOrDefault(mod => mod.ModId == request.ModId);
            if (request.RequireNotInstalled && installed is not null)
            {
                // Decided under the target lock: whatever installed the mod in the meantime stays as it is.
                throw new InstallationRejectedException(
                    "This mod is already installed for this game; the existing installation was left as it is.");
            }

            if (request.ExpectedInstalled is { } expected && !expected.Matches(installed))
            {
                // As a batch entry: the release the confirmation showed is no longer the installed one.
                throw new InstallationPlanChangedException(
                    "The installed release of this mod changed since it was confirmed; nothing was changed.");
            }

            using var plan = InstallationPlanner.PlanInstall(layout, state, request.ModId, manifest, cancellationToken);
            var unmanagedPatchers = plan.UnmanagedPatcherEntries;
            var patcherFiles = PatcherFileCount(manifest);
            if (plan.Conflicts.Count > 0)
            {
                return ConflictResult(plan.Conflicts) with { UnmanagedPatcherEntries = unmanagedPatchers, PreloaderPatcherFiles = patcherFiles };
            }

            if (installed is not null
                && installed.Version == request.Version
                && installed.PackageSha256 == request.PackageSha256
                && plan.Operations.Count == 0)
            {
                return new InstallationResult(InstallationOutcome.Succeeded, "This release is already installed.")
                {
                    UnmanagedPatcherEntries = unmanagedPatchers,
                    PreloaderPatcherFiles = patcherFiles
                };
            }

            // As a batch (O4): the new files plus the reserve must fit on the game's drive before anything
            // is staged (security review 2026-12-07, V13). One package is already bounded by PackageLimits.
            RequireFreeSpace(plan, Workspace.Path);
            var kind = installed is null ? InstallationTransactionKind.Install : InstallationTransactionKind.Update;
            using var archive = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
            return Execute(
                session,
                plan,
                kind,
                request.ModId,
                installed?.Version,
                request.Version,
                archive,
                (placed, created) => new InstallationCommit(
                    new InstalledMod(request.ModId, request.Version, request.PackageSha256),
                    plan.Kept.Concat(placed).ToList(),
                    created),
                cancellationToken) with { UnmanagedPatcherEntries = unmanagedPatchers, PreloaderPatcherFiles = patcherFiles };
        });
    }

    /// <summary>
    /// Runs every check that <see cref="Install"/> makes before it changes anything, for an
    /// installation that will follow the uninstall of the same mod, and changes nothing itself:
    /// the request, the game folder and its lock, the loader and its version, the package's
    /// size, SHA-256 and manifest, the adapter policy including required games and the loader
    /// constraint, and the destinations. The mod's own records are left out, because the
    /// uninstall removes them first; an entry at one of its own recorded paths is the uninstall's
    /// business and is not a conflict here. It opens no workspace, creates no transaction, and
    /// reports an interrupted operation instead of recovering it.
    /// </summary>
    public InstallationResult CheckInstall(ModInstallationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Run(() =>
        {
            ValidateRequest(request);
            if (!Path.IsPathFullyQualified(request.GameRootPath))
            {
                throw new InstallationRejectedException("The game directory path must be fully qualified.");
            }

            using var root = _fileSystem.OpenRoot(request.GameRootPath);
            var targetId = root.Id.ToString();
            using var targetLock = _store.AcquireTargetLock(targetId);
            if (_store.LoadUnfinishedTransactions(targetId).Count > 0)
            {
                return new InstallationResult(
                    InstallationOutcome.RecoveryRequired,
                    "An interrupted installation is recorded for this game. It must be finished before a mod can be installed.");
            }

            using var layout = BepInExPluginDirectory.Open(root, verifyLoader: true);
            using var package = OpenPackage(request.PackagePath);
            var manifest = VerifyPackage(package, request, cancellationToken);
            ValidatePolicy(manifest, request, layout.LoaderVersion!, _requiredGames);

            var state = _store.LoadTarget(targetId);
            var checkedInstalled = state.Mods.FirstOrDefault(mod => mod.ModId == request.ModId);
            var own = state.Files.Where(file => file.ModId == request.ModId).ToList();
            var ownPaths = own
                .Select(file => RelativePaths.Key(ModLayout.Locate(file)))
                .ToHashSet(StringComparer.Ordinal);
            var withoutMod = new InstallationTargetState(
                state.Mods.Where(mod => mod.ModId != request.ModId).ToList(),
                state.Files.Where(file => file.ModId != request.ModId).ToList(),
                state.Directories);
            using var plan = InstallationPlanner.PlanInstall(layout, withoutMod, request.ModId, manifest, cancellationToken, leaving: own);
            var conflicts = plan.Conflicts
                .Where(conflict => conflict.Kind != InstallationConflictKind.UnmanagedFile
                    || !ownPaths.Contains(RelativePaths.Key(ModLayout.Locate(conflict.Base, conflict.Path))))
                .ToList();
            if (conflicts.Count == 0 && plan.ListingRefusal is { } refusal)
            {
                // The check of BepInEx\patchers refused while the dropped conflicts were present; the
                // installation that follows would refuse the same way (q81 L1).
                throw new InstallationRejectedException(refusal);
            }

            return conflicts.Count > 0
                ? ConflictResult(conflicts) with { UnmanagedPatcherEntries = plan.UnmanagedPatcherEntries, PreloaderPatcherFiles = PatcherFileCount(manifest) }
                : new InstallationResult(InstallationOutcome.Succeeded, "The installation can proceed.")
                {
                    UnmanagedPatcherEntries = plan.UnmanagedPatcherEntries,
                    PreloaderPatcherFiles = PatcherFileCount(manifest),
                    CheckedInstalled = checkedInstalled
                };
        });
    }

    public InstallationResult Uninstall(ModUninstallationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Run(() =>
        {
            BepInExPluginDirectory.RequireSupportedGame(request.GameId);
            using var session = TargetSession.Open(_fileSystem, _store, Workspace, request.GameRootPath);
            if (RecoverUnfinished(session) is { Succeeded: false } blocked)
            {
                return blocked;
            }

            var state = _store.LoadTarget(session.TargetId);
            var recorded = state.Mods.FirstOrDefault(mod => mod.ModId == request.ModId);
            if (request.ExpectedInstalled is { } expected && !expected.Matches(recorded))
            {
                // Decided under the target lock: another window updated or removed the mod meanwhile.
                throw new InstallationPlanChangedException(
                    "The installed release of this mod changed since it was chosen for removal; nothing was changed.");
            }

            var installed = recorded
                ?? throw new InstallationRejectedException("This mod is not installed by the launcher.");
            using var layout = BepInExPluginDirectory.Open(session.Root, verifyLoader: false);
            using var plan = InstallationPlanner.PlanUninstall(layout, state, request.ModId, cancellationToken);
            if (plan.Conflicts.Count > 0)
            {
                return ConflictResult(plan.Conflicts);
            }

            return Execute(
                session,
                plan,
                InstallationTransactionKind.Uninstall,
                request.ModId,
                installed.Version,
                null,
                null,
                (_, _) => new InstallationCommit(null, [], []),
                cancellationToken);
        });
    }

    /// <summary>
    /// Says whether an unfinished transaction is recorded for the game (ADR 0013, O7), and changes
    /// nothing: it opens the game folder and takes its lock only for the moment of the read, opens
    /// no workspace, creates no transaction and recovers nothing. <see cref="InstallationOutcome.Succeeded"/>
    /// means nothing is recorded, <see cref="InstallationOutcome.RecoveryRequired"/> that an
    /// interrupted change is recorded, <see cref="InstallationOutcome.Busy"/> that another operation
    /// holds the game.
    /// </summary>
    public InstallationResult CheckRecovery(string gameId, string gameRootPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        ArgumentException.ThrowIfNullOrEmpty(gameRootPath);
        return Run(() =>
        {
            BepInExPluginDirectory.RequireSupportedGame(gameId);
            if (!Path.IsPathFullyQualified(gameRootPath))
            {
                throw new InstallationRejectedException("The game directory path must be fully qualified.");
            }

            using var root = _fileSystem.OpenRoot(gameRootPath);
            var targetId = root.Id.ToString();
            using var targetLock = _store.AcquireTargetLock(targetId);
            return _store.LoadUnfinishedTransactions(targetId).Count > 0
                ? new InstallationResult(
                    InstallationOutcome.RecoveryRequired,
                    "An interrupted change is recorded for this game. It is undone or finished before the next change.")
                : new InstallationResult(InstallationOutcome.Succeeded, "No interrupted change is recorded for this game.");
        });
    }

    /// <summary>Completes or rolls back every unfinished transaction of a target.</summary>
    public InstallationResult Recover(string gameId, string gameRootPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        ArgumentException.ThrowIfNullOrEmpty(gameRootPath);
        return Run(() =>
        {
            BepInExPluginDirectory.RequireSupportedGame(gameId);
            using var session = TargetSession.Open(_fileSystem, _store, Workspace, gameRootPath);
            return RecoverUnfinished(session);
        });
    }

    /// <summary>
    /// Applies several changes to one game's mods as one journaled transaction under one target
    /// session (ADR 0013): every entry is checked and planned before the first change, every
    /// package is held until the end, the operations of every entry run in one sequence, and one
    /// ownership commit records every mod. A failure or an interruption at any point before the
    /// commit rolls every change back (now or at the next operation); from the commit on, only
    /// cleanup remains. Cancellation is honoured until staging has finished (owner decision O8).
    /// </summary>
    public InstallationResult ApplyBatch(ModBatchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Run(() =>
        {
            ValidateBatchRequest(request);
            using var session = TargetSession.Open(_fileSystem, _store, Workspace, request.GameRootPath);
            if (RecoverUnfinished(session) is { Succeeded: false } blocked)
            {
                return blocked;
            }

            using var batch = PrepareBatch(session.Root, session.TargetId, request, cancellationToken);
            var unmanagedPatchers = batch.Plan.UnmanagedPatcherEntries;
            if (batch.Plan.Conflicts.Count > 0)
            {
                return ConflictResult(batch.Plan.Conflicts) with { UnmanagedPatcherEntries = unmanagedPatchers };
            }

            RequireBatchLimits(batch.Plan, Workspace.Path);
            return ExecuteBatch(session, batch, cancellationToken) with { UnmanagedPatcherEntries = unmanagedPatchers };
        });
    }

    /// <summary>
    /// Runs every check that <see cref="ApplyBatch"/> makes before it changes anything and changes
    /// nothing itself: it opens no workspace, creates no transaction, and reports an interrupted
    /// operation instead of recovering it.
    /// </summary>
    public InstallationResult CheckBatch(ModBatchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Run(() =>
        {
            ValidateBatchRequest(request);
            if (!Path.IsPathFullyQualified(request.GameRootPath))
            {
                throw new InstallationRejectedException("The game directory path must be fully qualified.");
            }

            using var root = _fileSystem.OpenRoot(request.GameRootPath);
            var targetId = root.Id.ToString();
            using var targetLock = _store.AcquireTargetLock(targetId);
            if (_store.LoadUnfinishedTransactions(targetId).Count > 0)
            {
                return new InstallationResult(
                    InstallationOutcome.RecoveryRequired,
                    "An interrupted installation is recorded for this game. It must be finished before the mods can be changed.");
            }

            using var batch = PrepareBatch(root, targetId, request, cancellationToken);
            var unmanagedPatchers = batch.Plan.UnmanagedPatcherEntries;
            if (batch.Plan.Conflicts.Count > 0)
            {
                return ConflictResult(batch.Plan.Conflicts) with { UnmanagedPatcherEntries = unmanagedPatchers };
            }

            // The workspace is on the game's volume (TargetSession refuses another), so its free space is read there.
            RequireBatchLimits(batch.Plan, request.GameRootPath);
            return new InstallationResult(InstallationOutcome.Succeeded, "The changes can proceed.") { UnmanagedPatcherEntries = unmanagedPatchers };
        });
    }

    /// <summary>Shape, limits and every entry's own fields; nothing is opened yet.</summary>
    private static void ValidateBatchRequest(ModBatchRequest request)
    {
        BepInExPluginDirectory.RequireSupportedGame(request.GameId);
        if (request.Entries is null || request.Entries.Count == 0 || request.Entries.Any(entry => entry is null))
        {
            throw new InstallationRejectedException("A batch needs at least one change.");
        }

        if (request.Entries.Count > ModBatchLimits.MaxEntries)
        {
            throw new InstallationRejectedException(
                $"A batch can change at most {ModBatchLimits.MaxEntries} mods; nothing was changed.");
        }

        if (request.Entries.Select(entry => entry.ModId).Distinct(StringComparer.Ordinal).Count() != request.Entries.Count)
        {
            throw new InstallationRejectedException("A batch can change each mod only once.");
        }

        // A repair batch holds exactly one repair; a switch batch holds no repair (ADR 0013 section 1).
        if (request.Entries.Any(entry => entry.Role == ModBatchEntryRole.Repair) && request.Entries.Count != 1)
        {
            throw new InstallationRejectedException("A repair is applied on its own, never together with other changes.");
        }

        foreach (var entry in request.Entries)
        {
            // A stable ID can never be a reserved owner ID, so the loader is never an entry.
            if (!StableId.IsValid(entry.ModId) || !Enum.IsDefined(entry.Role))
            {
                throw new InstallationRejectedException("A batch entry names an invalid mod ID.");
            }

            if (entry.Role != ModBatchEntryRole.Install
                && (!SemanticVersion.TryParse(entry.ExpectedVersion, out _)
                    || entry.ExpectedPackageSha256 is not { Length: 64 }
                    || !entry.ExpectedPackageSha256.All(char.IsAsciiHexDigitLower)))
            {
                throw new InstallationRejectedException("A batch entry must name the installed release it changes.");
            }

            if (entry.Installs)
            {
                ValidateRequest(entry.ToInstallationRequest(request.GameId, request.GameRootPath));
            }
        }
    }

    /// <summary>
    /// Under the target lock: the loader once, every package opened, held and verified, the
    /// records read once and compared with what the caller confirmed, then the combined plan.
    /// </summary>
    private PreparedBatch PrepareBatch(ISecureDirectory root, string targetId, ModBatchRequest request, CancellationToken cancellationToken)
    {
        // ADR 0013 section 2 step 2: the loader is verified once for the whole batch, and its version
        // is the one every package's constraint is judged against while the lock is held.
        var layout = BepInExPluginDirectory.Open(root, verifyLoader: true);
        var batch = new PreparedBatch(layout, request.Entries);
        try
        {
            // The records are read once, under the lock, and compared with what the caller
            // confirmed before any package is read.
            var state = _store.LoadTarget(targetId);
            foreach (var entry in request.Entries)
            {
                var installed = state.Mods.FirstOrDefault(mod => mod.ModId == entry.ModId);
                if (entry.Role == ModBatchEntryRole.Install)
                {
                    if (installed is not null)
                    {
                        throw new InstallationPlanChangedException(
                            "A mod to be added is already installed for this game; nothing was changed.");
                    }
                }
                else if (installed is null
                    || installed.Version != entry.ExpectedVersion
                    || installed.PackageSha256 != entry.ExpectedPackageSha256)
                {
                    throw new InstallationPlanChangedException(
                        "The installed mods changed since the changes were planned; nothing was changed.");
                }
            }

            // Early bound (O4): what the batch must at least do, from the records and each verified
            // manifest, is checked before the next package is hashed and before any owned file is
            // opened. The exact check on the finished plan stays (RequireBatchLimits).
            long operations = request.Entries
                .Where(entry => entry.Role == ModBatchEntryRole.Remove)
                .Sum(entry => (long)state.Files.Count(file => file.ModId == entry.ModId));
            long stagedBytes = 0;
            RequireBatchBound(operations, stagedBytes);
            var manifests = new Dictionary<string, UmodManifest>(StringComparer.Ordinal);
            foreach (var entry in request.Entries.Where(entry => entry.Installs))
            {
                var single = entry.ToInstallationRequest(request.GameId, request.GameRootPath);
                var package = OpenPackage(single.PackagePath);
                batch.Packages.Add(entry.ModId, package);
                var manifest = VerifyPackage(package, single, cancellationToken);
                var (entryOperations, entryBytes) = MinimumWork(entry, manifest, state);
                operations += entryOperations;
                stagedBytes += entryBytes;
                RequireBatchBound(operations, stagedBytes);
                ValidatePolicy(manifest, single, layout.LoaderVersion!, _requiredGames);
                manifests.Add(entry.ModId, manifest);
            }

            batch.Plan = InstallationPlanner.PlanBatch(
                layout,
                state,
                request.Entries.Select(entry => new BatchPlanEntry(entry.Role, entry.ModId, manifests.GetValueOrDefault(entry.ModId))).ToList(),
                cancellationToken);
            return batch;
        }
        catch
        {
            batch.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The backups and placements an installing entry needs at least, from the records and its
    /// verified manifest alone: every declared file is placed except, for a change, a file that the
    /// mod already owns at that path with the same SHA-256 and size; every recorded file of a
    /// change that is not kept so is backed up. A repair's backups are not counted, because its
    /// absent files have none. When the batch has no conflict, the plan has exactly these
    /// backups and placements, plus its directory creations. Files are matched by
    /// <c>(root, key)</c>: a plugins file and a patchers file of the same text are different files.
    /// </summary>
    internal static (long Operations, long StagedBytes) MinimumWork(ModBatchRequestEntry entry, UmodManifest manifest, InstallationTargetState state)
    {
        if (entry.Role != ModBatchEntryRole.Change)
        {
            return (manifest.Files.Count, manifest.Files.Sum(file => file.SizeBytes));
        }

        var recorded = state.Files.Where(file => file.ModId == entry.ModId).ToList();
        var ownedByKey = recorded.ToDictionary(file => RelativePaths.Key(ModLayout.Locate(file)), StringComparer.Ordinal);
        var placed = manifest.Files
            .Where(file => !(ownedByKey.TryGetValue(RelativePaths.Key(ModLayout.Locate(file)), out var owner)
                && owner.Sha256 == file.Sha256
                && owner.SizeBytes == file.SizeBytes))
            .ToList();
        var kept = manifest.Files.Count - placed.Count;
        return (placed.Count + (recorded.Count - kept), placed.Sum(file => file.SizeBytes));
    }

    /// <summary>The operation and staged-byte limits of owner decision O4, for a plan or for an early bound of one.</summary>
    internal static void RequireBatchBound(long operations, long stagedBytes)
    {
        if (operations > ModBatchLimits.MaxOperations)
        {
            throw new InstallationRejectedException(
                $"The changes need more than {ModBatchLimits.MaxOperations} file operations; nothing was changed.");
        }

        if (stagedBytes > ModBatchLimits.MaxStagedBytes)
        {
            throw new InstallationRejectedException("The changes need more than 2 GiB of new files at once; nothing was changed.");
        }
    }

    /// <summary>
    /// Operation count, staged bytes and free space on the volume of <paramref name="volumePath"/>, the
    /// workspace's and the game's (owner decision O4).
    /// </summary>
    internal void RequireBatchLimits(InstallationPlan plan, string volumePath)
    {
        RequireBatchBound(plan.Operations.Count, plan.Placements.Values.Sum(file => file.SizeBytes));
        RequireFreeSpace(plan, volumePath);
    }

    /// <summary>
    /// The plan's new files plus <see cref="ModBatchLimits.FreeSpaceReserveBytes"/> must fit in the free
    /// space on the volume of <paramref name="volumePath"/>; checked before anything is staged.
    /// </summary>
    internal void RequireFreeSpace(InstallationPlan plan, string volumePath)
    {
        var stagedBytes = plan.Placements.Values.Sum(file => file.SizeBytes);
        long available;
        try
        {
            available = _availableFreeSpace(volumePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new InstallationRejectedException("The free space on the game's drive could not be determined; nothing was changed.");
        }

        if (available < stagedBytes + ModBatchLimits.FreeSpaceReserveBytes)
        {
            throw new InstallationRejectedException("There is not enough free space on the game's drive for these changes; nothing was changed.");
        }
    }

    /// <summary>The checked workspace; an installer made for checks only has none and never changes anything.</summary>
    private VerifiedWorkspace Workspace =>
        _workspace ?? throw new InvalidOperationException("This installer only checks; it has no installation workspace.");

    private static long AvailableFreeSpace(string path) =>
        new DriveInfo(Path.GetPathRoot(path) ?? throw new ArgumentException("The workspace path has no root.")).AvailableFreeSpace;

    /// <summary>
    /// The batch transaction (ADR 0013 section 4): journal, stage every placement of every entry,
    /// then (no cancellation after staging) every operation in one sequence, link check, the
    /// adjusted absence re-proof, one ownership commit, and the unchanged cleanup.
    /// </summary>
    private InstallationResult ExecuteBatch(TargetSession session, PreparedBatch batch, CancellationToken cancellationToken)
    {
        var plan = batch.Plan;
        var mods = batch.Entries.Select(entry => new BatchTransactionMod(
            entry.ModId,
            entry.Role,
            entry.Role == ModBatchEntryRole.Install ? null : entry.ExpectedVersion,
            entry.Role == ModBatchEntryRole.Install ? null : entry.ExpectedPackageSha256,
            entry.Installs ? entry.Version : null,
            entry.Installs ? entry.PackageSha256 : null,
            entry.Role == ModBatchEntryRole.Repair)).ToList();
        var transactionId = _store.CreateBatchTransaction(session.TargetId, mods, plan.Operations);
        var staged = new Dictionary<int, ISecureFile>();
        var archives = new List<ZipArchive>();
        ISecureDirectory? workspace = null;
        try
        {
            workspace = session.CreateTransactionDirectory(transactionId);
            var sources = new Dictionary<string, Dictionary<string, ZipArchiveEntry>>(StringComparer.Ordinal);
            foreach (var (modId, package) in batch.Packages)
            {
                var archive = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
                archives.Add(archive);
                sources.Add(modId, archive.Entries.ToDictionary(entry => entry.FullName, StringComparer.Ordinal));
            }

            var owners = plan.Operations.ToDictionary(operation => operation.Sequence, operation => operation.ModId!);
            var placed = Stage(
                plan,
                sequence => (sources[owners[sequence]][plan.Placements[sequence].Source], owners[sequence]),
                workspace,
                staged,
                transactionId,
                cancellationToken);
            Notify(InstallationCheckpointKind.Staged, transactionId);

            // Owner decision O8: from here on the batch runs to its end; cancellation no longer applies.
            _store.SetTransactionState(transactionId, InstallationTransactionState.Applying);
            var created = new List<CreatedDirectory>();
            foreach (var operation in plan.Operations)
            {
                Apply(transactionId, operation, plan, staged, workspace, created);
            }

            VerifySingleLinks(plan, staged);
            Notify(InstallationCheckpointKind.BeforeCommit, transactionId);
            VerifyReleasedFilesAreStillAbsent(plan, placed);
            _store.CommitBatch(transactionId, new BatchCommit(
                batch.Entries.Select(entry => entry.Role == ModBatchEntryRole.Remove
                    ? new BatchModCommit(entry.ModId, null, [])
                    : new BatchModCommit(
                        entry.ModId,
                        new InstalledMod(entry.ModId, entry.Version!, entry.PackageSha256!),
                        plan.Kept.Where(file => file.ModId == entry.ModId)
                            .Concat(placed.Where(file => file.ModId == entry.ModId))
                            .ToList())).ToList(),
                created));
        }
        catch (Exception exception)
        {
            DisposeAll(archives);
            Release(staged, plan, workspace);
            return ResolveFailure(session, transactionId, InstallationTransactionKind.Batch, exception);
        }

        DisposeAll(archives);
        Release(staged, plan, workspace);
        var message = "Every change was applied.";
        var cleanupPending = false;
        try
        {
            Notify(InstallationCheckpointKind.Committed, transactionId);
            // Through Resolve, so that the cleanup reads the committed row as recovery does and
            // never acts on a row that does not have the batch shape.
            if (_resolver.Resolve(session, LoadUnfinished(session, transactionId)) != InstallationTransactionState.Completed)
            {
                throw new InstallationIntegrityException("The committed batch could not be cleaned up yet.", []);
            }
        }
        catch (Exception)
        {
            // The batch is committed for every mod; the next operation on this game finishes the cleanup.
            message += " Cleanup of temporary files will be retried.";
            cleanupPending = true;
        }

        return new InstallationResult(InstallationOutcome.Succeeded, message, InstallationTransactionKind.Batch) { CleanupPending = cleanupPending };
    }

    private static void DisposeAll(List<ZipArchive> archives)
    {
        foreach (var archive in archives)
        {
            archive.Dispose();
        }

        archives.Clear();
    }

    /// <summary>The held state of a planned batch: the loader layout, every package and the plan.</summary>
    private sealed class PreparedBatch(BepInExPluginDirectory layout, IReadOnlyList<ModBatchRequestEntry> entries) : IDisposable
    {
        public IReadOnlyList<ModBatchRequestEntry> Entries { get; } = entries;

        /// <summary>Every installing entry's package, opened with read sharing only until the batch ends.</summary>
        public Dictionary<string, FileStream> Packages { get; } = new(StringComparer.Ordinal);

        public InstallationPlan Plan { get; set; } = null!;

        public void Dispose()
        {
            Plan?.Dispose();
            foreach (var package in Packages.Values)
            {
                package.Dispose();
            }

            Packages.Clear();
            layout.Dispose();
        }
    }

    private static InstallationResult Run(Func<InstallationResult> operation)
    {
        try
        {
            return operation();
        }
        catch (InstallationTargetBusyException)
        {
            return new InstallationResult(InstallationOutcome.Busy, "Another installation operation is using this game.");
        }
        catch (InstallationPlanChangedException exception)
        {
            return new InstallationResult(InstallationOutcome.PlanChanged, exception.Message);
        }
        catch (InstallationRejectedException exception)
        {
            return new InstallationResult(InstallationOutcome.Rejected, exception.Message);
        }
        catch (PackageValidationException exception)
        {
            return new InstallationResult(InstallationOutcome.Rejected, exception.Message);
        }
        catch (OperationCanceledException)
        {
            return new InstallationResult(InstallationOutcome.Cancelled, "The operation was cancelled before changing the game.");
        }
        catch (InstallationFileSystemException)
        {
            return new InstallationResult(InstallationOutcome.Rejected, "The game directory could not be read safely; nothing was changed.");
        }
    }

    /// <summary>Finishes earlier transactions; any other result than success blocks further changes.</summary>
    internal InstallationResult RecoverUnfinished(TargetSession session)
    {
        var unfinished = _store.LoadUnfinishedTransactions(session.TargetId);
        if (unfinished.Count == 0)
        {
            return new InstallationResult(InstallationOutcome.Succeeded, "No interrupted installation needs recovery.");
        }

        var completed = 0;
        var rolledBack = 0;
        foreach (var transaction in unfinished)
        {
            InstallationTransactionState state;
            try
            {
                state = _resolver.Resolve(session, transaction);
            }
            catch (Exception)
            {
                // Recovery failures keep the journal; the next attempt starts from it again.
                state = InstallationTransactionState.RecoveryRequired;
            }

            switch (state)
            {
                case InstallationTransactionState.Completed:
                    completed++;
                    break;
                case InstallationTransactionState.RolledBack:
                    rolledBack++;
                    break;
                default:
                    return new InstallationResult(
                        InstallationOutcome.RecoveryRequired,
                        "An interrupted installation could not be finished safely. No further changes are made to this game until it is recovered.");
            }
        }

        return new InstallationResult(
            InstallationOutcome.Succeeded,
            $"Recovered interrupted operations: {completed} completed and {rolledBack} rolled back.");
    }

    internal InstallationResult Execute(
        TargetSession session,
        InstallationPlan plan,
        InstallationTransactionKind kind,
        string modId,
        string? fromVersion,
        string? toVersion,
        ZipArchive? archive,
        Func<IReadOnlyList<OwnedFile>, IReadOnlyList<CreatedDirectory>, InstallationCommit> buildCommit,
        CancellationToken cancellationToken,
        Action<long, InstallationCommit>? commit = null,
        string? successMessage = null)
    {
        var transactionId = _store.CreateTransaction(session.TargetId, modId, kind, fromVersion, toVersion, plan.Operations);
        var staged = new Dictionary<int, ISecureFile>();
        ISecureDirectory? workspace = null;
        try
        {
            workspace = session.CreateTransactionDirectory(transactionId);
            var placed = archive is null ? [] : Stage(archive, plan, workspace, staged, transactionId, modId, cancellationToken);
            Notify(InstallationCheckpointKind.Staged, transactionId);
            _store.SetTransactionState(transactionId, InstallationTransactionState.Applying);

            var created = new List<CreatedDirectory>();
            foreach (var operation in plan.Operations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Apply(transactionId, operation, plan, staged, workspace, created);
            }

            VerifySingleLinks(plan, staged);
            Notify(InstallationCheckpointKind.BeforeCommit, transactionId);
            VerifyReleasedFilesAreStillAbsent(plan);
            var installationCommit = buildCommit(placed, created);
            if (commit is null)
            {
                _store.Commit(transactionId, installationCommit);
            }
            else
            {
                commit(transactionId, installationCommit);
            }
        }
        catch (Exception exception)
        {
            Release(staged, plan, workspace);
            return ResolveFailure(session, transactionId, kind, exception);
        }

        Release(staged, plan, workspace);
        var message = successMessage ?? (kind switch
        {
            InstallationTransactionKind.Install => "The mod was installed.",
            InstallationTransactionKind.Update => "The mod was updated.",
            _ => "The mod was uninstalled."
        });

        var cleanupPending = false;
        try
        {
            Notify(InstallationCheckpointKind.Committed, transactionId);
            _resolver.Complete(session, LoadUnfinished(session, transactionId));
        }
        catch (Exception)
        {
            // The change is committed; the next operation on this game finishes the cleanup.
            message += " Cleanup of temporary files will be retried.";
            cleanupPending = true;
        }

        return new InstallationResult(InstallationOutcome.Succeeded, message, kind) { CleanupPending = cleanupPending };
    }

    private InstallationResult ResolveFailure(TargetSession session, long transactionId, InstallationTransactionKind kind, Exception exception)
    {
        InstallationTransactionState state;
        try
        {
            state = _resolver.Resolve(session, LoadUnfinished(session, transactionId));
        }
        catch (Exception)
        {
            state = InstallationTransactionState.RecoveryRequired;
        }

        return state switch
        {
            InstallationTransactionState.Completed => new InstallationResult(InstallationOutcome.Succeeded, "The change was committed.", kind),
            InstallationTransactionState.RolledBack => exception switch
            {
                OperationCanceledException => new InstallationResult(
                    InstallationOutcome.Cancelled, "The operation was cancelled and every change was rolled back.", kind),
                InstallationRejectedException rejected => new InstallationResult(InstallationOutcome.Rejected, rejected.Message, kind),
                InstallationIntegrityException integrity => new InstallationResult(
                    InstallationOutcome.RolledBack, integrity.Message, kind, integrity.Conflicts),
                _ => new InstallationResult(
                    InstallationOutcome.RolledBack, "The operation failed and every change was rolled back.", kind)
            },
            _ => new InstallationResult(
                InstallationOutcome.RecoveryRequired,
                "The operation failed and could not be fully rolled back. No further changes are made to this game until it is recovered.",
                kind)
        };
    }

    private InstallationTransaction LoadUnfinished(TargetSession session, long transactionId) =>
        _store.LoadUnfinishedTransactions(session.TargetId).Single(transaction => transaction.Id == transactionId);

    /// <summary>Copies each placed file into an exclusively held staging file and proves its content.</summary>
    private List<OwnedFile> Stage(
        ZipArchive archive,
        InstallationPlan plan,
        ISecureDirectory workspace,
        Dictionary<int, ISecureFile> staged,
        long transactionId,
        string modId,
        CancellationToken cancellationToken)
    {
        var entries = archive.Entries.ToDictionary(entry => entry.FullName, StringComparer.Ordinal);
        return Stage(plan, sequence => (entries[plan.Placements[sequence].Source], modId), workspace, staged, transactionId, cancellationToken);
    }

    /// <summary>Stages every placement of a plan; <paramref name="source"/> names each one's archive entry and mod.</summary>
    private List<OwnedFile> Stage(
        InstallationPlan plan,
        Func<int, (ZipArchiveEntry Entry, string ModId)> source,
        ISecureDirectory workspace,
        Dictionary<int, ISecureFile> staged,
        long transactionId,
        CancellationToken cancellationToken)
    {
        var placed = new List<OwnedFile>();
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            foreach (var (sequence, file) in plan.Placements.OrderBy(pair => pair.Key))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = workspace.CreateFile($"s{sequence}.stage");
                staged.Add(sequence, target);
                var (archiveEntry, modId) = source(sequence);
                try
                {
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    using var input = archiveEntry.Open();
                    long offset = 0;
                    int read;
                    while ((read = input.Read(buffer, 0, (int)Math.Min(BufferSize, file.SizeBytes - offset + 1))) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (offset + read > file.SizeBytes)
                        {
                            throw new InvalidDataException();
                        }

                        hash.AppendData(buffer, 0, read);
                        target.Write(buffer.AsSpan(0, read), offset);
                        offset += read;
                    }

                    if (offset != file.SizeBytes || Convert.ToHexStringLower(hash.GetHashAndReset()) != file.Sha256)
                    {
                        throw new InvalidDataException();
                    }

                    target.Flush();
                    if (InstallationPlanner.Hash(target, file.SizeBytes, cancellationToken) != file.Sha256)
                    {
                        throw new InvalidDataException();
                    }
                }
                catch (InvalidDataException)
                {
                    throw new InstallationRejectedException("A package file did not match its manifest while it was staged.");
                }

                var objectId = target.Describe().Id.ToString();
                _store.SetOperation(transactionId, sequence, InstallationOperationStatus.Pending, objectId);
                var (pathBase, path) = plan.Unlocate(plan.Locate(file));
                placed.Add(new OwnedFile(path, modId, file.Sha256, file.SizeBytes, objectId, pathBase));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return placed;
    }

    private void Apply(
        long transactionId,
        InstallationOperation operation,
        InstallationPlan plan,
        Dictionary<int, ISecureFile> staged,
        ISecureDirectory workspace,
        List<CreatedDirectory> created)
    {
        _store.SetOperation(transactionId, operation.Sequence, InstallationOperationStatus.Started, null);
        Notify(InstallationCheckpointKind.OperationStarted, transactionId, operation);
        var located = plan.Locate(operation);
        var name = RelativePaths.Name(located);
        string? objectId = null;
        switch (operation.Kind)
        {
            case InstallationOperationKind.CreateDirectory:
            {
                ISecureDirectory stagedDirectory;
                try
                {
                    stagedDirectory = workspace.CreateDirectoryForMove(operation.WorkspaceName!);
                }
                catch (InstallationFileSystemException exception) when (exception.Kind is
                    FileSystemErrorKind.AlreadyExists or FileSystemErrorKind.WrongKind or FileSystemErrorKind.ReparsePoint)
                {
                    // Something else occupies the name, so this operation created nothing to undo.
                    TryMarkUndone(transactionId, operation.Sequence);
                    throw;
                }

                var stagedId = stagedDirectory.Id;
                objectId = stagedId.ToString();
                ISecureDirectory targetParent;
                try
                {
                    Notify(InstallationCheckpointKind.DirectoryStagedBeforeIdentity, transactionId, operation);
                    _store.SetOperation(transactionId, operation.Sequence, InstallationOperationStatus.Started, objectId);
                    targetParent = plan.Directories.Get(RelativePaths.Parent(located));
                    stagedDirectory.MoveTo(targetParent, name);
                }
                finally
                {
                    // The staging handle has DELETE access, which would block later moves into the
                    // directory, so it is closed and the directory is reopened by name.
                    stagedDirectory.Dispose();
                }

                Notify(InstallationCheckpointKind.DirectoryMovedBeforeReopen, transactionId, operation);
                var reopened = targetParent.OpenDirectory(name);
                if (reopened.Id != stagedId)
                {
                    reopened.Dispose();
                    throw new InstallationIntegrityException(
                        "A created directory was replaced before it could be held, so every change was rolled back.",
                        [new InstallationConflict(operation.Path, InstallationConflictKind.UnexpectedDirectory, Base: operation.Base)]);
                }

                plan.Directories.Add(located, reopened);
                created.Add(new CreatedDirectory(operation.Path, objectId, operation.Base));
                break;
            }

            case InstallationOperationKind.BackupFile:
            {
                var backup = plan.Backups[operation.Sequence];
                var description = backup.Describe();
                if (description.Id.ToString() != operation.ObjectId
                    || description.Length != operation.SizeBytes
                    || description.LinkCount != 1
                    || operation.Sha256 is null
                    || InstallationPlanner.Hash(backup, operation.SizeBytes, CancellationToken.None) != operation.Sha256)
                {
                    throw new InstallationIntegrityException(
                        "A pre-existing file changed before it could be backed up.",
                        [new InstallationConflict(operation.Path, InstallationConflictKind.ModifiedOwnedFile, Base: operation.Base)]);
                }

                backup.MoveTo(workspace, operation.WorkspaceName!);
                objectId = description.Id.ToString();
                break;
            }

            case InstallationOperationKind.PlaceFile:
                staged[operation.Sequence].MoveTo(plan.Directories.Get(RelativePaths.Parent(located)), name);
                break;

            case InstallationOperationKind.RestoreOriginalFile:
            {
                var original = plan.Restores[operation.Sequence];
                var description = original.Describe();
                if (description.Id.ToString() != operation.ObjectId
                    || description.Length != operation.SizeBytes
                    || description.LinkCount != 1
                    || operation.Sha256 is null
                    || InstallationPlanner.Hash(original, operation.SizeBytes, CancellationToken.None) != operation.Sha256)
                {
                    throw new InstallationIntegrityException(
                        "The retained original file backup changed before restoration.",
                        [new InstallationConflict(operation.Path, InstallationConflictKind.ModifiedOwnedFile, Base: operation.Base)]);
                }

                original.MoveTo(plan.Directories.Get(RelativePaths.Parent(located)), name);
                objectId = description.Id.ToString();
                break;
            }
        }

        Notify(InstallationCheckpointKind.OperationApplied, transactionId, operation);
        _store.SetOperation(transactionId, operation.Sequence, InstallationOperationStatus.Done, objectId);
        Notify(InstallationCheckpointKind.OperationRecorded, transactionId, operation);
    }

    /// <summary>
    /// Share modes cannot stop another process from adding a hard link to a held file, so
    /// the link count of every file about to be owned is checked again before the commit.
    /// </summary>
    private static void VerifySingleLinks(InstallationPlan plan, Dictionary<int, ISecureFile> staged)
    {
        var conflicts = new List<InstallationConflict>();
        foreach (var (sequence, file) in staged)
        {
            if (file.Describe().LinkCount != 1)
            {
                var (pathBase, path) = plan.Unlocate(plan.Locate(plan.Placements[sequence]));
                conflicts.Add(new InstallationConflict(path, InstallationConflictKind.HardLinkedFile, Base: pathBase));
            }
        }

        for (var index = 0; index < plan.Kept.Count; index++)
        {
            if (plan.KeptHandles[index].Describe().LinkCount != 1)
            {
                conflicts.Add(new InstallationConflict(plan.Kept[index].Path, InstallationConflictKind.HardLinkedFile, plan.Kept[index].ModId, Base: plan.Kept[index].Base));
            }
        }

        foreach (var (sequence, file) in plan.Backups)
        {
            if (file.Describe().LinkCount != 1)
            {
                var operation = plan.Operations.Single(operation => operation.Sequence == sequence);
                conflicts.Add(new InstallationConflict(operation.Path, InstallationConflictKind.HardLinkedFile, Base: operation.Base));
            }
        }

        if (conflicts.Count > 0)
        {
            throw new InstallationIntegrityException("A file gained another hard link during the operation, so every change was rolled back.", conflicts);
        }
    }

    /// <summary>
    /// Repair path only. The commit releases the ownership records of files that were absent
    /// when the uninstall was planned. Their absence is proved again here, immediately before
    /// the commit and against the directories that are still held; when something is there by
    /// now, nothing is committed and every change is rolled back.
    /// </summary>
    private static void VerifyReleasedFilesAreStillAbsent(InstallationPlan plan, IReadOnlyCollection<OwnedFile>? placedAgain = null)
    {
        var appeared = InstallationPlanner.FindNoLongerAbsent(plan, placedAgain);
        if (appeared.Count > 0)
        {
            throw new InstallationIntegrityException(
                "Something appeared where an owned file was absent, so every change was rolled back.",
                appeared.Select(owner => new InstallationConflict(owner.Path, InstallationConflictKind.UnexpectedFile, owner.ModId, Base: owner.Base)).ToList());
        }
    }

    private void TryMarkUndone(long transactionId, int sequence)
    {
        try
        {
            _store.SetOperation(transactionId, sequence, InstallationOperationStatus.Undone, null);
        }
        catch (Exception)
        {
            // Recovery then decides from the target's evidence instead.
        }
    }

    private static void Release(Dictionary<int, ISecureFile> staged, InstallationPlan plan, ISecureDirectory? workspace)
    {
        foreach (var file in staged.Values)
        {
            file.Dispose();
        }

        staged.Clear();
        plan.Dispose();
        workspace?.Dispose();
    }

    private static void ValidateRequest(ModInstallationRequest request)
    {
        BepInExPluginDirectory.RequireSupportedGame(request.GameId);
        // A stable ID can never be an owner ID such as the loader's or the batch's.
        if (!StableId.IsValid(request.ModId) || !SemanticVersion.TryParse(request.Version, out _))
        {
            throw new InstallationRejectedException("The requested mod ID or version is not valid.");
        }

        if (request.PackageSha256 is not { Length: 64 } || !request.PackageSha256.All(char.IsAsciiHexDigitLower))
        {
            throw new InstallationRejectedException("The expected package SHA-256 must be 64 lowercase hexadecimal characters.");
        }

        if (request.PackageSizeBytes is <= 0 or > PackageLimits.MaxPackageBytes)
        {
            throw new InstallationRejectedException("The expected package size is outside the supported range.");
        }

        if (string.IsNullOrEmpty(request.PackagePath) || !Path.IsPathFullyQualified(request.PackagePath))
        {
            throw new InstallationRejectedException("The package path must be fully qualified.");
        }
    }

    private static FileStream OpenPackage(string path)
    {
        try
        {
            // Read sharing keeps the verified package from being rewritten until installation ends.
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InstallationRejectedException("The package could not be opened.");
        }
    }

    private UmodManifest VerifyPackage(FileStream package, ModInstallationRequest request, CancellationToken cancellationToken)
    {
        if (package.Length != request.PackageSizeBytes)
        {
            throw new InstallationRejectedException("The package size does not match the expected size.");
        }

        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                int read;
                while ((read = package.Read(buffer, 0, BufferSize)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != request.PackageSha256)
            {
                throw new InstallationRejectedException("The package SHA-256 does not match the expected hash.");
            }
        }

        package.Position = 0;
        return _inspector.Inspect(package, request.ModId, request.Version, cancellationToken);
    }

    /// <summary>Fails closed whenever the package needs something this adapter cannot verify.</summary>
    private static void ValidatePolicy(
        UmodManifest manifest,
        ModInstallationRequest request,
        SemanticVersion loaderVersion,
        IRequiredGameDetector? requiredGames)
    {
        if (manifest.Installer.Type != UmodInstallerType.BepInExPlugin)
        {
            throw new InstallationRejectedException("The package does not use the BepInEx plugin installer.");
        }

        var game = manifest.Games.FirstOrDefault(target => target.GameId == request.GameId)
            ?? throw new InstallationRejectedException("The package does not support this game.");
        if (!game.VersionConstraint.IsAny)
        {
            throw new InstallationRejectedException("The package requires a game version that the installer cannot verify.");
        }

        if (manifest.Dependencies.Count > 0)
        {
            throw new InstallationRejectedException("Packages with mod dependencies are not supported by this installer.");
        }

        foreach (var requiredGameId in manifest.RequiredGameIds
                     .Concat(request.CatalogRequiredGameIds)
                     .Distinct(StringComparer.Ordinal))
        {
            if (requiredGameId == request.GameId)
            {
                continue;
            }

            var status = requiredGames?.Check(requiredGameId);
            if (status?.State != RequiredGameState.Present)
            {
                throw new InstallationRejectedException("A required game is missing or cannot be verified.");
            }
        }

        foreach (var requirement in manifest.Requirements)
        {
            if (requirement.Id != BepInExPluginDirectory.RequirementId)
            {
                throw new InstallationRejectedException("The package declares a requirement that the installer cannot verify.");
            }

            if (!requirement.VersionConstraint.IsSatisfiedBy(loaderVersion))
            {
                throw new InstallationRejectedException("The installed BepInEx version does not satisfy the package's requirement.");
            }
        }

        // ADR 0015, section 7 (O3): a launcher-side floor for preloader patchers, whatever the
        // package's own constraint says.
        if (manifest.Files.Any(file => file.Root == UmodFileRoot.Patchers)
            && loaderVersion < BepInExPluginDirectory.MinimumPatcherLoaderVersion)
        {
            throw new InstallationRejectedException("This mod needs BepInEx 5.4.21 or newer for its preloader patcher.");
        }
    }

    /// <summary>ADR 0015, section 9: how many files of an inspected manifest use the <c>patchers</c> root.</summary>
    private static int PatcherFileCount(UmodManifest manifest) =>
        manifest.Files.Count(file => file.Root == UmodFileRoot.Patchers);

    internal static InstallationResult ConflictResult(IReadOnlyList<InstallationConflict> conflicts) => new(
        InstallationOutcome.Conflict,
        "The operation would affect files that the launcher cannot prove it owns. Nothing was changed.",
        null,
        conflicts.ToList());

    private void Notify(InstallationCheckpointKind kind, long transactionId, InstallationOperation? operation = null) =>
        _observer?.OnCheckpoint(new InstallationCheckpoint(kind, transactionId, operation?.Sequence ?? -1, operation?.Kind));
}

/// <summary>
/// Batch only: under the target lock the records no longer say what the caller confirmed when it
/// planned the changes. Thrown before anything is journaled; reported as
/// <see cref="InstallationOutcome.PlanChanged"/>.
/// </summary>
internal sealed class InstallationPlanChangedException(string message) : Exception(message);

/// <summary>Files changed during the operation in a way that forbids committing ownership.</summary>
internal sealed class InstallationIntegrityException(string message, IReadOnlyList<InstallationConflict> conflicts) : Exception(message)
{
    public IReadOnlyList<InstallationConflict> Conflicts { get; } = conflicts;
}
