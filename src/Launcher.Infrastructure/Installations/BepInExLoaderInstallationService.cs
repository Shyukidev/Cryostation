using Launcher.Core;
using Launcher.Core.Installations;
using Launcher.Installers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Installations;

public sealed class BepInExLoaderInstallationService(
    Func<IInstallationStore> storeFactory,
    Func<IBepInExLoaderStore> loaderStoreFactory,
    IInstallationFileSystem fileSystem,
    IInstallationWorkspaceProvider workspaceProvider,
    IGameInstallationService gameInstallations,
    IBepInExLoaderPackageSource packageSource,
    ILogger<BepInExLoaderInstallationService> logger) : IBepInExLoaderService
{
    public event EventHandler? StateChanged;

    public bool SupportsGame(string gameId) =>
        string.Equals(gameId, "inscryption", StringComparison.Ordinal)
        || string.Equals(gameId, "skul", StringComparison.Ordinal);

    public async Task<BepInExLoaderStatus> GetStatusAsync(
        string gameId,
        string gameRootPath,
        CancellationToken cancellationToken)
    {
        if (!SupportsGame(gameId))
        {
            return new BepInExLoaderStatus(BepInExLoaderState.UnsupportedGame);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = ValidateTarget(gameId, gameRootPath);
            var architecture = BepInExLoaderRelease.ArchitectureForGame(gameId);
            var workspace = workspaceProvider.GetWorkspaceDirectory(target.RootPath);
            var store = storeFactory();
            var loaderStore = loaderStoreFactory();
            return await Task.Run(
                () => new BepInExLoaderInstaller(fileSystem, store, loaderStore, workspace, architecture)
                    .GetStatus(gameId, target.RootPath),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new BepInExLoaderStatus(BepInExLoaderState.Unavailable);
        }
        catch (Exception exception) when (IsStorageOrPathFailure(exception))
        {
            LogFailure(exception);
            return new BepInExLoaderStatus(BepInExLoaderState.Unavailable);
        }
    }

    public async Task<InstallationResult> InstallAsync(
        string gameId,
        string gameRootPath,
        CancellationToken cancellationToken)
    {
        if (!SupportsGame(gameId))
        {
            return Rejected("The BepInEx 5 loader is not supported for this game.");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = ValidateTarget(gameId, gameRootPath);
            var architecture = BepInExLoaderRelease.ArchitectureForGame(gameId);
            var workspace = workspaceProvider.GetWorkspaceDirectory(target.RootPath);
            var store = storeFactory();
            var loaderStore = loaderStoreFactory();
            var installer = new BepInExLoaderInstaller(fileSystem, store, loaderStore, workspace, architecture);
            var status = await Task.Run(
                () => installer.GetStatus(gameId, target.RootPath),
                cancellationToken).ConfigureAwait(false);
            if (status.State == BepInExLoaderState.InstalledExternally)
            {
                return new InstallationResult(
                    InstallationOutcome.Succeeded,
                    "BepInEx 5 is already present and will be used as-is.",
                    InstallationTransactionKind.Install);
            }

            if (status.State == BepInExLoaderState.InstalledByCryostation)
            {
                return new InstallationResult(
                    InstallationOutcome.Succeeded,
                    "The Cryostation-managed BepInEx loader is already installed.",
                    InstallationTransactionKind.Install);
            }

            if (status.State != BepInExLoaderState.NotInstalled)
            {
                return Rejected(StatusFailureMessage(status.State));
            }

            var download = await packageSource.DownloadAsync(architecture, cancellationToken).ConfigureAwait(false);
            if (!download.Succeeded)
            {
                logger.LogWarning("Pinned BepInEx package download failed with {TransferFailure}", download.Failure);
                return Rejected("The pinned BepInEx package could not be downloaded.");
            }

            target = ValidateTarget(gameId, target.RootPath);
            var package = download.Package
                ?? throw new InvalidOperationException("The successful package transfer did not return a body.");
            var result = await Task.Run(
                () => installer.Install(gameId, target.RootPath, package, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            if (result.Succeeded)
            {
                StateChanged?.Invoke(this, EventArgs.Empty);
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new InstallationResult(InstallationOutcome.Cancelled, "The operation was cancelled before it changed the game.");
        }
        catch (InstallationStoreMissingException)
        {
            return Rejected("Installation records are missing; refusing to change the game.");
        }
        catch (Exception exception) when (IsStorageOrPathFailure(exception))
        {
            LogFailure(exception);
            return Rejected(InstallationWorkspaceMessages.DescribeForeignOwner(exception)
                ?? "The installation location or records could not be accessed safely; no game files were changed.");
        }
    }

    public async Task<InstallationResult> UninstallAsync(
        string gameId,
        string gameRootPath,
        CancellationToken cancellationToken)
    {
        if (!SupportsGame(gameId))
        {
            return Rejected("The BepInEx 5 loader is not supported for this game.");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = ValidateTarget(gameId, gameRootPath);
            var workspace = workspaceProvider.GetWorkspaceDirectory(target.RootPath);
            var store = storeFactory();
            var loaderStore = loaderStoreFactory();
            var installer = new BepInExLoaderInstaller(
                fileSystem,
                store,
                loaderStore,
                workspace,
                BepInExLoaderRelease.ArchitectureForGame(gameId));
            var result = await Task.Run(
                () => installer.Uninstall(gameId, target.RootPath, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            if (result.Succeeded)
            {
                StateChanged?.Invoke(this, EventArgs.Empty);
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new InstallationResult(InstallationOutcome.Cancelled, "The operation was cancelled before it changed the game.");
        }
        catch (InstallationStoreMissingException)
        {
            return Rejected("Installation records are missing; refusing to change the game.");
        }
        catch (Exception exception) when (IsStorageOrPathFailure(exception))
        {
            LogFailure(exception);
            return Rejected(InstallationWorkspaceMessages.DescribeForeignOwner(exception)
                ?? "The installation location or records could not be accessed safely; no game files were changed.");
        }
    }

    private GameInstallation ValidateTarget(string gameId, string gameRootPath)
    {
        if (!SupportsGame(gameId))
        {
            throw new RequestRejectedException("The selected game is not supported by the BepInEx 5 loader.");
        }

        var target = gameInstallations.GetSnapshot().Installations.FirstOrDefault(
            installation => installation.GameId == gameId && installation.IsAvailable);
        if (target is null)
        {
            throw new RequestRejectedException("The selected game installation is not available.");
        }

        using var suppliedRoot = fileSystem.OpenRoot(gameRootPath);
        using var registeredRoot = fileSystem.OpenRoot(target.RootPath);
        if (suppliedRoot.Id != registeredRoot.Id)
        {
            throw new RequestRejectedException("The selected game installation changed; nothing was changed.");
        }

        return target;
    }

    private void LogFailure(Exception exception) =>
        logger.LogError("Loader installation operation failed with {ExceptionType}", exception.GetType().FullName);

    private static bool IsStorageOrPathFailure(Exception exception) =>
        exception is InstallationFileSystemException or SqliteException or IOException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or InvalidOperationException or RequestRejectedException;

    private static string StatusFailureMessage(BepInExLoaderState state) => state switch
    {
        BepInExLoaderState.UnsupportedGame => "The BepInEx 5 loader is not supported for this game.",
        BepInExLoaderState.Incompatible => "This game or existing loader is not compatible with BepInEx 5.",
        BepInExLoaderState.InstalledByCryostationIncompatible =>
            "The Cryostation-managed loader uses a different pinned architecture; uninstall it before installing the matching release.",
        BepInExLoaderState.Modified => "The Cryostation-managed loader files have changed; repair is not available.",
        BepInExLoaderState.RecoveryRequired => "An interrupted installation needs recovery before loader changes can continue.",
        _ => "The loader status is unavailable; no game files were changed."
    };

    private static InstallationResult Rejected(string message) =>
        new(InstallationOutcome.Rejected, message);

    private sealed class RequestRejectedException(string message) : Exception(message);
}
