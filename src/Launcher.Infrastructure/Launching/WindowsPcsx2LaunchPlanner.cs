using Launcher.Core;
using Launcher.Core.Launching;
using static Launcher.Infrastructure.Launching.LaunchingNativeMethods;

namespace Launcher.Infrastructure.Launching;

/// <summary>
/// Plans <c>pcsx2-qt.exe [-fullscreen] [-batch] -- &lt;image&gt;</c> (ADR 0014) immediately before
/// process creation.
/// <list type="bullet">
/// <item><description>The PCSX2 program is the one the user chose in the game's launch profile. It
/// must pass <see cref="Pcsx2LaunchArguments.CheckExecutablePath"/> and is then checked through open
/// handles like <c>steam.exe</c> (ADR 0012): opened without following a final reparse point, a
/// regular file on a fixed drive, exactly one hard link, named <c>pcsx2-qt.exe</c> on its final
/// path, directly in its folder's final path. Its folder is the working directory. Both stay held
/// (the program without write or delete sharing, the folder without delete sharing) until the
/// plan is disposed after the process has started.</description></item>
/// <item><description>The disc image is the one the user registered. It must pass
/// <see cref="DiscImagePathRules"/>, and is then opened with read access and read sharing only (so
/// no one can write, rename or delete it while it is held), without following a final reparse
/// point. It must be a regular, non-empty file on a fixed drive whose final path passes the rules
/// again. Hard links are allowed: the image is data. Its content is never read: no hash, header or
/// serial check. PCSX2 receives the final path and opens the file itself. The image handle is the
/// plan's retained hold (<see cref="GameLaunchPlan.TakeRetainedHold"/>): it outlives the start so the
/// image cannot be replaced before PCSX2 has opened it (q58 L1).</description></item>
/// </list>
/// The argument vector comes only from <see cref="Pcsx2LaunchArguments.Build"/>.
/// </summary>
public sealed class WindowsPcsx2LaunchPlanner : IPcsx2LaunchPlanner
{
    private readonly FixedVolumeRule _volumes;

    public WindowsPcsx2LaunchPlanner()
        : this(FixedVolumeRule.Windows)
    {
    }

    /// <param name="volumes">Decides whether an open file lies on a fixed volume (q69/q71 Low 1); tests replace its queries.</param>
    internal WindowsPcsx2LaunchPlanner(FixedVolumeRule volumes)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        _volumes = volumes;
    }

    public GameLaunchPlan Plan(GameInstallation installation, GameLaunchProfile profile)
    {
        ArgumentNullException.ThrowIfNull(installation);
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.Method != LaunchMethod.Pcsx2 ||
            !string.Equals(installation.GameId, profile.GameId, StringComparison.Ordinal) ||
            !EmulatedGames.IsMethodAllowed(profile.GameId, LaunchMethod.Pcsx2))
        {
            throw Fail(GameLaunchError.LaunchMethodNotSupported);
        }

        if (!installation.IsAvailable)
        {
            throw Fail(GameLaunchError.GameNotAvailable);
        }

        Check(GameLaunchProfileRules.Validate(profile));
        var image = installation.DiscImagePath ?? throw Fail(GameLaunchError.DiscImageNotConfigured);
        Check(DiscImagePathRules.Check(image));
        var emulator = profile.EmulatorExecutablePath ?? throw Fail(GameLaunchError.EmulatorNotConfigured);
        Check(Pcsx2LaunchArguments.CheckExecutablePath(emulator));

        var hold = new WindowsGameLaunchPlanner.HandleHold();
        var imageHold = new WindowsGameLaunchPlanner.HandleHold();
        try
        {
            var (emulatorFinalPath, folderFinalPath) = OpenEmulator(emulator, hold);
            var imageFinalPath = OpenDiscImage(image, imageHold);
            var arguments = Pcsx2LaunchArguments.Build(profile.StartFullscreen, profile.ExitWithGame, imageFinalPath);

            // The image hold is the plan's retained hold: the launcher keeps it after the start until
            // PCSX2 exits or a bounded time passes, so the file PCSX2 opens is the one checked here.
            return new GameLaunchPlan(emulator, emulatorFinalPath, arguments, folderFinalPath, hold, imageHold);
        }
        catch
        {
            imageHold.Dispose();
            hold.Dispose();
            throw;
        }
    }

    /// <summary>The program's final path and its folder's final path, both held.</summary>
    private (string Program, string Folder) OpenEmulator(string emulator, WindowsGameLaunchPlanner.HandleHold hold)
    {
        var folder = Path.GetDirectoryName(emulator) ?? throw Fail(GameLaunchError.EmulatorNotAllowed);
        string folderFinalPath;
        string programFinalPath;
        Microsoft.Win32.SafeHandles.SafeFileHandle programHandle;
        try
        {
            folderFinalPath = WindowsGameLaunchPlanner.ResolveRoot(folder);
            programFinalPath = WindowsGameLaunchPlanner.OpenExecutable(emulator, folderFinalPath, hold, requireSingleLink: true, out programHandle);
        }
        catch (GameLaunchException exception)
        {
            throw Fail(ClassifyEmulator(exception.Error));
        }

        if (!Pcsx2LaunchArguments.IsExecutableFileName(programFinalPath) ||
            !string.Equals(Path.GetDirectoryName(programFinalPath), folderFinalPath, StringComparison.OrdinalIgnoreCase))
        {
            throw Fail(GameLaunchError.EmulatorNotAllowed);
        }

        // The shared start check above asks only the drive letter's type; a volume mounted into a
        // folder of a fixed drive can still be removable or remote (q69 Low 1). The volume is read
        // from the held handle, so a remount after the open cannot change the answer (q71 Low 1).
        if (!_volumes.IsOnFixedVolume(programHandle, programFinalPath))
        {
            throw Fail(GameLaunchError.EmulatorNotAllowed);
        }

        try
        {
            return (programFinalPath, WindowsGameLaunchPlanner.OpenWorkingDirectory(folderFinalPath, folderFinalPath, hold));
        }
        catch (GameLaunchException exception)
        {
            throw Fail(ClassifyEmulator(exception.Error));
        }
    }

    /// <summary>The image's final path; the image stays held with read access and read sharing only.</summary>
    private string OpenDiscImage(string image, WindowsGameLaunchPlanner.HandleHold hold)
    {
        // Read access makes the share mode effective: while held, nobody can open the image for
        // writing or deletion. The handle is never used to read data.
        var handle = LaunchFileSystem.Open(
            image,
            GenericRead,
            FileShareRead,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            out var error);
        if (handle.IsInvalid)
        {
            throw Fail(error switch
            {
                ErrorFileNotFound or ErrorPathNotFound or ErrorNotReady or ErrorBadNetPath or ErrorBadNetName => GameLaunchError.DiscImageNotFound,
                ErrorAccessDenied => GameLaunchError.AccessDenied,
                ErrorSharingViolation or ErrorLockViolation => GameLaunchError.DiscImageInUse,
                _ => GameLaunchError.DiscImageNotAllowed
            });
        }

        hold.Add(handle);
        if (GetFileType(handle) != FileTypeDisk ||
            LaunchFileSystem.GetAttributes(handle) is not { } attributes ||
            (attributes & (FileAttributeDirectory | FileAttributeReparsePoint)) != 0 ||
            LaunchFileSystem.GetSize(handle) is not > 0)
        {
            throw Fail(GameLaunchError.DiscImageNotAllowed);
        }

        var finalPath = LaunchFileSystem.GetFinalPath(handle);
        if (finalPath is null || !LaunchPathRules.IsCanonicalLocalPath(finalPath, DiscImagePathRules.MaxPathLength, allowDriveRoot: false))
        {
            throw Fail(GameLaunchError.DiscImageNotAllowed);
        }

        Check(DiscImagePathRules.Check(finalPath));

        // Not only the drive letter: the volume the held image really lies on must be fixed itself,
        // read from the handle rather than the path (q69 Low 1, q71 Low 1).
        if (!_volumes.IsOnFixedVolume(handle, finalPath))
        {
            throw Fail(GameLaunchError.DiscImageNotAllowed);
        }

        return finalPath;
    }

    /// <summary>Maps a planner refusal of <c>pcsx2-qt.exe</c> or its folder to a PCSX2 error.</summary>
    private static GameLaunchError ClassifyEmulator(GameLaunchError error) => error switch
    {
        GameLaunchError.ExecutableNotFound or GameLaunchError.GameNotAvailable or GameLaunchError.WorkingDirectoryNotFound => GameLaunchError.EmulatorNotFound,
        GameLaunchError.ExecutableInUse => GameLaunchError.Pcsx2Busy,
        GameLaunchError.AccessDenied => GameLaunchError.AccessDenied,
        _ => GameLaunchError.EmulatorNotAllowed
    };

    private static void Check(GameLaunchError error)
    {
        if (error != GameLaunchError.None)
        {
            throw Fail(error);
        }
    }

    private static GameLaunchException Fail(GameLaunchError error) => new(error);
}
