using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using Launcher.Catalog;
using Launcher.Core.Installations;

namespace Launcher.Installers;

/// <summary>
/// Installs the pinned architecture-matched Windows BepInEx 5 loader without adopting
/// or overwriting an existing loader. Loader ownership and root-relative operations use a distinct journal.
/// </summary>
public sealed class BepInExLoaderInstaller
{
    private const int MaxPackageBytes = 2 * 1024 * 1024;
    private const int MaxEntryBytes = 1024 * 1024;
    private const long MaxExpandedBytes = 4 * 1024 * 1024;

    private readonly IInstallationFileSystem _fileSystem;
    private readonly IInstallationStore _store;
    private readonly IBepInExLoaderStore _loaderStore;
    private readonly VerifiedWorkspace _workspace;
    private readonly BepInExLoaderPackagePolicy _policy;
    private readonly BepInExInstaller _transactions;
    private readonly HashSet<string> _archiveEntrySet;
    private readonly HashSet<string> _installedFileSet;

    public BepInExLoaderInstaller(
        IInstallationFileSystem fileSystem,
        IInstallationStore store,
        IBepInExLoaderStore loaderStore,
        VerifiedWorkspace workspace,
        BepInExLoaderArchitecture architecture,
        IInstallationCheckpointObserver? observer = null)
        : this(fileSystem, store, loaderStore, workspace, BepInExLoaderRelease.PolicyFor(architecture), observer)
    {
    }

    internal BepInExLoaderInstaller(
        IInstallationFileSystem fileSystem,
        IInstallationStore store,
        IBepInExLoaderStore loaderStore,
        VerifiedWorkspace workspace,
        BepInExLoaderPackagePolicy policy,
        IInstallationCheckpointObserver? observer = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(loaderStore);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(policy);
        _fileSystem = fileSystem;
        _store = store;
        _loaderStore = loaderStore;
        _workspace = workspace;
        _policy = policy;
        _transactions = new BepInExInstaller(fileSystem, store, workspace, observer);
        _archiveEntrySet = policy.ArchiveEntries.ToHashSet(StringComparer.Ordinal);
        _installedFileSet = policy.InstalledFiles.ToHashSet(StringComparer.Ordinal);
    }

    public bool SupportsGame(string gameId) =>
        string.Equals(gameId, "inscryption", StringComparison.Ordinal)
        || string.Equals(gameId, "skul", StringComparison.Ordinal);

    public BepInExLoaderStatus GetStatus(string gameId, string gameRootPath)
    {
        if (!SupportsGame(gameId))
        {
            return new BepInExLoaderStatus(BepInExLoaderState.UnsupportedGame);
        }

        try
        {
            using var session = TargetSession.Open(_fileSystem, _store, _workspace, gameRootPath);
            if (_store.LoadUnfinishedTransactions(session.TargetId).Count > 0)
            {
                return new BepInExLoaderStatus(BepInExLoaderState.RecoveryRequired);
            }

            try
            {
                BepInExPluginDirectory.RequireUnityMonoGame(session.Root);
            }
            catch (InstallationRejectedException)
            {
                return new BepInExLoaderStatus(BepInExLoaderState.Incompatible);
            }

            var owned = _loaderStore.LoadLoaderInstallation(session.TargetId);
            if (owned is not null)
            {
                if (!IsOwnedInstallationUnchanged(session, owned))
                {
                    return new BepInExLoaderStatus(BepInExLoaderState.Modified, owned.Version);
                }

                return string.Equals(owned.PackageSha256, _policy.PackageSha256, StringComparison.Ordinal)
                    ? new BepInExLoaderStatus(BepInExLoaderState.InstalledByCryostation, owned.Version)
                    : new BepInExLoaderStatus(BepInExLoaderState.InstalledByCryostationIncompatible, owned.Version);
            }

            var loaderVersion = BepInExPluginDirectory.DetectLoaderVersion(session.Root);
            return loaderVersion is null
                ? new BepInExLoaderStatus(BepInExLoaderState.NotInstalled)
                : new BepInExLoaderStatus(BepInExLoaderState.InstalledExternally, loaderVersion.ToString());
        }
        catch (InstallationTargetBusyException)
        {
            return new BepInExLoaderStatus(BepInExLoaderState.Unavailable);
        }
        catch (InstallationRejectedException)
        {
            return new BepInExLoaderStatus(BepInExLoaderState.Incompatible);
        }
        catch (InstallationFileSystemException)
        {
            return new BepInExLoaderStatus(BepInExLoaderState.Unavailable);
        }
    }

    public InstallationResult Install(
        string gameId,
        string gameRootPath,
        ReadOnlyMemory<byte> package,
        CancellationToken cancellationToken = default)
    {
        if (!SupportsGame(gameId))
        {
            return Rejected("The BepInEx 5 loader is not supported for this game.");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var session = TargetSession.Open(_fileSystem, _store, _workspace, gameRootPath);
            if (_transactions.RecoverUnfinished(session) is { Succeeded: false } blocked)
            {
                return blocked;
            }

            var owned = _loaderStore.LoadLoaderInstallation(session.TargetId);
            if (owned is not null)
            {
                if (!IsOwnedInstallationUnchanged(session, owned))
                {
                    return Rejected("The Cryostation-managed loader files have changed; they will not be overwritten.");
                }

                return string.Equals(owned.PackageSha256, _policy.PackageSha256, StringComparison.Ordinal)
                    ? new InstallationResult(
                        InstallationOutcome.Succeeded,
                        "The Cryostation-managed BepInEx loader is already installed.",
                        InstallationTransactionKind.Install)
                    : Rejected("The Cryostation-managed loader uses a different pinned architecture; uninstall it before installing the matching release.");
            }

            var existingVersion = BepInExPluginDirectory.DetectLoaderVersion(session.Root);
            if (existingVersion is not null)
            {
                return new InstallationResult(
                    InstallationOutcome.Succeeded,
                    "BepInEx 5 is already present and will be used as-is.",
                    InstallationTransactionKind.Install);
            }

            BepInExPluginDirectory.RequireUnityMonoGame(session.Root);
            var packageBytes = package.ToArray();
            using var archiveStream = ValidatePackage(packageBytes, cancellationToken);
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: true);
            var files = ReadManifest(archive, cancellationToken);
            using var plan = PlanInstall(session.Root, files);
            if (plan.Conflicts.Count > 0)
            {
                return LoaderConflictResult(plan.Conflicts);
            }

            using var configuredPackage = BepInExDoorstopConfiguration.PrepareArchive(
                plan, archive, packageBytes, cancellationToken);
            using var configuredArchive = configuredPackage is null
                ? null
                : new ZipArchive(configuredPackage, ZipArchiveMode.Read, leaveOpen: true);

            return _transactions.Execute(
                session,
                plan,
                InstallationTransactionKind.Install,
                IBepInExLoaderStore.TransactionOwnerId,
                null,
                _policy.Version,
                configuredArchive ?? archive,
                (placed, _) => new InstallationCommit(null, placed, []),
                cancellationToken,
                (transactionId, commit) => _loaderStore.CommitLoader(
                    transactionId,
                    new BepInExLoaderInstallation(
                        _policy.Version,
                        _policy.PackageSha256,
                        commit.Files.Select(file => new BepInExLoaderOwnedFile(
                            file.Path,
                            file.Sha256,
                            file.SizeBytes,
                            file.ObjectId,
                            OriginalBackupFor(plan, file.Path, transactionId))).ToArray())),
                "BepInEx 5 was installed.");
        }
        catch (InstallationTargetBusyException)
        {
            return new InstallationResult(InstallationOutcome.Busy, "Another installation operation is using this game.");
        }
        catch (InstallationRejectedException exception)
        {
            return Rejected(exception.Message);
        }
        catch (OperationCanceledException)
        {
            return new InstallationResult(InstallationOutcome.Cancelled, "The operation was cancelled before changing the game.");
        }
        catch (InstallationFileSystemException)
        {
            return Rejected("The game directory could not be read safely; nothing was changed.");
        }
        catch (InvalidDataException)
        {
            return Rejected("The pinned BepInEx package failed validation; nothing was changed.");
        }
    }

    public InstallationResult Uninstall(
        string gameId,
        string gameRootPath,
        CancellationToken cancellationToken = default)
    {
        if (!SupportsGame(gameId))
        {
            return Rejected("The BepInEx 5 loader is not supported for this game.");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var session = TargetSession.Open(_fileSystem, _store, _workspace, gameRootPath);
            if (_transactions.RecoverUnfinished(session) is { Succeeded: false } blocked)
            {
                return blocked;
            }

            var owned = _loaderStore.LoadLoaderInstallation(session.TargetId);
            if (owned is null)
            {
                return Rejected("The loader was not installed by Cryostation; no files were removed.");
            }

            if (!IsOwnedInstallationUnchanged(session, owned))
            {
                return Rejected("The Cryostation-managed loader files have changed; no files were removed.");
            }

            using var plan = PlanUninstall(session, owned, cancellationToken);
            if (plan.Conflicts.Count > 0)
            {
                return LoaderConflictResult(plan.Conflicts);
            }

            return _transactions.Execute(
                session,
                plan,
                InstallationTransactionKind.Uninstall,
                IBepInExLoaderStore.TransactionOwnerId,
                owned.Version,
                null,
                null,
                (_, _) => new InstallationCommit(null, [], []),
                cancellationToken,
                (transactionId, _) => _loaderStore.CommitLoader(transactionId, null),
                "The Cryostation-managed BepInEx loader was removed.");
        }
        catch (InstallationTargetBusyException)
        {
            return new InstallationResult(InstallationOutcome.Busy, "Another installation operation is using this game.");
        }
        catch (InstallationRejectedException exception)
        {
            return Rejected(exception.Message);
        }
        catch (OperationCanceledException)
        {
            return new InstallationResult(InstallationOutcome.Cancelled, "The operation was cancelled before changing the game.");
        }
        catch (InstallationFileSystemException)
        {
            return Rejected("The game directory could not be read safely; nothing was changed.");
        }
    }

    private MemoryStream ValidatePackage(byte[] package, CancellationToken cancellationToken)
    {
        if (package.Length != _policy.PackageSizeBytes
            || package.Length > MaxPackageBytes
            || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(package)), _policy.PackageSha256, StringComparison.Ordinal))
        {
            throw new InstallationRejectedException("The BepInEx package did not match the pinned release.");
        }

        var stream = new MemoryStream(package, writable: false);
        try
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            if (archive.Entries.Count != _policy.ArchiveEntries.Count)
            {
                throw new InstallationRejectedException("The BepInEx archive layout is not supported.");
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            long totalExpanded = 0;
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_archiveEntrySet.Contains(entry.FullName)
                    || !seen.Add(entry.FullName)
                    || !IsSafeArchiveEntry(entry)
                    || entry.Length > MaxEntryBytes)
                {
                    throw new InstallationRejectedException("The BepInEx archive contains an unsupported entry.");
                }

                totalExpanded = checked(totalExpanded + entry.Length);
                if (totalExpanded > MaxExpandedBytes)
                {
                    throw new InstallationRejectedException("The BepInEx archive expands beyond the supported size.");
                }

                _ = HashEntry(entry, cancellationToken);
            }

            if (seen.Count != _archiveEntrySet.Count)
            {
                throw new InstallationRejectedException("The BepInEx archive is incomplete.");
            }

            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private IReadOnlyList<UmodFile> ReadManifest(ZipArchive archive, CancellationToken cancellationToken)
    {
        var entries = archive.Entries.ToDictionary(entry => entry.FullName, StringComparer.Ordinal);
        return _policy.InstalledFiles
            .Select(name =>
            {
                var entry = entries[name];
                var sha256 = HashEntry(entry, cancellationToken);
                return new UmodFile(name, name, entry.Length, sha256);
            })
            .ToArray();
    }

    private static string HashEntry(ZipArchiveEntry entry, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var input = entry.Open();
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long total = 0;
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                total += read;
                if (total > entry.Length || total > MaxEntryBytes)
                {
                    throw new InstallationRejectedException("A BepInEx archive entry exceeds its declared size.");
                }

                hash.AppendData(buffer, 0, read);
            }

            if (total != entry.Length)
            {
                throw new InstallationRejectedException("A BepInEx archive entry is incomplete.");
            }

            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch (InvalidDataException)
        {
            throw new InstallationRejectedException("The BepInEx archive contains invalid compressed data.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool IsSafeArchiveEntry(ZipArchiveEntry entry)
    {
        var name = entry.FullName;
        if (string.IsNullOrEmpty(name)
            || name.Contains('\\')
            || name.Contains(':')
            || name.StartsWith('/')
            || name.EndsWith('/')
            || (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0)
        {
            return false;
        }

        var unixKind = (entry.ExternalAttributes >> 16) & 0xF000;
        if (unixKind is 0x4000 or 0xA000)
        {
            return false;
        }

        return name.Split('/').All(segment => segment.Length > 0 && segment is not "." and not "..");
    }

    private InstallationPlan PlanInstall(ISecureDirectory root, IReadOnlyList<UmodFile> files)
    {
        var plan = new InstallationPlan(root);
        try
        {
            var blocked = new HashSet<string>(StringComparer.Ordinal);
            var missing = new HashSet<string>(StringComparer.Ordinal);
            var creates = new List<string>();
            var backups = new List<(OwnedFile Owner, ISecureFile Handle)>();
            var places = new List<UmodFile>();
            var directories = files
                .SelectMany(file => RelativePaths.Ancestors(file.Destination))
                .Append("BepInEx/plugins")
                .DistinctBy(RelativePaths.Key, StringComparer.Ordinal)
                .OrderBy(RelativePaths.Depth)
                .ThenBy(RelativePaths.Key, StringComparer.Ordinal);

            foreach (var directory in directories)
            {
                var key = RelativePaths.Key(directory);
                var parentKey = RelativePaths.Key(RelativePaths.Parent(directory));
                if (blocked.Contains(parentKey))
                {
                    blocked.Add(key);
                    continue;
                }

                if (missing.Contains(parentKey))
                {
                    missing.Add(key);
                    creates.Add(directory);
                    continue;
                }

                try
                {
                    if (plan.Directories.Open(directory) is null)
                    {
                        missing.Add(key);
                        creates.Add(directory);
                    }
                }
                catch (InstallationFileSystemException exception) when (exception.Kind is FileSystemErrorKind.ReparsePoint or FileSystemErrorKind.WrongKind)
                {
                    blocked.Add(key);
                    plan.Conflicts.Add(new InstallationConflict(
                        directory,
                        exception.Kind == FileSystemErrorKind.ReparsePoint
                            ? InstallationConflictKind.ReparsePoint
                            : InstallationConflictKind.UnexpectedFile));
                }
            }

            foreach (var file in files)
            {
                var parentKey = RelativePaths.Key(RelativePaths.Parent(file.Destination));
                if (blocked.Contains(parentKey))
                {
                    continue;
                }

                if (missing.Contains(parentKey))
                {
                    places.Add(file);
                    continue;
                }

                var parent = plan.Directories.Get(RelativePaths.Parent(file.Destination));
                var entry = parent.Inspect(RelativePaths.Name(file.Destination));
                if (entry is null)
                {
                    places.Add(file);
                }
                else if (entry.IsReparsePoint)
                {
                    plan.Conflicts.Add(new InstallationConflict(file.Destination, InstallationConflictKind.ReparsePoint));
                }
                else if (entry.Kind != FileSystemEntryKind.File)
                {
                    plan.Conflicts.Add(new InstallationConflict(file.Destination, InstallationConflictKind.UnexpectedDirectory));
                }
                else if (entry.LinkCount != 1)
                {
                    plan.Conflicts.Add(new InstallationConflict(file.Destination, InstallationConflictKind.HardLinkedFile));
                }
                else
                {
                    ISecureFile existing;
                    try
                    {
                        existing = parent.OpenFile(RelativePaths.Name(file.Destination));
                    }
                    catch (InstallationFileSystemException exception) when (
                        exception.Kind is FileSystemErrorKind.ReparsePoint or FileSystemErrorKind.WrongKind or FileSystemErrorKind.NotFound)
                    {
                        plan.Conflicts.Add(new InstallationConflict(
                            file.Destination,
                            exception.Kind == FileSystemErrorKind.ReparsePoint
                                ? InstallationConflictKind.ReparsePoint
                                : exception.Kind == FileSystemErrorKind.WrongKind
                                    ? InstallationConflictKind.UnexpectedDirectory
                                    : InstallationConflictKind.MissingOwnedFile));
                        continue;
                    }

                    var description = existing.Describe();
                    if (description.Id != entry.Id || description.Length != entry.Length || description.LinkCount != 1)
                    {
                        existing.Dispose();
                        plan.Conflicts.Add(new InstallationConflict(file.Destination, InstallationConflictKind.ModifiedOwnedFile));
                        continue;
                    }

                    var originalSha256 = InstallationPlanner.Hash(existing, description.Length, CancellationToken.None);
                    backups.Add((
                        new OwnedFile(
                            file.Destination,
                            IBepInExLoaderStore.TransactionOwnerId,
                            originalSha256,
                            description.Length,
                            description.Id.ToString()),
                        existing));
                    places.Add(file);
                }
            }

            InstallationPlanner.AddOperations(plan, creates, backups, places, retainBackups: true);
            return plan;
        }
        catch
        {
            plan.Dispose();
            throw;
        }
    }

    private InstallationPlan PlanUninstall(
        TargetSession session,
        BepInExLoaderInstallation installation,
        CancellationToken cancellationToken)
    {
        var plan = new InstallationPlan(session.Root);
        try
        {
            var ownershipPolicy = OwnershipPolicyFor(installation);
            if (ownershipPolicy is null || installation.Files.Count != ownershipPolicy.InstalledFiles.Count)
            {
                throw new InstallationRejectedException("The saved loader ownership record is not valid for a pinned release.");
            }

            var installedFileSet = ownershipPolicy.InstalledFiles.ToHashSet(StringComparer.Ordinal);
            var sequence = 0;
            foreach (var owner in installation.Files.OrderBy(file => RelativePaths.Key(file.Path), StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!installedFileSet.Contains(owner.Path)
                    || !TryParseObjectId(owner.ObjectId, out var expectedId))
                {
                    throw new InstallationRejectedException("The saved loader ownership record contains an unsupported file.");
                }

                var parent = plan.Directories.Open(RelativePaths.Parent(owner.Path));
                if (parent is null)
                {
                    plan.Conflicts.Add(new InstallationConflict(owner.Path, InstallationConflictKind.MissingOwnedFile));
                    continue;
                }

                ISecureFile handle;
                try
                {
                    handle = parent.OpenFile(RelativePaths.Name(owner.Path));
                }
                catch (InstallationFileSystemException exception) when (exception.Kind == FileSystemErrorKind.NotFound)
                {
                    plan.Conflicts.Add(new InstallationConflict(owner.Path, InstallationConflictKind.MissingOwnedFile));
                    continue;
                }

                var description = handle.Describe();
                var valid = description.Id == expectedId
                    && description.Length == owner.SizeBytes
                    && description.LinkCount == 1
                    && InstallationPlanner.Hash(handle, owner.SizeBytes, cancellationToken) == owner.Sha256;
                if (!valid)
                {
                    handle.Dispose();
                    plan.Conflicts.Add(new InstallationConflict(owner.Path, InstallationConflictKind.ModifiedOwnedFile));
                    continue;
                }

                sequence++;
                plan.Backups.Add(sequence, handle);
                plan.Operations.Add(new InstallationOperation(
                    sequence,
                    InstallationOperationKind.BackupFile,
                    owner.Path,
                    $"b{sequence}.backup",
                    owner.ObjectId,
                    owner.Sha256,
                    owner.SizeBytes,
                    InstallationOperationStatus.Pending));

                if (owner.OriginalBackup is not { } original)
                {
                    continue;
                }

                if (!IsValidOriginalBackup(original, out _))
                {
                    plan.Conflicts.Add(new InstallationConflict(owner.Path, InstallationConflictKind.ModifiedOwnedFile));
                    continue;
                }

                using var source = session.OpenTransactionDirectory(original.TransactionId);
                if (source is null)
                {
                    plan.Conflicts.Add(new InstallationConflict(owner.Path, InstallationConflictKind.MissingOwnedFile));
                    continue;
                }

                ISecureFile originalFile;
                try
                {
                    originalFile = source.OpenFile(original.WorkspaceName);
                }
                catch (InstallationFileSystemException exception) when (exception.Kind == FileSystemErrorKind.NotFound)
                {
                    plan.Conflicts.Add(new InstallationConflict(owner.Path, InstallationConflictKind.MissingOwnedFile));
                    continue;
                }

                var originalDescription = originalFile.Describe();
                if (originalDescription.Id.ToString() != original.ObjectId
                    || originalDescription.Length != original.SizeBytes
                    || originalDescription.LinkCount != 1
                    || InstallationPlanner.Hash(originalFile, original.SizeBytes, cancellationToken) != original.Sha256)
                {
                    originalFile.Dispose();
                    plan.Conflicts.Add(new InstallationConflict(owner.Path, InstallationConflictKind.ModifiedOwnedFile));
                    continue;
                }

                sequence++;
                plan.Restores.Add(sequence, originalFile);
                plan.Operations.Add(new InstallationOperation(
                    sequence,
                    InstallationOperationKind.RestoreOriginalFile,
                    owner.Path,
                    null,
                    original.ObjectId,
                    original.Sha256,
                    original.SizeBytes,
                    InstallationOperationStatus.Pending,
                    SourceTransactionId: original.TransactionId,
                    SourceWorkspaceName: original.WorkspaceName));
            }

            return plan;
        }
        catch
        {
            plan.Dispose();
            throw;
        }
    }

    private bool IsOwnedInstallationUnchanged(TargetSession session, BepInExLoaderInstallation installation)
    {
        var ownershipPolicy = OwnershipPolicyFor(installation);
        if (ownershipPolicy is null || installation.Files.Count != ownershipPolicy.InstalledFiles.Count)
        {
            return false;
        }

        var installedFileSet = ownershipPolicy.InstalledFiles.ToHashSet(StringComparer.Ordinal);
        if (!installedFileSet.SetEquals(installation.Files.Select(file => file.Path))
            || installation.Files.Any(file => !installedFileSet.Contains(file.Path)
                || file.SizeBytes < 0
                || file.Sha256.Length != 64
                || !file.Sha256.All(char.IsAsciiHexDigitLower)))
        {
            return false;
        }

        try
        {
            using var handles = new DirectoryHandles(session.Root);
            foreach (var owner in installation.Files)
            {
                if (!TryParseObjectId(owner.ObjectId, out var expectedId))
                {
                    return false;
                }

                var parent = handles.Open(RelativePaths.Parent(owner.Path));
                if (parent is null)
                {
                    return false;
                }

                using var file = parent.OpenFile(RelativePaths.Name(owner.Path));
                var description = file.Describe();
                if (description.Id != expectedId
                    || description.Length != owner.SizeBytes
                    || description.LinkCount != 1
                    || InstallationPlanner.Hash(file, owner.SizeBytes, CancellationToken.None) != owner.Sha256)
                {
                    return false;
                }

                if (owner.OriginalBackup is { } original && !IsOriginalBackupUnchanged(session, original))
                {
                    return false;
                }
            }

            return true;
        }
        catch (InstallationFileSystemException)
        {
            return false;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private BepInExLoaderPackagePolicy? OwnershipPolicyFor(BepInExLoaderInstallation installation)
    {
        if (!string.Equals(installation.Version, _policy.Version, StringComparison.Ordinal))
        {
            return null;
        }

        return BepInExLoaderRelease.PolicyForPackageSha256(installation.PackageSha256)
            ?? (string.Equals(installation.PackageSha256, _policy.PackageSha256, StringComparison.Ordinal)
                ? _policy
                : null);
    }

    private static BepInExLoaderOriginalFileBackup? OriginalBackupFor(
        InstallationPlan plan,
        string path,
        long transactionId)
    {
        var operation = plan.Operations.SingleOrDefault(operation =>
            operation.Kind == InstallationOperationKind.BackupFile
            && operation.RetainBackup
            && string.Equals(operation.Path, path, StringComparison.Ordinal));
        if (operation is null)
        {
            return null;
        }

        return new BepInExLoaderOriginalFileBackup(
            transactionId,
            operation.WorkspaceName!,
            operation.Sha256!,
            operation.SizeBytes,
            operation.ObjectId!);
    }

    private static bool IsOriginalBackupUnchanged(
        TargetSession session,
        BepInExLoaderOriginalFileBackup original)
    {
        if (!IsValidOriginalBackup(original, out _))
        {
            return false;
        }

        try
        {
            using var directory = session.OpenTransactionDirectory(original.TransactionId);
            if (directory is null)
            {
                return false;
            }

            using var file = directory.OpenFile(original.WorkspaceName);
            var description = file.Describe();
            return description.Id.ToString() == original.ObjectId
                && description.Length == original.SizeBytes
                && description.LinkCount == 1
                && InstallationPlanner.Hash(file, original.SizeBytes, CancellationToken.None) == original.Sha256;
        }
        catch (InstallationFileSystemException)
        {
            return false;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static bool IsValidOriginalBackup(BepInExLoaderOriginalFileBackup original, out FileSystemObjectId objectId)
    {
        if (original.TransactionId > 0
            && IsBackupWorkspaceName(original.WorkspaceName)
            && original.Sha256 is { Length: 64 }
            && original.Sha256.All(char.IsAsciiHexDigitLower)
            && original.SizeBytes >= 0)
        {
            return TryParseObjectId(original.ObjectId, out objectId);
        }

        objectId = default;
        return false;
    }

    private static bool IsBackupWorkspaceName(string value) =>
        value.Length > 2
        && value[0] == 'b'
        && value.EndsWith(".bak", StringComparison.Ordinal)
        && int.TryParse(value.AsSpan(1, value.Length - 5), out var sequence)
        && sequence > 0;

    private static InstallationResult LoaderConflictResult(IReadOnlyList<InstallationConflict> conflicts)
    {
        var paths = conflicts
            .Select(conflict => conflict.Path)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        var message = $"The loader operation cannot safely change these paths; nothing was changed: {string.Join(", ", paths)}.";
        return new InstallationResult(InstallationOutcome.Conflict, message, null, conflicts.ToList());
    }

    private static InstallationResult Rejected(string message) =>
        new(InstallationOutcome.Rejected, message);

    private static bool TryParseObjectId(string value, out FileSystemObjectId objectId)
    {
        try
        {
            objectId = FileSystemObjectId.Parse(value);
            return true;
        }
        catch (FormatException)
        {
            objectId = default;
            return false;
        }
    }
}
