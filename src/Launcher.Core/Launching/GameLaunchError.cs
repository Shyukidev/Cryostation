namespace Launcher.Core.Launching;

/// <summary>Launch outcomes. Presentation maps each value to user-facing text; none carries paths.</summary>
public enum GameLaunchError
{
    None = 0,
    UnknownGame,
    LaunchNotSupported,
    GameNotAvailable,
    InvalidGameFolder,
    ExecutableNotConfigured,
    InvalidExecutablePath,
    UnsupportedExecutableType,
    ExecutableNotFound,
    ExecutableNotAllowed,
    ExecutableOutsideGameRoot,
    ExecutableInUse,
    InvalidWorkingDirectory,
    WorkingDirectoryNotFound,
    WorkingDirectoryOutsideGameRoot,
    InvalidArguments,
    InvalidProfile,
    ProfileUnavailable,
    LauncherElevated,
    PrivilegeCheckFailed,
    AlreadyRunning,
    LaunchInProgress,
    ElevationRequired,
    AccessDenied,
    BlockedByPolicy,
    BadExecutableFormat,
    StartFailed,
    Cancelled,

    /// <summary>The game has no Steam app ID, so it cannot be started through Steam.</summary>
    SteamLaunchNotSupported,

    /// <summary>Steam can start only the installation it manages, not a folder registered by hand.</summary>
    SteamLaunchNeedsSteamInstallation,

    /// <summary>No valid Steam client (<c>steam.exe</c> in the Steam folder) was found.</summary>
    SteamNotFound,

    /// <summary>An argument is not allowed through Steam (ADR 0012, section 3).</summary>
    InvalidSteamArguments,

    /// <summary><c>steam.exe</c> is in use without read sharing (Steam updating itself, for example); try again.</summary>
    SteamBusy,

    /// <summary>
    /// A <c>steam.exe</c> was found but is not one the launcher starts: a link, a second hard link, not
    /// a regular file on a fixed drive, outside the Steam folder, or a Steam folder that is not a
    /// canonical local path.
    /// </summary>
    SteamClientNotAllowed,

    /// <summary>
    /// The <c>steam.exe</c> that passed the file checks could not be verified as signed by Valve
    /// (ADR 0012, O7): it has no valid Authenticode signature, the signature does not match the file,
    /// the certificate chain is not trusted, or the signer is not Valve Corp. The launch is refused.
    /// </summary>
    SteamClientNotVerified,

    /// <summary>The profile's launch method is not one the game allows (ADR 0014, <see cref="EmulatedGames"/>).</summary>
    LaunchMethodNotSupported,

    /// <summary>No PCSX2 program is chosen for the game (ADR 0014).</summary>
    EmulatorNotConfigured,

    /// <summary>The chosen PCSX2 program or its folder no longer exists.</summary>
    EmulatorNotFound,

    /// <summary>
    /// The chosen PCSX2 program is not one the launcher starts: not a canonical local path, not named
    /// <c>pcsx2-qt.exe</c>, a link, a second hard link, not a regular file on a fixed drive.
    /// </summary>
    EmulatorNotAllowed,

    /// <summary><c>pcsx2-qt.exe</c> is in use without read sharing (PCSX2 updating itself, for example); try again.</summary>
    Pcsx2Busy,

    /// <summary>The chosen PCSX2 program already runs, whatever game it runs and whoever started it (ADR 0014, O7).</summary>
    EmulatorAlreadyRunning,

    /// <summary>The PS2 game's registration has no disc image yet.</summary>
    DiscImageNotConfigured,

    /// <summary>The disc image path is not a canonical local drive path (<see cref="DiscImagePathRules"/>).</summary>
    InvalidDiscImagePath,

    /// <summary>The disc image is not a <c>.chd</c> or <c>.iso</c> file.</summary>
    UnsupportedDiscImageType,

    /// <summary>The disc image or its folder no longer exists.</summary>
    DiscImageNotFound,

    /// <summary>The disc image is a link, a directory, empty, or not a regular file on a fixed drive.</summary>
    DiscImageNotAllowed,

    /// <summary>Another program has the disc image open for writing, so it cannot be held read-only; try again.</summary>
    DiscImageInUse,

    /// <summary>
    /// Another launcher window or process is starting PCSX2 and did not finish within the wait limit
    /// (the launch lock of ADR 0014, section 7); try again.
    /// </summary>
    EmulatorLaunchInProgress
}

public static class GameLaunchErrors
{
    /// <summary>Maps a Win32 error from process creation; unknown codes become <see cref="GameLaunchError.StartFailed"/>.</summary>
    public static GameLaunchError FromNativeStartError(int nativeErrorCode) => nativeErrorCode switch
    {
        2 or 3 => GameLaunchError.ExecutableNotFound, // ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND
        5 => GameLaunchError.AccessDenied, // ERROR_ACCESS_DENIED
        32 or 33 => GameLaunchError.ExecutableInUse, // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
        11 or 191 or 193 or 216 => GameLaunchError.BadExecutableFormat, // ERROR_BAD_FORMAT, ERROR_INVALID_EXE_SIGNATURE, ERROR_BAD_EXE_FORMAT, ERROR_EXE_MACHINE_TYPE_MISMATCH
        225 or 226 or 1260 => GameLaunchError.BlockedByPolicy, // ERROR_VIRUS_INFECTED, ERROR_VIRUS_DELETED, ERROR_ACCESS_DISABLED_BY_POLICY
        267 => GameLaunchError.WorkingDirectoryNotFound, // ERROR_DIRECTORY
        740 => GameLaunchError.ElevationRequired, // ERROR_ELEVATION_REQUIRED
        _ => GameLaunchError.StartFailed
    };
}

/// <summary>A launch rejection. The message names only the error category, never a path or argument.</summary>
public sealed class GameLaunchException : Exception
{
    public GameLaunchException(GameLaunchError error)
        : base($"The game launch was rejected: {error}.")
    {
        if (error == GameLaunchError.None)
        {
            throw new ArgumentOutOfRangeException(nameof(error));
        }

        Error = error;
    }

    public GameLaunchError Error { get; }
}

public sealed record GameLaunchResult(GameLaunchError Error)
{
    public static GameLaunchResult Success { get; } = new(GameLaunchError.None);

    public bool Started => Error == GameLaunchError.None;
}
