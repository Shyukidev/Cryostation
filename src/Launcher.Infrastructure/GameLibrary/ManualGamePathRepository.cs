namespace Launcher.Infrastructure.GameLibrary;

public interface IManualGamePathRepository
{
    IReadOnlyList<ManualGamePath> GetAll();

    /// <summary>A PS2 game stores its disc image (ADR 0014); a game never stores both an executable and an image.</summary>
    void Save(string gameId, string rootPath, string? executablePath, string? discImagePath = null);

    bool Remove(string gameId);
}

public sealed record ManualGamePath(string GameId, string RootPath, string? ExecutablePath, string? DiscImagePath = null);
