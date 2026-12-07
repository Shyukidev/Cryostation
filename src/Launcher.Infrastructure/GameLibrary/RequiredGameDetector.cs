using System.Security;
using Launcher.Core;
using Launcher.Core.Mods;
using Launcher.Infrastructure.Logging;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.GameLibrary;

/// <summary>
/// The launcher's own answer to "is this game installed on this PC?". A library game counts as
/// present when the launcher has an available installation for it. A prerequisite game, such as
/// CloverPit, counts only when Steam reports it installed: its appmanifest exists and its install
/// folder exists. Copies that Steam does not know about are not recognised. An ID that the
/// launcher does not know, or a check that fails, is unverifiable and never present.
/// The answer shows that a game is installed, not that the user owns it, so it is a convenience
/// gate and not copy protection.
/// </summary>
/// <param name="libraryGameNames">Display names of the library games, keyed by game ID.</param>
public sealed class RequiredGameDetector(
    IGameInstallationService installations,
    ISteamInstallationDiscovery steam,
    IReadOnlyDictionary<string, string> libraryGameNames,
    ILogger<RequiredGameDetector> logger) : IRequiredGameDetector
{
    public RequiredGameStatus Check(string gameId)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        if (libraryGameNames.TryGetValue(gameId, out var libraryName))
        {
            return Detect(
                gameId,
                libraryName,
                () => installations.GetSnapshot().Installations
                    .Any(installation => installation.GameId == gameId && installation.IsAvailable));
        }

        var prerequisite = SteamPrerequisiteGames.All.FirstOrDefault(game => game.GameId == gameId);
        return prerequisite is null
            ? new RequiredGameStatus(gameId, gameId, RequiredGameState.Unverifiable)
            : Detect(gameId, prerequisite.DisplayName, () => steam.Discover().PrerequisiteGameIds.Contains(gameId));
    }

    private RequiredGameStatus Detect(string gameId, string displayName, Func<bool> isInstalled)
    {
        try
        {
            return new RequiredGameStatus(
                gameId,
                displayName,
                isInstalled() ? RequiredGameState.Present : RequiredGameState.Missing);
        }
        catch (Exception exception) when (exception is InvalidDataException or SqliteException or IOException
            or UnauthorizedAccessException or SecurityException)
        {
            logger.LogWarning(
                "Could not check whether {GameId} is installed: {Failure}",
                gameId,
                ExceptionSummary.Describe(exception));
            return new RequiredGameStatus(gameId, displayName, RequiredGameState.Unverifiable);
        }
    }
}
