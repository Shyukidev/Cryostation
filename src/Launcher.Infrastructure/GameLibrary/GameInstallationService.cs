using System.Security;
using Launcher.Core;
using Launcher.Core.Launching;
using Launcher.Infrastructure.Logging;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.GameLibrary;

public sealed class GameInstallationService(
    IManualGamePathRepository pathRepository,
    ISteamInstallationDiscovery steamDiscovery,
    GamePathValidator pathValidator,
    ILogger<GameInstallationService> logger) : IGameInstallationService
{
    public GameInstallationSnapshot GetSnapshot()
    {
        var steam = steamDiscovery.Discover();
        var installations = steam.Installations
            .Select(WithDefaultExecutable)
            .ToDictionary(installation => installation.GameId, StringComparer.Ordinal);

        foreach (var registration in pathRepository.GetAll())
        {
            if (!GamePathValidator.KnownGameIds.Contains(registration.GameId)
                || !Path.IsPathFullyQualified(registration.RootPath))
            {
                throw new InvalidDataException("A saved game directory registration is invalid.");
            }

            // A stored disc image is untrusted: only a PS2 game has one, never with an executable,
            // and it must pass the lexical rules. The PCSX2 planner checks the file before every start.
            // A PS2 game never has an executable, with or without an image (q58 I3). The image's
            // folder, the registration's root, is never a drive root (q64 N1).
            var discImagePath = registration.DiscImagePath;
            if ((EmulatedGames.UsesDiscImage(registration.GameId) && registration.ExecutablePath is not null)
                || (discImagePath is not null
                    && (!EmulatedGames.UsesDiscImage(registration.GameId)
                        || DiscImagePathRules.Check(discImagePath) != GameLaunchError.None
                        || GamePathValidator.IsInDriveRoot(discImagePath))))
            {
                throw new InvalidDataException("A saved game directory registration is invalid.");
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(registration.RootPath);
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or SecurityException)
            {
                throw new InvalidDataException("A saved game directory registration is invalid.", exception);
            }

            // The root of an image registration is the image's folder, as the registration stored it;
            // a row pairing an image with another folder is not one the launcher wrote (q58 I4).
            if (discImagePath is not null
                && !string.Equals(Path.GetDirectoryName(discImagePath), fullPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("A saved game directory registration is invalid.");
            }

            installations[registration.GameId] = WithDefaultExecutable(new GameInstallation(
                registration.GameId,
                fullPath,
                GameInstallationOrigin.Manual,
                IsRegistrationAvailable(registration, fullPath),
                registration.ExecutablePath,
                discImagePath: discImagePath));
        }

        return new GameInstallationSnapshot(installations.Values.ToArray(), steam.WarningCount);
    }

    /// <summary>
    /// Whether the registered folder (and executable or image) exists. An image registration whose
    /// drive is not a fixed drive is unavailable without touching the path, so a network or removable
    /// drive is not accessed on every snapshot (q58 I1); the PCSX2 planner refuses it anyway.
    /// </summary>
    private bool IsRegistrationAvailable(ManualGamePath registration, string fullPath)
    {
        if (registration.DiscImagePath is { } discImagePath)
        {
            return pathValidator.IsOnFixedDrive(discImagePath)
                && Directory.Exists(fullPath)
                && File.Exists(discImagePath);
        }

        return Directory.Exists(fullPath)
            && (registration.ExecutablePath is null || File.Exists(registration.ExecutablePath));
    }

    public GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath)
    {
        var validation = pathValidator.ValidateDirectory(directoryPath, gameId);
        if (!validation.Succeeded || validation.Installation is null)
        {
            return validation;
        }

        try
        {
            pathRepository.Save(gameId, validation.Installation.RootPath, validation.Installation.ExecutablePath);
            return GamePathOperationResult.Success(WithDefaultExecutable(validation.Installation));
        }
        catch (SqliteException exception)
        {
            logger.LogError("Could not save a game directory registration for {GameId}: {Error}", gameId, ExceptionSummary.Describe(exception));
            return GamePathOperationResult.Failure(GamePathOperationError.PersistenceUnavailable);
        }
    }

    public GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath)
    {
        var validation = pathValidator.ValidateExecutable(executablePath, gameId);
        if (!validation.Succeeded || validation.Installation is null)
        {
            return validation;
        }

        try
        {
            pathRepository.Save(gameId, validation.Installation.RootPath, validation.Installation.ExecutablePath);
            return validation;
        }
        catch (SqliteException exception)
        {
            logger.LogError("Could not save an executable registration for {GameId}: {Error}", gameId, ExceptionSummary.Describe(exception));
            return GamePathOperationResult.Failure(GamePathOperationError.PersistenceUnavailable);
        }
    }

    public GamePathOperationResult RegisterManualDiscImage(string gameId, string discImagePath)
    {
        var validation = pathValidator.ValidateDiscImage(discImagePath, gameId);
        if (!validation.Succeeded || validation.Installation is null)
        {
            return validation;
        }

        try
        {
            // Replaces any earlier registration, including a folder-only one (ADR 0014, O4).
            pathRepository.Save(gameId, validation.Installation.RootPath, executablePath: null, validation.Installation.DiscImagePath);
            return validation;
        }
        catch (SqliteException exception)
        {
            logger.LogError("Could not save a disc image registration for {GameId}: {Error}", gameId, ExceptionSummary.Describe(exception));
            return GamePathOperationResult.Failure(GamePathOperationError.PersistenceUnavailable);
        }
    }

    public GamePathOperationResult RemoveManualRegistration(string gameId)
    {
        if (!GamePathValidator.KnownGameIds.Contains(gameId))
        {
            return GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);
        }

        try
        {
            if (!pathRepository.Remove(gameId))
            {
                return GamePathOperationResult.Failure(GamePathOperationError.NoManualRegistration);
            }
        }
        catch (SqliteException exception)
        {
            logger.LogError("Could not remove a game directory registration for {GameId}: {Error}", gameId, ExceptionSummary.Describe(exception));
            return GamePathOperationResult.Failure(GamePathOperationError.PersistenceUnavailable);
        }

        var fallback = steamDiscovery.Discover().Installations
            .FirstOrDefault(installation => installation.GameId == gameId);
        return GamePathOperationResult.Success(fallback is null ? null : WithDefaultExecutable(fallback));
    }

    /// <summary>
    /// Fills in the game's usual executable when no executable was selected and that file is
    /// present as a regular, non-link file in the game folder. This only informs the UI and the
    /// launch service; the launch planner re-validates the file immediately before every launch.
    /// </summary>
    private static GameInstallation WithDefaultExecutable(GameInstallation installation)
    {
        if (installation.ExecutablePath is not null || !installation.IsAvailable)
        {
            return installation;
        }

        var fileName = GameExecutableDefaults.GetFileName(installation.GameId);
        if (fileName is null)
        {
            return installation;
        }

        var candidate = Path.Combine(installation.RootPath, fileName);
        return IsRegularFile(candidate)
            ? new GameInstallation(
                installation.GameId,
                installation.RootPath,
                installation.Origin,
                installation.IsAvailable,
                candidate,
                GameExecutableSource.Detected)
            : installation;
    }

    private static bool IsRegularFile(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
