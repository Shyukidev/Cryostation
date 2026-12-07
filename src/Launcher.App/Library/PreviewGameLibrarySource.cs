namespace Launcher.App.Library;

/// <summary>Provides the supported game list without connecting to local discovery or storage.</summary>
public sealed class PreviewGameLibrarySource : IGameLibrarySource
{
    public int DiscoveryWarningCount => 0;

    public IReadOnlyList<LibraryGame> GetGames() => SupportedGameCatalog.GetGames();

    public Launcher.Core.GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath) =>
        Launcher.Core.GamePathOperationResult.Failure(Launcher.Core.GamePathOperationError.PersistenceUnavailable);

    public Launcher.Core.GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath) =>
        Launcher.Core.GamePathOperationResult.Failure(Launcher.Core.GamePathOperationError.PersistenceUnavailable);

    public Launcher.Core.GamePathOperationResult RegisterManualDiscImage(string gameId, string discImagePath) =>
        Launcher.Core.GamePathOperationResult.Failure(Launcher.Core.GamePathOperationError.PersistenceUnavailable);

    public Launcher.Core.GamePathOperationResult RemoveManualRegistration(string gameId) =>
        Launcher.Core.GamePathOperationResult.Failure(Launcher.Core.GamePathOperationError.PersistenceUnavailable);
}
