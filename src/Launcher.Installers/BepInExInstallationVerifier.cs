using System.Globalization;
using Launcher.Core.Installations;

namespace Launcher.Installers;

/// <summary>
/// Compares what the ownership records list for one mod, or for the Cryostation-managed loader,
/// with what is in the game folder: existence, file identity, link count, size and SHA-256 of
/// every owned file, and existence and identity of every folder created for the mod. These are
/// the checks the uninstall applies before it removes a file, so the report says what an
/// uninstall would find. It is read-only: it opens entries through held, link-rejecting handles,
/// reads them and closes them. It creates, writes, moves and deletes nothing, changes no record,
/// and never recovers an interrupted operation. Paths in the report are relative to their root,
/// which each finding names (ADR 0015: <c>BepInEx\plugins</c>, or the <c>BepInEx</c> folder for a
/// preloader patcher path <c>patchers/...</c>); the launcher never logs them.
/// </summary>
public sealed class BepInExInstallationVerifier
{
    private const string BepInExDirectory = "BepInEx";
    private const string TransactionsDirectory = "transactions";

    private readonly IInstallationFileSystem _fileSystem;
    private readonly IInstallationStore _store;
    private readonly IBepInExLoaderStore? _loaderStore;

    public BepInExInstallationVerifier(
        IInstallationFileSystem fileSystem,
        IInstallationStore store,
        IBepInExLoaderStore? loaderStore = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(store);
        _fileSystem = fileSystem;
        _store = store;
        _loaderStore = loaderStore;
    }

    /// <summary>Verifies the files and created folders of one recorded mod.</summary>
    public InstallationVerificationReport VerifyMod(
        string gameId,
        string gameRootPath,
        string modId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        ArgumentException.ThrowIfNullOrEmpty(gameRootPath);
        ArgumentException.ThrowIfNullOrEmpty(modId);
        return Run(gameId, gameRootPath, cancellationToken, (root, targetId) =>
        {
            var state = _store.LoadTarget(targetId);
            var installed = state.Mods.FirstOrDefault(mod => string.Equals(mod.ModId, modId, StringComparison.Ordinal));
            if (installed is null)
            {
                return InstallationVerificationReport.WithoutComparison(VerificationStatus.NotInstalled);
            }

            // Both roots are reached through the game folder's held handle, component by component.
            var files = state.Files.Where(file => string.Equals(file.ModId, modId, StringComparison.Ordinal)).ToList();
            var located = files.Select(ModLayout.Locate).ToList();
            var folders = state.Directories
                .Where(directory => located.Any(file => RelativePaths.IsUnder(file, ModLayout.Locate(directory))))
                .ToList();
            var tally = new Tally();
            using var handles = new DirectoryHandles(root);
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                tally.Add(
                    VerifiedItemKind.File,
                    file.Path,
                    CheckFile(handles, BepInExDirectory + "/" + ModLayout.Locate(file), file.Sha256, file.SizeBytes, file.ObjectId, cancellationToken),
                    file.Base);
            }

            foreach (var folder in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                tally.Add(
                    VerifiedItemKind.CreatedFolder,
                    folder.Path,
                    CheckFolder(handles, BepInExDirectory + "/" + ModLayout.Locate(folder), folder.ObjectId),
                    folder.Base);
            }

            return tally.ToReport(installed.Version, installed.PackageSha256);
        });
    }

    /// <summary>
    /// Verifies the files of the Cryostation-managed loader and the original game files it keeps
    /// for uninstall. An external loader has no record and is reported as not installed.
    /// </summary>
    /// <param name="workspacePath">
    /// Where the retained originals are kept, outside the game folder. It is only opened and
    /// read; a workspace that does not exist is not created, and its originals count as missing.
    /// </param>
    public InstallationVerificationReport VerifyLoader(
        string gameId,
        string gameRootPath,
        string workspacePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        ArgumentException.ThrowIfNullOrEmpty(gameRootPath);
        ArgumentException.ThrowIfNullOrEmpty(workspacePath);
        var loaderStore = _loaderStore
            ?? throw new InvalidOperationException("Loader records are not available to this verifier.");
        return Run(gameId, gameRootPath, cancellationToken, (root, targetId) =>
        {
            var installation = loaderStore.LoadLoaderInstallation(targetId);
            if (installation is null)
            {
                return InstallationVerificationReport.WithoutComparison(VerificationStatus.NotInstalled);
            }

            var tally = new Tally();
            using var handles = new DirectoryHandles(root);
            foreach (var file in installation.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                tally.Add(
                    VerifiedItemKind.File,
                    file.Path,
                    CheckFile(handles, file.Path, file.Sha256, file.SizeBytes, file.ObjectId, cancellationToken));
            }

            var backups = installation.Files.Where(file => file.OriginalBackup is not null).ToList();
            if (backups.Count > 0)
            {
                CheckBackups(workspacePath, backups, tally, cancellationToken);
            }

            return tally.ToReport(installation.Version, null);
        });
    }

    private InstallationVerificationReport Run(
        string gameId,
        string gameRootPath,
        CancellationToken cancellationToken,
        Func<ISecureDirectory, string, InstallationVerificationReport> compare)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            BepInExPluginDirectory.RequireSupportedGame(gameId);
            if (!Path.IsPathFullyQualified(gameRootPath))
            {
                return InstallationVerificationReport.WithoutComparison(VerificationStatus.TargetRejected);
            }

            ISecureRootDirectory root;
            try
            {
                // A link or junction at or above the game folder is refused here, not followed.
                root = _fileSystem.OpenRoot(gameRootPath);
            }
            catch (InstallationFileSystemException exception)
            {
                return InstallationVerificationReport.WithoutComparison(exception.Kind is
                    FileSystemErrorKind.ReparsePoint or FileSystemErrorKind.NotFound
                    or FileSystemErrorKind.WrongKind or FileSystemErrorKind.UnsupportedLocation
                    or FileSystemErrorKind.InvalidName
                        ? VerificationStatus.TargetRejected
                        : VerificationStatus.Unavailable);
            }

            using (root)
            {
                // The target is the folder's identity, as for every installer operation. The
                // lock keeps an install or uninstall from changing the game during the comparison.
                var targetId = root.Id.ToString();
                using var targetLock = _store.AcquireTargetLock(targetId);
                if (_store.LoadUnfinishedTransactions(targetId).Count > 0)
                {
                    // Recovery changes files, so it is left to the next install or uninstall.
                    return InstallationVerificationReport.WithoutComparison(VerificationStatus.RecoveryPending);
                }

                return compare(root, targetId);
            }
        }
        catch (InstallationTargetBusyException)
        {
            return InstallationVerificationReport.WithoutComparison(VerificationStatus.Busy);
        }
        catch (InstallationRejectedException)
        {
            return InstallationVerificationReport.WithoutComparison(VerificationStatus.TargetRejected);
        }
        catch (OperationCanceledException)
        {
            return InstallationVerificationReport.WithoutComparison(VerificationStatus.Cancelled);
        }
    }

    private void CheckBackups(
        string workspacePath,
        List<BepInExLoaderOwnedFile> files,
        Tally tally,
        CancellationToken cancellationToken)
    {
        ISecureRootDirectory? workspace = null;
        var unopened = new Finding(VerifiedItemState.Missing, VerificationDetail.None);
        try
        {
            if (Path.IsPathFullyQualified(workspacePath))
            {
                workspace = _fileSystem.OpenRoot(workspacePath);
            }
        }
        catch (InstallationFileSystemException exception)
        {
            if (exception.Kind != FileSystemErrorKind.NotFound)
            {
                unopened = new Finding(VerifiedItemState.Unexpected, DetailFor(exception.Kind));
            }
        }

        using (workspace)
        using (var handles = workspace is null ? null : new DirectoryHandles(workspace))
        {
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var backup = file.OriginalBackup!;
                Finding finding;
                if (handles is null)
                {
                    finding = unopened;
                }
                else if (backup.TransactionId <= 0 || !IsSingleName(backup.WorkspaceName))
                {
                    finding = new Finding(VerifiedItemState.Unexpected, VerificationDetail.Unreadable);
                }
                else
                {
                    var path = string.Create(
                        CultureInfo.InvariantCulture,
                        $"{TransactionsDirectory}/{backup.TransactionId}/{backup.WorkspaceName}");
                    finding = CheckFile(handles, path, backup.Sha256, backup.SizeBytes, backup.ObjectId, cancellationToken);
                }

                tally.Add(VerifiedItemKind.OriginalBackup, file.Path, finding);
            }
        }
    }

    /// <summary>
    /// The uninstall's own proof for an owned file: the recorded object, a single link, the
    /// recorded size and the recorded SHA-256. The file is opened, read and closed.
    /// </summary>
    private static Finding CheckFile(
        DirectoryHandles handles,
        string path,
        string sha256,
        long sizeBytes,
        string objectId,
        CancellationToken cancellationToken)
    {
        try
        {
            var parent = handles.Open(RelativePaths.Parent(path));
            if (parent is null)
            {
                return new Finding(VerifiedItemState.Missing, VerificationDetail.None);
            }

            var name = RelativePaths.Name(path);
            var entry = parent.Inspect(name);
            if (entry is null)
            {
                return new Finding(VerifiedItemState.Missing, VerificationDetail.None);
            }

            if (entry.IsReparsePoint)
            {
                return new Finding(VerifiedItemState.Unexpected, VerificationDetail.Link);
            }

            if (entry.Kind != FileSystemEntryKind.File)
            {
                return new Finding(VerifiedItemState.Unexpected, VerificationDetail.WrongKind);
            }

            // Read access only: this handle cannot write, move or delete the file.
            using var file = parent.OpenFileForRead(name);
            var description = file.Describe();
            if (!string.Equals(description.Id.ToString(), objectId, StringComparison.Ordinal))
            {
                return new Finding(VerifiedItemState.Modified, VerificationDetail.Replaced);
            }

            if (description.LinkCount != 1)
            {
                return new Finding(VerifiedItemState.Unexpected, VerificationDetail.HardLinked);
            }

            if (description.Length != sizeBytes
                || !string.Equals(InstallationPlanner.Hash(file, sizeBytes, cancellationToken), sha256, StringComparison.Ordinal))
            {
                return new Finding(VerifiedItemState.Modified, VerificationDetail.ContentChanged);
            }

            return new Finding(VerifiedItemState.Intact, VerificationDetail.None);
        }
        catch (InvalidDataException)
        {
            // The file changed its length while it was read.
            return new Finding(VerifiedItemState.Modified, VerificationDetail.ContentChanged);
        }
        catch (InstallationFileSystemException exception)
        {
            return exception.Kind == FileSystemErrorKind.NotFound
                ? new Finding(VerifiedItemState.Missing, VerificationDetail.None)
                : new Finding(VerifiedItemState.Unexpected, DetailFor(exception.Kind));
        }
        catch (IOException)
        {
            return new Finding(VerifiedItemState.Unexpected, VerificationDetail.Unreadable);
        }
    }

    /// <summary>A created folder is intact while it is still the directory the launcher created.</summary>
    private static Finding CheckFolder(DirectoryHandles handles, string path, string objectId)
    {
        try
        {
            var parent = handles.Open(RelativePaths.Parent(path));
            var entry = parent?.Inspect(RelativePaths.Name(path));
            if (entry is null)
            {
                return new Finding(VerifiedItemState.Missing, VerificationDetail.None);
            }

            if (entry.IsReparsePoint)
            {
                return new Finding(VerifiedItemState.Unexpected, VerificationDetail.Link);
            }

            if (entry.Kind != FileSystemEntryKind.Directory)
            {
                return new Finding(VerifiedItemState.Unexpected, VerificationDetail.WrongKind);
            }

            return string.Equals(entry.Id.ToString(), objectId, StringComparison.Ordinal)
                ? new Finding(VerifiedItemState.Intact, VerificationDetail.None)
                : new Finding(VerifiedItemState.Unexpected, VerificationDetail.Replaced);
        }
        catch (InstallationFileSystemException exception)
        {
            return exception.Kind == FileSystemErrorKind.NotFound
                ? new Finding(VerifiedItemState.Missing, VerificationDetail.None)
                : new Finding(VerifiedItemState.Unexpected, DetailFor(exception.Kind));
        }
    }

    private static VerificationDetail DetailFor(FileSystemErrorKind kind) => kind switch
    {
        FileSystemErrorKind.ReparsePoint => VerificationDetail.Link,
        FileSystemErrorKind.WrongKind => VerificationDetail.WrongKind,
        FileSystemErrorKind.InUse => VerificationDetail.InUse,
        _ => VerificationDetail.Unreadable
    };

    private static bool IsSingleName(string name) =>
        name.Length > 0
        && name is not ("." or "..")
        && !name.Contains('/', StringComparison.Ordinal)
        && !name.Contains('\\', StringComparison.Ordinal)
        && !name.Contains(':', StringComparison.Ordinal);

    private readonly record struct Finding(VerifiedItemState State, VerificationDetail Detail);

    private sealed class Tally
    {
        private readonly Dictionary<VerifiedItemKind, int[]> _counts = new()
        {
            [VerifiedItemKind.File] = new int[4],
            [VerifiedItemKind.CreatedFolder] = new int[4],
            [VerifiedItemKind.OriginalBackup] = new int[4]
        };

        private readonly List<VerificationFinding> _findings = [];

        public void Add(VerifiedItemKind item, string path, Finding finding, InstallationPathBase pathBase = InstallationPathBase.Plugins)
        {
            _counts[item][(int)finding.State]++;
            if (finding.State != VerifiedItemState.Intact)
            {
                _findings.Add(new VerificationFinding(item, path, finding.State, finding.Detail, pathBase));
            }
        }

        public InstallationVerificationReport ToReport(string version, string? packageSha256) => new(
            _findings.Count == 0 ? VerificationStatus.Intact : VerificationStatus.Damaged,
            version,
            packageSha256,
            Counts(VerifiedItemKind.File),
            Counts(VerifiedItemKind.CreatedFolder),
            Counts(VerifiedItemKind.OriginalBackup),
            _findings
                .OrderBy(finding => finding.Base)
                .ThenBy(finding => finding.Path, StringComparer.Ordinal)
                .ThenBy(finding => finding.Item)
                .ToList());

        private VerificationCounts Counts(VerifiedItemKind item)
        {
            var counts = _counts[item];
            return new VerificationCounts(
                counts[(int)VerifiedItemState.Intact],
                counts[(int)VerifiedItemState.Modified],
                counts[(int)VerifiedItemState.Missing],
                counts[(int)VerifiedItemState.Unexpected]);
        }
    }
}
