using Launcher.Core;
using Launcher.Core.Installations;
using Launcher.Installers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Installations;

/// <summary>
/// Verifies an installed mod or the Cryostation-managed loader against the ownership records.
/// It reads the registered game folder and the records and changes neither. Unlike the install
/// and uninstall services it never asks the workspace provider for a workspace, because that
/// creates one; the workspace of the retained originals is only located and opened. The local
/// log receives the game ID, the mod ID, the status and the counts, never a path.
/// </summary>
public sealed class BepInExVerificationService(
    Func<IInstallationStore> storeFactory,
    Func<IBepInExLoaderStore> loaderStoreFactory,
    IInstallationFileSystem fileSystem,
    IGameInstallationService gameInstallations,
    Func<string, string> locateWorkspace,
    ILogger<BepInExVerificationService> logger) : IInstallationVerificationService
{
    private const string LoaderSubject = "loader";

    public bool SupportsGame(string gameId) =>
        string.Equals(gameId, "inscryption", StringComparison.Ordinal)
        || string.Equals(gameId, "skul", StringComparison.Ordinal);

    public Task<InstallationVerificationReport> VerifyModAsync(
        ModVerificationCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return VerifyAsync(
            command.GameId,
            command.GameRootPath,
            command.ModId,
            (verifier, rootPath) => verifier.VerifyMod(command.GameId, rootPath, command.ModId, cancellationToken),
            cancellationToken);
    }

    public Task<InstallationVerificationReport> VerifyLoaderAsync(
        string gameId,
        string gameRootPath,
        CancellationToken cancellationToken) =>
        VerifyAsync(
            gameId,
            gameRootPath,
            LoaderSubject,
            (verifier, rootPath) => verifier.VerifyLoader(gameId, rootPath, locateWorkspace(rootPath), cancellationToken),
            cancellationToken);

    private async Task<InstallationVerificationReport> VerifyAsync(
        string gameId,
        string gameRootPath,
        string subject,
        Func<BepInExInstallationVerifier, string, InstallationVerificationReport> verify,
        CancellationToken cancellationToken)
    {
        InstallationVerificationReport report;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!SupportsGame(gameId) || string.IsNullOrWhiteSpace(gameRootPath) || FindRegisteredRoot(gameId, gameRootPath) is not { } rootPath)
            {
                report = InstallationVerificationReport.WithoutComparison(VerificationStatus.TargetRejected);
            }
            else
            {
                var verifier = new BepInExInstallationVerifier(fileSystem, storeFactory(), loaderStoreFactory());
                report = await Task.Run(() => verify(verifier, rootPath), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            report = InstallationVerificationReport.WithoutComparison(VerificationStatus.Cancelled);
        }
        catch (InstallationTargetBusyException)
        {
            report = InstallationVerificationReport.WithoutComparison(VerificationStatus.Busy);
        }
        catch (Exception exception) when (IsStorageOrPathFailure(exception))
        {
            logger.LogError(
                "Verifying {Subject} for {GameId} failed with {ExceptionType}",
                subject,
                gameId,
                exception.GetType().FullName);
            report = InstallationVerificationReport.WithoutComparison(VerificationStatus.Unavailable);
        }

        Log(gameId, subject, report);
        return report;
    }

    /// <summary>
    /// The registered folder of the game, when the supplied folder is that folder by file
    /// identity. A folder that is a link, or another folder than the registered one, is refused.
    /// </summary>
    private string? FindRegisteredRoot(string gameId, string gameRootPath)
    {
        var target = gameInstallations.GetSnapshot().Installations.FirstOrDefault(
            installation => installation.GameId == gameId && installation.IsAvailable);
        if (target is null)
        {
            return null;
        }

        try
        {
            using var suppliedRoot = fileSystem.OpenRoot(gameRootPath);
            using var registeredRoot = fileSystem.OpenRoot(target.RootPath);
            return suppliedRoot.Id == registeredRoot.Id ? target.RootPath : null;
        }
        catch (InstallationFileSystemException exception) when (exception.Kind is
            FileSystemErrorKind.ReparsePoint or FileSystemErrorKind.NotFound or FileSystemErrorKind.WrongKind
            or FileSystemErrorKind.UnsupportedLocation or FileSystemErrorKind.InvalidName)
        {
            return null;
        }
    }

    private void Log(string gameId, string subject, InstallationVerificationReport report) =>
        logger.LogInformation(
            "Verified {Subject} for {GameId}: {Status}; files {FilesIntact} intact, {FilesModified} modified, "
            + "{FilesMissing} missing, {FilesUnexpected} unexpected; folders {FoldersIntact} intact, {FoldersMissing} missing, "
            + "{FoldersUnexpected} unexpected; saved originals {BackupsIntact} intact, {BackupsNotIntact} not intact",
            subject,
            gameId,
            report.Status,
            report.Files.Intact,
            report.Files.Modified,
            report.Files.Missing,
            report.Files.Unexpected,
            report.Folders.Intact,
            report.Folders.Missing,
            report.Folders.Unexpected,
            report.OriginalBackups.Intact,
            report.OriginalBackups.NotIntact);

    private static bool IsStorageOrPathFailure(Exception exception) =>
        exception is InstallationFileSystemException or InstallationStoreMissingException or SqliteException
            or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or InvalidOperationException or FormatException;
}
