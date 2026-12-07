namespace Launcher.Core;

public enum GameInstallationOrigin
{
    Steam,
    Manual
}

/// <summary>Where a game's executable path came from.</summary>
public enum GameExecutableSource
{
    /// <summary>No executable is known.</summary>
    None,

    /// <summary>The user selected the executable.</summary>
    UserSelected,

    /// <summary>The launcher found the game's usual executable in its folder.</summary>
    Detected
}

public sealed record GameInstallation
{
    /// <param name="executableSource">
    /// How <paramref name="executablePath"/> was obtained; a path without a stated source counts
    /// as user selected.
    /// </param>
    /// <param name="discImagePath">
    /// The disc image the user chose for a PS2 game (ADR 0014); null for a PC game. A game has
    /// either an executable or a disc image, never both.
    /// </param>
    public GameInstallation(
        string gameId,
        string rootPath,
        GameInstallationOrigin origin,
        bool isAvailable,
        string? executablePath = null,
        GameExecutableSource? executableSource = null,
        string? discImagePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        if (!Path.IsPathFullyQualified(rootPath))
        {
            throw new ArgumentException("The installation root must be an absolute path.", nameof(rootPath));
        }

        if (executablePath is not null && !Path.IsPathFullyQualified(executablePath))
        {
            throw new ArgumentException("The executable path must be absolute.", nameof(executablePath));
        }

        if (executablePath is null && executableSource is GameExecutableSource.UserSelected or GameExecutableSource.Detected)
        {
            throw new ArgumentException("An executable source needs an executable path.", nameof(executableSource));
        }

        if (discImagePath is not null && !Path.IsPathFullyQualified(discImagePath))
        {
            throw new ArgumentException("The disc image path must be absolute.", nameof(discImagePath));
        }

        if (discImagePath is not null && executablePath is not null)
        {
            throw new ArgumentException("A game has either an executable or a disc image.", nameof(discImagePath));
        }

        GameId = gameId;
        RootPath = rootPath;
        Origin = origin;
        IsAvailable = isAvailable;
        ExecutablePath = executablePath;
        ExecutableSource = ResolveSource(executablePath, executableSource);
        DiscImagePath = discImagePath;
    }

    public string GameId { get; }
    public string RootPath { get; }
    public GameInstallationOrigin Origin { get; }
    public bool IsAvailable { get; }
    public string? ExecutablePath { get; }
    public GameExecutableSource ExecutableSource { get; }

    /// <summary>The user's chosen disc image of a PS2 game; its folder is <see cref="RootPath"/>.</summary>
    public string? DiscImagePath { get; }

    private static GameExecutableSource ResolveSource(string? executablePath, GameExecutableSource? requested)
    {
        if (executablePath is null)
        {
            return GameExecutableSource.None;
        }

        return requested is GameExecutableSource.Detected
            ? GameExecutableSource.Detected
            : GameExecutableSource.UserSelected;
    }
}

public sealed record GameInstallationSnapshot(
    IReadOnlyList<GameInstallation> Installations,
    int SteamDiscoveryWarningCount);

public enum GamePathOperationError
{
    None,
    UnknownGame,
    EmptyPath,
    InvalidPath,
    DirectoryNotFound,
    InvalidExecutable,
    ExecutableNotFound,
    ExecutableNotSupported,
    PersistenceUnavailable,
    NoManualRegistration,

    /// <summary>The game is not registered by a disc image (only PS2 games are, ADR 0014).</summary>
    DiscImageNotSupported,

    /// <summary>The chosen file is not a canonical local <c>.chd</c> or <c>.iso</c> path.</summary>
    InvalidDiscImage,

    /// <summary>The chosen disc image does not exist or is not a regular, non-empty file.</summary>
    DiscImageNotFound,

    /// <summary>
    /// The chosen disc image is on a network, removable or optical drive. PCSX2 is started only with
    /// an image on a fixed drive (ADR 0014, section 3), so it is refused at registration too.
    /// </summary>
    DiscImageNotOnFixedDrive,

    /// <summary>
    /// The chosen disc image lies directly in a drive root. The image's folder becomes the game's
    /// root, and a drive root is never a game's root (q64 N1).
    /// </summary>
    DiscImageInDriveRoot
}

public sealed record GamePathOperationResult(
    bool Succeeded,
    GameInstallation? Installation,
    GamePathOperationError Error)
{
    public static GamePathOperationResult Success(GameInstallation? installation) =>
        new(true, installation, GamePathOperationError.None);

    public static GamePathOperationResult Failure(GamePathOperationError error) =>
        new(false, null, error);
}
