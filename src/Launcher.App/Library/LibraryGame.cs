using Launcher.App.Artwork;

namespace Launcher.App.Library;

/// <summary>What the launcher knows about a game's installation on this PC.</summary>
public enum GameInstallationState
{
    NotDetected,
    SteamDetected,
    ManualPathRegistered,
    ManualPathUnavailable
}

/// <summary>A game the launcher manages mods for.</summary>
public sealed record LibraryGame
{
    public LibraryGame(
        string id,
        string title,
        string developer,
        int releaseYear,
        ArtworkDescriptor artwork,
        GameInstallationState installation,
        string? installationPath = null,
        string? executablePath = null,
        bool allowsExecutableSelection = false,
        bool executableDetected = false,
        string? discImagePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(developer);
        ArgumentNullException.ThrowIfNull(artwork);
        Id = id;
        Title = title;
        Developer = developer;
        ReleaseYear = releaseYear;
        Artwork = artwork;
        Installation = installation;
        InstallationPath = installationPath;
        ExecutablePath = executablePath;
        AllowsExecutableSelection = allowsExecutableSelection;
        ExecutableDetected = executablePath is not null && executableDetected;
        UsesDiscImage = Launcher.Core.EmulatedGames.UsesDiscImage(id);
        if (discImagePath is not null && !UsesDiscImage)
        {
            throw new ArgumentException("Only a PS2 game is registered by a disc image.", nameof(discImagePath));
        }

        DiscImagePath = discImagePath;
    }

    public string Id { get; }
    public string Title { get; }
    public string Developer { get; }
    public int ReleaseYear { get; }
    public ArtworkDescriptor Artwork { get; }
    public GameInstallationState Installation { get; }
    public string? InstallationPath { get; }
    public string? ExecutablePath { get; }
    public bool AllowsExecutableSelection { get; }

    /// <summary>True when the launcher found the executable itself rather than the user selecting it.</summary>
    public bool ExecutableDetected { get; }

    /// <summary>True for a PS2 game: registered by its disc image and started in PCSX2 (ADR 0014).</summary>
    public bool UsesDiscImage { get; }

    /// <summary>The disc image the user chose for a PS2 game; null otherwise or before one is chosen.</summary>
    public string? DiscImagePath { get; }
}

/// <summary>Supplies the games shown in the library.</summary>
public interface IGameLibrarySource
{
    int DiscoveryWarningCount { get; }

    IReadOnlyList<LibraryGame> GetGames();

    Launcher.Core.GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath);

    Launcher.Core.GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath);

    /// <summary>
    /// Registers a PS2 game by the disc image the user chose (ADR 0014). A source that cannot
    /// register images refuses it as not supported.
    /// </summary>
    Launcher.Core.GamePathOperationResult RegisterManualDiscImage(string gameId, string discImagePath) =>
        Launcher.Core.GamePathOperationResult.Failure(Launcher.Core.GamePathOperationError.DiscImageNotSupported);

    Launcher.Core.GamePathOperationResult RemoveManualRegistration(string gameId);
}
