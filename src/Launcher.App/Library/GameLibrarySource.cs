using Launcher.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Library;

/// <summary>
/// The library as the app shows it: a snapshot of the installation service, refreshed after every
/// successful registration change. Registrations may run off the UI thread (the disc image check),
/// so the snapshot reference is published and read with <see cref="Volatile"/>.
/// </summary>
public sealed class GameLibrarySource(
    IGameInstallationService installationService,
    ILogger<GameLibrarySource>? logger = null) : IGameLibrarySource
{
    private readonly ILogger<GameLibrarySource> _logger = logger ?? NullLogger<GameLibrarySource>.Instance;
    private GameInstallationSnapshot _snapshot = installationService.GetSnapshot();

    public int DiscoveryWarningCount => Volatile.Read(ref _snapshot).SteamDiscoveryWarningCount;

    public IReadOnlyList<LibraryGame> GetGames()
    {
        var installations = Volatile.Read(ref _snapshot).Installations.ToDictionary(
            installation => installation.GameId,
            StringComparer.Ordinal);

        return Array.AsReadOnly(SupportedGameCatalog.GetGames().Select(game =>
        {
            if (!installations.TryGetValue(game.Id, out var installation))
            {
                return game;
            }

            var state = installation.Origin switch
            {
                GameInstallationOrigin.Steam => GameInstallationState.SteamDetected,
                GameInstallationOrigin.Manual when installation.IsAvailable => GameInstallationState.ManualPathRegistered,
                GameInstallationOrigin.Manual => GameInstallationState.ManualPathUnavailable,
                _ => throw new InvalidOperationException($"Unsupported installation origin {installation.Origin}.")
            };

            return new LibraryGame(
                game.Id,
                game.Title,
                game.Developer,
                game.ReleaseYear,
                game.Artwork,
                state,
                installation.RootPath,
                installation.ExecutablePath,
                game.AllowsExecutableSelection,
                installation.ExecutableSource == GameExecutableSource.Detected,
                installation.DiscImagePath);
        }).ToArray());
    }

    public GamePathOperationResult RegisterManualDiscImage(string gameId, string discImagePath)
    {
        var result = installationService.RegisterManualDiscImage(gameId, discImagePath);
        if (result.Succeeded)
        {
            RefreshSnapshot();
        }

        return result;
    }

    public GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath)
    {
        var result = installationService.RegisterManualExecutable(gameId, executablePath);
        if (result.Succeeded)
        {
            RefreshSnapshot();
        }

        return result;
    }

    public GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath)
    {
        var result = installationService.RegisterManualDirectory(gameId, directoryPath);
        if (result.Succeeded)
        {
            RefreshSnapshot();
        }

        return result;
    }

    public GamePathOperationResult RemoveManualRegistration(string gameId)
    {
        var result = installationService.RemoveManualRegistration(gameId);
        if (result.Succeeded)
        {
            RefreshSnapshot();
        }

        return result;
    }

    /// <summary>
    /// Reloads the snapshot after a change that has already been saved. A failure here must not turn
    /// the saved change into a reported failure (q71 Low 2): the caller still gets the successful
    /// result and shows its installation; the previous snapshot stays until the next refresh. Only the
    /// exception type is logged. An <see cref="InvalidDataException"/> means the saved registrations
    /// themselves could not be read back, which the next start will also meet, so it is logged as
    /// critical (q75); any other failure as an error.
    /// </summary>
    private void RefreshSnapshot()
    {
        try
        {
            Volatile.Write(ref _snapshot, installationService.GetSnapshot());
        }
#pragma warning disable CA1031 // The change is saved; a failed reload is logged and the old snapshot kept.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            var level = exception is InvalidDataException ? LogLevel.Critical : LogLevel.Error;
            _logger.Log(level, "Reloading the game library after a saved change failed with {ExceptionType}", exception.GetType().FullName);
        }
    }
}
