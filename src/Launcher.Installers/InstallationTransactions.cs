using System.Globalization;
using Launcher.Core.Installations;

namespace Launcher.Installers;

/// <summary>
/// A locked installation target: the held game root, the held workspace, and the target's
/// cross-process lock. Transaction directories live in <c>workspace\transactions</c>.
/// A target is identified by the game root's file identity alone. The game ID selects the
/// installation policy, but the installer cannot prove which game a directory holds, so
/// locks, ownership, and the journal follow the directory however it is described.
/// </summary>
internal sealed class TargetSession : IDisposable
{
    private const string TransactionsDirectoryName = "transactions";

    private readonly IDisposable _targetLock;
    private ISecureDirectory? _transactions;

    private TargetSession(ISecureDirectory root, ISecureDirectory workspace, string targetId, IDisposable targetLock)
    {
        Root = root;
        Workspace = workspace;
        TargetId = targetId;
        _targetLock = targetLock;
    }

    public ISecureDirectory Root { get; }

    public ISecureDirectory Workspace { get; }

    public string TargetId { get; }

    public static TargetSession Open(
        IInstallationFileSystem fileSystem,
        IInstallationStore store,
        VerifiedWorkspace verifiedWorkspace,
        string gameRootPath)
    {
        ArgumentNullException.ThrowIfNull(verifiedWorkspace);
        ISecureRootDirectory? root = null;
        ISecureRootDirectory? workspace = null;
        try
        {
            root = OpenRoot(fileSystem, gameRootPath, "The game directory");
            workspace = OpenRoot(fileSystem, verifiedWorkspace.Path, "The installation workspace");
            if (workspace.Id != verifiedWorkspace.Id)
            {
                // The folder was replaced after the provider checked it: nothing is staged in it.
                throw new InstallationRejectedException("The installation workspace changed after it was checked.");
            }

            if (root.Id.VolumeSerialNumber != workspace.Id.VolumeSerialNumber)
            {
                throw new InstallationRejectedException("The installation workspace must be on the same volume as the game directory.");
            }

            if (root.Id == workspace.Id || workspace.AncestorIds.Contains(root.Id) || root.AncestorIds.Contains(workspace.Id))
            {
                throw new InstallationRejectedException(
                    "The installation workspace must be outside the game directory and must not contain it.");
            }

            var targetId = root.Id.ToString();
            return new TargetSession(root, workspace, targetId, store.AcquireTargetLock(targetId));
        }
        catch
        {
            workspace?.Dispose();
            root?.Dispose();
            throw;
        }
    }

    public ISecureDirectory CreateTransactionDirectory(long transactionId) =>
        Transactions.CreateDirectory(Name(transactionId));

    public ISecureDirectory? OpenTransactionDirectory(long transactionId)
    {
        try
        {
            return Transactions.OpenDirectory(Name(transactionId));
        }
        catch (InstallationFileSystemException exception) when (exception.Kind == FileSystemErrorKind.NotFound)
        {
            return null;
        }
    }

    public DirectoryRemovalResult RemoveTransactionDirectory(long transactionId, FileSystemObjectId directoryId) =>
        Transactions.RemoveEmptyDirectory(Name(transactionId), directoryId);

    public void Dispose()
    {
        _transactions?.Dispose();
        Workspace.Dispose();
        Root.Dispose();
        _targetLock.Dispose();
    }

    private ISecureDirectory Transactions => _transactions ??= OpenOrCreate(Workspace, TransactionsDirectoryName);

    private static string Name(long transactionId) => transactionId.ToString(CultureInfo.InvariantCulture);

    private static ISecureDirectory OpenOrCreate(ISecureDirectory parent, string name)
    {
        try
        {
            return parent.OpenDirectory(name);
        }
        catch (InstallationFileSystemException exception) when (exception.Kind == FileSystemErrorKind.NotFound)
        {
            try
            {
                return parent.CreateDirectory(name);
            }
            catch (InstallationFileSystemException collision) when (collision.Kind == FileSystemErrorKind.AlreadyExists)
            {
                return parent.OpenDirectory(name);
            }
        }
    }

    private static ISecureRootDirectory OpenRoot(IInstallationFileSystem fileSystem, string path, string label)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            throw new InstallationRejectedException($"{label} path must be fully qualified.");
        }

        try
        {
            return fileSystem.OpenRoot(path);
        }
        catch (InstallationFileSystemException exception)
        {
            throw new InstallationRejectedException(exception.Kind switch
            {
                FileSystemErrorKind.NotFound => $"{label} does not exist.",
                FileSystemErrorKind.ReparsePoint => $"{label} must not be a link or junction.",
                FileSystemErrorKind.WrongKind => $"{label} is not a directory.",
                FileSystemErrorKind.UnsupportedLocation => $"{label} must be on a local fixed NTFS volume.",
                _ => $"{label} could not be opened."
            });
        }
    }
}

/// <summary>
/// Finishes an interrupted or failed transaction from durable evidence only. A committed
/// transaction is completed; any other is rolled back. Every step is idempotent, so a crash
/// during recovery is resolved by running it again.
/// </summary>
internal sealed class TransactionResolver(IInstallationStore store, IInstallationCheckpointObserver? observer)
{
    private const int DirectoryRemovalAttempts = 20;
    private static readonly TimeSpan DirectoryRemovalRetryDelay = TimeSpan.FromMilliseconds(100);

    /// <remarks>
    /// A journal row whose format, owner, kind, batch mods and operation owners do not fit
    /// together (ADR 0013 section 3) is neither completed nor rolled back: the result is
    /// <see cref="InstallationTransactionState.RecoveryRequired"/> and the row and its evidence are
    /// kept exactly as found, which blocks the target.
    /// </remarks>
    public InstallationTransactionState Resolve(TargetSession session, InstallationTransaction transaction) =>
        !IsWellFormed(transaction) ? InstallationTransactionState.RecoveryRequired
        : transaction.State == InstallationTransactionState.Committed
            ? Complete(session, transaction)
            : RollBack(session, transaction);

    /// <summary>
    /// Format 1: one mod (a stable mod ID) or the loader (its owner ID), never the batch owner, any
    /// other owner ID, the batch kind or batch rows. Format 2: a batch
    /// owned by <see cref="IInstallationStore.BatchTransactionOwnerId"/> whose journaled mods and
    /// operations have the shape the store writes (<see cref="BatchJournalShape"/>: stable mod IDs,
    /// the repair rule only for a lone repair, from- and to-fields per role, and only directory
    /// creations, backups that are not retained and placements, each naming a journaled mod whose
    /// role has it). Any other format, including a row the store could not read
    /// (<see cref="InstallationTransaction.MalformedFormat"/>), is refused.
    /// </summary>
    internal static bool IsWellFormed(InstallationTransaction transaction) =>
        transaction.Format switch
        {
            InstallationTransaction.SingleFormat =>
                transaction.Kind != InstallationTransactionKind.Batch
                && (Launcher.Core.Catalog.StableId.IsValid(transaction.ModId)
                    || transaction.ModId == IBepInExLoaderStore.TransactionOwnerId)
                && transaction.BatchMods.Count == 0
                && transaction.Operations.All(operation => operation.ModId is null)
                && transaction.Operations.All(operation => HasUsableBase(operation, transaction.ModId)),
            InstallationTransaction.BatchFormat =>
                transaction.Kind == InstallationTransactionKind.Batch
                && transaction.ModId == IInstallationStore.BatchTransactionOwnerId
                && BatchJournalShape.AreValidOperations(transaction.BatchMods, transaction.Operations)
                && transaction.Operations.All(operation => HasUsableBase(operation, operation.ModId!)),
            _ => false
        };

    /// <summary>
    /// ADR 0015, section 5: the resolver dispatches on the base. The loader's operations are relative
    /// to the game folder and keep the default <see cref="InstallationPathBase.Plugins"/>; a mod's
    /// operation is relative to <c>BepInEx\plugins</c>, or, with <see cref="InstallationPathBase.BepInEx"/>,
    /// inside <c>patchers</c>: the folder, <c>patchers/&lt;modId&gt;</c> below it, and only that mod's own
    /// folder for a file. Any other base or shape is not acted on (the row is kept as found).
    /// </summary>
    internal static bool HasUsableBase(InstallationOperation operation, string owner) => operation.Base switch
    {
        InstallationPathBase.Plugins => true,
        InstallationPathBase.BepInEx => owner != IBepInExLoaderStore.TransactionOwnerId
            && IsOwnPatcherPath(operation, owner),
        _ => false
    };

    private static bool IsOwnPatcherPath(InstallationOperation operation, string modId)
    {
        var components = operation.Path.Split('/');
        if (!string.Equals(components[0], ModLayout.PatchersFolder, StringComparison.Ordinal))
        {
            return false;
        }

        return operation.Kind == InstallationOperationKind.CreateDirectory
            ? components.Length == 1 || string.Equals(components[1], modId, StringComparison.Ordinal)
            : operation.Kind is InstallationOperationKind.BackupFile or InstallationOperationKind.PlaceFile
                && components.Length >= 3
                && string.Equals(components[1], modId, StringComparison.Ordinal);
    }

    /// <summary>Deletes the replaced originals and staging area, then removes empty created directories.</summary>
    public InstallationTransactionState Complete(TargetSession session, InstallationTransaction transaction)
    {
        var directory = session.OpenTransactionDirectory(transaction.Id);
        if (directory is not null)
        {
            var directoryId = directory.Id;
            using (directory)
            {
                foreach (var operation in transaction.Operations.Where(operation => operation.WorkspaceName is not null))
                {
                    if (operation.RetainBackup)
                    {
                        if (!MatchesFile(directory, operation.WorkspaceName!, operation))
                        {
                            throw new InstallationIntegrityException(
                                "A retained original file backup could not be verified.",
                                [new InstallationConflict(operation.Path, InstallationConflictKind.ModifiedOwnedFile)]);
                        }
                    }
                    else
                    {
                        DeleteJournaledWorkspaceFile(directory, operation);
                    }
                }
            }

            if (!transaction.Operations.Any(operation => operation.RetainBackup)
                && session.RemoveTransactionDirectory(transaction.Id, directoryId) == DirectoryRemovalResult.NotEmpty)
            {
                throw new InstallationIntegrityException("Unverified temporary entries prevent safe cleanup.", []);
            }
        }

        RemoveRestoredOriginalBackups(session, transaction);
        RemoveEmptyCreatedDirectories(session);
        store.SetTransactionState(transaction.Id, InstallationTransactionState.Completed);
        Notify(InstallationCheckpointKind.Completed, transaction.Id);
        return InstallationTransactionState.Completed;
    }

    /// <summary>
    /// Undoes started operations in reverse order. An operation is undone only when the
    /// evidence proves which object is where; otherwise the transaction requires recovery.
    /// </summary>
    public InstallationTransactionState RollBack(TargetSession session, InstallationTransaction transaction)
    {
        store.SetTransactionState(transaction.Id, InstallationTransactionState.RollingBack);
        var failed = false;
        var directory = session.OpenTransactionDirectory(transaction.Id) ?? session.CreateTransactionDirectory(transaction.Id);
        var directoryId = directory.Id;
        using (directory)
        {
            BepInExPluginDirectory? layout = null;
            DirectoryHandles? handles = null;
            try
            {
                foreach (var operation in transaction.Operations
                    .Where(operation => operation.Status is InstallationOperationStatus.Started or InstallationOperationStatus.Done)
                    .OrderByDescending(operation => operation.Sequence))
                {
                    bool undone;
                    try
                    {
                        if (handles is null)
                        {
                            if (transaction.ModId == IBepInExLoaderStore.TransactionOwnerId)
                            {
                                handles = new DirectoryHandles(session.Root);
                            }
                            else
                            {
                                layout = BepInExPluginDirectory.Open(session.Root, verifyLoader: false);
                                handles = DirectoryHandles.ForMods(layout);
                            }
                        }

                        // The loader keeps the game root; a mod operation is located by its base.
                        var located = transaction.ModId == IBepInExLoaderStore.TransactionOwnerId
                            ? operation.Base == InstallationPathBase.Plugins
                                ? operation.Path
                                : throw new InvalidDataException("A loader operation has an unsupported base.")
                            : ModLayout.Locate(operation.Base, operation.Path);
                        undone = Undo(session, transaction.Id, operation, located, directory, handles);
                    }
                    catch (Exception)
                    {
                        // Any failure leaves the operation for a later recovery attempt.
                        undone = false;
                    }

                    if (undone)
                    {
                        store.SetOperation(transaction.Id, operation.Sequence, InstallationOperationStatus.Undone, null);
                    }
                    else
                    {
                        failed = true;
                    }
                }
            }
            finally
            {
                handles?.Dispose();
                layout?.Dispose();
            }

            if (!failed)
            {
                foreach (var operation in transaction.Operations.Where(operation => operation.Kind == InstallationOperationKind.PlaceFile))
                {
                    DeleteWorkspaceFile(directory, operation.WorkspaceName!);
                }
            }
        }

        if (failed)
        {
            store.SetTransactionState(transaction.Id, InstallationTransactionState.RecoveryRequired);
            return InstallationTransactionState.RecoveryRequired;
        }

        session.RemoveTransactionDirectory(transaction.Id, directoryId);
        store.SetTransactionState(transaction.Id, InstallationTransactionState.RolledBack);
        return InstallationTransactionState.RolledBack;
    }

    /// <param name="located">The operation's path below the root of <paramref name="handles"/>.</param>
    private bool Undo(
        TargetSession session,
        long transactionId,
        InstallationOperation operation,
        string located,
        ISecureDirectory workspace,
        DirectoryHandles handles)
    {
        var parent = handles.Open(RelativePaths.Parent(located));
        var name = RelativePaths.Name(located);
        switch (operation.Kind)
        {
            case InstallationOperationKind.PlaceFile:
            {
                if (operation.ObjectId is null || operation.Sha256 is null)
                {
                    return false;
                }

                if (MatchesFile(workspace, operation.WorkspaceName!, operation, allowAdditionalLinks: true))
                {
                    return true;
                }

                if (parent is null || !MatchesFile(parent, name, operation, allowAdditionalLinks: true))
                {
                    return false;
                }

                using (var placed = parent.OpenFile(name))
                {
                    placed.MoveTo(workspace, operation.WorkspaceName!);
                }

                Notify(InstallationCheckpointKind.UndoApplied, transactionId, operation);
                return true;
            }

            case InstallationOperationKind.BackupFile:
            {
                if (parent is null || operation.ObjectId is null || operation.Sha256 is null)
                {
                    return false;
                }

                if (!MatchesFile(workspace, operation.WorkspaceName!, operation))
                {
                    return parent is not null && MatchesFile(parent, name, operation);
                }

                using (var backup = workspace.OpenFile(operation.WorkspaceName!))
                {
                    backup.MoveTo(parent, name);
                }

                Notify(InstallationCheckpointKind.UndoApplied, transactionId, operation);
                return true;
            }

            case InstallationOperationKind.RestoreOriginalFile:
            {
                if (operation.SourceTransactionId is not { } sourceTransactionId
                    || operation.SourceWorkspaceName is not { Length: > 0 } sourceWorkspaceName
                    || operation.ObjectId is null
                    || operation.Sha256 is null)
                {
                    return false;
                }

                using var source = session.OpenTransactionDirectory(sourceTransactionId);
                if (source is null)
                {
                    return false;
                }

                if (MatchesFile(source, sourceWorkspaceName, operation))
                {
                    return parent is null || parent.Inspect(name) is null;
                }

                if (parent is null || !MatchesFile(parent, name, operation))
                {
                    return false;
                }

                using (var original = parent.OpenFile(name))
                {
                    original.MoveTo(source, sourceWorkspaceName);
                }

                Notify(InstallationCheckpointKind.UndoApplied, transactionId, operation);
                return true;
            }

            case InstallationOperationKind.CreateDirectory:
            {
                if (operation.ObjectId is null)
                {
                    // A directory found after an unacknowledged create may be foreign.
                    // Leave any staged entry in the private workspace; it cannot be
                    // distinguished from a replacement after a process restart.
                    return true;
                }

                var expectedId = FileSystemObjectId.Parse(operation.ObjectId);
                var stagedName = operation.WorkspaceName
                    ?? throw new InvalidDataException("A directory operation has no staging name.");
                var stagedEntry = workspace.Inspect(stagedName);
                if (stagedEntry is { Kind: FileSystemEntryKind.Directory, IsReparsePoint: false, Id: var stagedId }
                    && stagedId == expectedId)
                {
                    var stagedResult = RemoveEmptyDirectoryWithRetry(workspace, stagedName, expectedId);
                    return stagedResult is DirectoryRemovalResult.Removed or DirectoryRemovalResult.Missing or DirectoryRemovalResult.NotEmpty;
                }

                if (stagedEntry is not null)
                {
                    return false;
                }

                if (parent is null)
                {
                    return true;
                }

                var targetEntry = parent.Inspect(name);
                if (targetEntry is null)
                {
                    return true;
                }

                if (targetEntry is not { Kind: FileSystemEntryKind.Directory, IsReparsePoint: false, Id: var targetId }
                    || targetId != expectedId)
                {
                    return false;
                }

                handles.Release(located);
                var result = RemoveEmptyDirectoryWithRetry(parent, name, expectedId);
                if (result == DirectoryRemovalResult.Removed)
                {
                    Notify(InstallationCheckpointKind.UndoApplied, transactionId, operation);
                }

                return result is DirectoryRemovalResult.Removed or DirectoryRemovalResult.Missing or DirectoryRemovalResult.NotEmpty;
            }

            default:
                return false;
        }
    }

    /// <summary>
    /// Removes recorded created directories that are empty and still the same objects, in both bases
    /// (ADR 0015): deepest first, so <c>patchers/&lt;modId&gt;</c> goes before a created <c>patchers</c>.
    /// </summary>
    private void RemoveEmptyCreatedDirectories(TargetSession session)
    {
        var state = store.LoadTarget(session.TargetId);
        if (state.Directories.Count == 0)
        {
            return;
        }

        BepInExPluginDirectory layout;
        try
        {
            layout = BepInExPluginDirectory.Open(session.Root, verifyLoader: false);
        }
        catch (InstallationRejectedException)
        {
            return;
        }

        using (layout)
        using (var handles = DirectoryHandles.ForMods(layout))
        {
            var files = state.Files.Select(ModLayout.Locate).ToList();
            foreach (var (directory, located) in state.Directories
                .Select(directory => (Directory: directory, Located: ModLayout.Locate(directory)))
                .OrderByDescending(item => RelativePaths.Depth(item.Located))
                .ThenBy(item => RelativePaths.Key(item.Located), StringComparer.Ordinal))
            {
                if (files.Any(file => RelativePaths.IsUnder(file, located)))
                {
                    continue;
                }

                DirectoryRemovalResult result;
                try
                {
                    var parent = handles.Open(RelativePaths.Parent(located));
                    handles.Release(located);
                    result = parent is null
                        ? DirectoryRemovalResult.Missing
                        : parent.RemoveEmptyDirectory(RelativePaths.Name(located), FileSystemObjectId.Parse(directory.ObjectId));
                }
                catch (InstallationFileSystemException exception)
                    when (exception.Kind is FileSystemErrorKind.ReparsePoint or FileSystemErrorKind.WrongKind)
                {
                    result = DirectoryRemovalResult.Changed;
                }

                if (result != DirectoryRemovalResult.NotEmpty)
                {
                    store.RemoveCreatedDirectory(session.TargetId, directory.Path, directory.Base);
                }
            }
        }
    }

    private static void RemoveRestoredOriginalBackups(TargetSession session, InstallationTransaction transaction)
    {
        var restorations = transaction.Operations
            .Where(operation => operation.Kind == InstallationOperationKind.RestoreOriginalFile)
            .ToArray();
        if (restorations.Length == 0)
        {
            return;
        }

        if (restorations.Any(operation => operation.SourceTransactionId is null
            || string.IsNullOrWhiteSpace(operation.SourceWorkspaceName)))
        {
            throw new InstallationIntegrityException("An original-file restoration has no safe backup reference.", []);
        }

        using var target = new DirectoryHandles(session.Root);
        foreach (var group in restorations.GroupBy(operation => operation.SourceTransactionId!.Value))
        {
            var source = session.OpenTransactionDirectory(group.Key);
            var sourceId = source?.Id;
            using (source)
            {
                foreach (var operation in group)
                {
                    if (operation.Sha256 is null)
                    {
                        throw new InstallationIntegrityException("An original-file restoration has no content hash.", []);
                    }

                    if (source is not null && source.Inspect(operation.SourceWorkspaceName!) is not null)
                    {
                        throw new InstallationIntegrityException("A restored original backup still exists unexpectedly.", []);
                    }

                    var parent = target.Open(RelativePaths.Parent(operation.Path));
                    if (parent is null || !MatchesFile(parent, RelativePaths.Name(operation.Path), operation))
                    {
                        throw new InstallationIntegrityException("A restored original file changed before backup cleanup.", []);
                    }
                }
            }

            if (sourceId is { } id
                && session.RemoveTransactionDirectory(group.Key, id) == DirectoryRemovalResult.NotEmpty)
            {
                throw new InstallationIntegrityException("Unverified original backups prevent safe cleanup.", []);
            }
        }
    }

    /// <summary>Deletes a regular file from the launcher-owned transaction directory, if present.</summary>
    private static void DeleteWorkspaceFile(ISecureDirectory directory, string name)
    {
        if (directory.Inspect(name) is not { Kind: FileSystemEntryKind.File, IsReparsePoint: false })
        {
            return;
        }

        using var file = directory.OpenFile(name);
        file.Delete();
    }

    private static DirectoryRemovalResult RemoveEmptyDirectoryWithRetry(
        ISecureDirectory parent,
        string name,
        FileSystemObjectId expectedId)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return parent.RemoveEmptyDirectory(name, expectedId);
            }
            catch (InstallationFileSystemException exception) when (
                exception.Kind == FileSystemErrorKind.InUse && attempt + 1 < DirectoryRemovalAttempts)
            {
                Thread.Sleep(DirectoryRemovalRetryDelay);
            }
        }
    }

    /// <summary>
    /// After a commit, deletes a workspace file only while it is still the journaled object
    /// with the journaled size. Anything else is preserved and keeps cleanup pending.
    /// </summary>
    private static void DeleteJournaledWorkspaceFile(ISecureDirectory directory, InstallationOperation operation)
    {
        var name = operation.WorkspaceName!;
        var entry = directory.Inspect(name);
        if (entry is null)
        {
            return;
        }

        if (operation.ObjectId is null || entry is not { Kind: FileSystemEntryKind.File, IsReparsePoint: false })
        {
            throw new InstallationIntegrityException("A temporary entry could not be verified for cleanup.", []);
        }

        using var file = directory.OpenFile(name);
        var opened = file.Describe();
        if (opened.Id.ToString() != operation.ObjectId || opened.Length != operation.SizeBytes)
        {
            throw new InstallationIntegrityException("A temporary file changed before cleanup.", []);
        }

        file.Delete();
    }

    private static bool MatchesFile(
        ISecureDirectory directory,
        string name,
        InstallationOperation operation,
        bool allowAdditionalLinks = false)
    {
        var entry = directory.Inspect(name);
        if (entry is not { Kind: FileSystemEntryKind.File, IsReparsePoint: false }
            || (!allowAdditionalLinks && entry.LinkCount != 1)
            || entry.LinkCount < 1
            || entry.Id.ToString() != operation.ObjectId
            || entry.Length != operation.SizeBytes)
        {
            return false;
        }

        using var file = directory.OpenFile(name);
        var opened = file.Describe();
        return opened.Id.ToString() == operation.ObjectId
            && opened.Length == operation.SizeBytes
            && (allowAdditionalLinks || opened.LinkCount == 1)
            && opened.LinkCount >= 1
            && InstallationPlanner.Hash(file, operation.SizeBytes, CancellationToken.None) == operation.Sha256;
    }

    private void Notify(InstallationCheckpointKind kind, long transactionId, InstallationOperation? operation = null) =>
        observer?.OnCheckpoint(new InstallationCheckpoint(kind, transactionId, operation?.Sequence ?? -1, operation?.Kind));
}
