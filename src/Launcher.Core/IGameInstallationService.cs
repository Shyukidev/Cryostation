namespace Launcher.Core;

public interface IGameInstallationService
{
    GameInstallationSnapshot GetSnapshot();

    GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath);

    GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath);

    /// <summary>
    /// Registers a PS2 game by the disc image the user chose (ADR 0014): the image's folder becomes
    /// the game's root. Only for games that <see cref="EmulatedGames.UsesDiscImage"/>.
    /// </summary>
    GamePathOperationResult RegisterManualDiscImage(string gameId, string discImagePath);

    GamePathOperationResult RemoveManualRegistration(string gameId);
}
