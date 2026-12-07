using Launcher.Core;
using Launcher.Core.Launching;
using Microsoft.Win32.SafeHandles;
using static Launcher.Infrastructure.Launching.LaunchingNativeMethods;

namespace Launcher.Infrastructure.Launching;

/// <summary>
/// Validates a launch immediately before process creation. Lexical rules reject device, UNC,
/// stream, and non-canonical paths; the executable and working directory are then opened and
/// their final paths, resolved through the open handles, must lie inside the game folder's
/// final path. The executable must be a regular local <c>.exe</c> file on a fixed drive, not a
/// link. The plan keeps the executable and working directory open without sharing write or
/// delete access, so they cannot be replaced, renamed, or written until the plan is disposed.
/// </summary>
public sealed class WindowsGameLaunchPlanner : IGameLaunchPlanner
{
    private const uint ShareAll = FileShareRead | FileShareWrite | FileShareDelete;

    public GameLaunchPlan Plan(GameInstallation installation, GameLaunchProfile profile)
    {
        ArgumentNullException.ThrowIfNull(installation);
        ArgumentNullException.ThrowIfNull(profile);
        if (!installation.IsAvailable)
        {
            throw Fail(GameLaunchError.GameNotAvailable);
        }

        var executable = installation.ExecutablePath ?? throw Fail(GameLaunchError.ExecutableNotConfigured);
        Check(LaunchPathRules.CheckExecutablePath(executable));
        if (!GameLaunchProfileRules.AreValidArguments(profile.Arguments))
        {
            throw Fail(GameLaunchError.InvalidArguments);
        }

        var root = installation.RootPath.Length > 3 ? installation.RootPath.TrimEnd('\\') : installation.RootPath;
        if (!LaunchPathRules.IsCanonicalLocalPath(root, LaunchPathRules.MaxExecutablePathLength, allowDriveRoot: false))
        {
            throw Fail(GameLaunchError.InvalidGameFolder);
        }

        if (!IsStrictlyWithin(root, executable))
        {
            throw Fail(GameLaunchError.ExecutableOutsideGameRoot);
        }

        var workingDirectory = profile.WorkingDirectory ?? Path.GetDirectoryName(executable)!;
        Check(LaunchPathRules.CheckWorkingDirectory(workingDirectory));
        if (!LaunchPathRules.IsSameOrWithin(root, workingDirectory))
        {
            throw Fail(GameLaunchError.WorkingDirectoryOutsideGameRoot);
        }

        var rootFinalPath = ResolveRoot(root);
        var hold = new HandleHold();
        try
        {
            var executableFinalPath = OpenExecutable(executable, rootFinalPath, hold);
            var workingDirectoryFinalPath = OpenWorkingDirectory(workingDirectory, rootFinalPath, hold);
            return new GameLaunchPlan(executable, executableFinalPath, profile.Arguments, workingDirectoryFinalPath, hold);
        }
        catch
        {
            hold.Dispose();
            throw;
        }
    }

    internal static string ResolveRoot(string root)
    {
        using var handle = LaunchFileSystem.Open(root, FileReadAttributes, ShareAll, FileFlagBackupSemantics, out var error);
        if (handle.IsInvalid)
        {
            throw Fail(error switch
            {
                ErrorFileNotFound or ErrorPathNotFound or ErrorNotReady or ErrorBadNetPath or ErrorBadNetName => GameLaunchError.GameNotAvailable,
                ErrorAccessDenied => GameLaunchError.AccessDenied,
                _ => GameLaunchError.InvalidGameFolder
            });
        }

        var finalPath = LaunchFileSystem.GetAttributes(handle) is { } attributes && (attributes & FileAttributeDirectory) != 0
            ? LaunchFileSystem.GetFinalPath(handle)
            : null;

        // A game folder that resolves to a drive root would admit every file on the drive.
        return LaunchPathRules.IsCanonicalLocalPath(finalPath, LaunchPathRules.MaxExecutablePathLength, allowDriveRoot: false)
            ? finalPath
            : throw Fail(GameLaunchError.InvalidGameFolder);
    }

    /// <param name="requireSingleLink">
    /// True for the Steam client (ADR 0012): a file with a second hard link is refused. Game
    /// executables keep ADR 0007's rule, which allows hard links into the game folder, because a
    /// hard link there is no way out of the folder and some tools create them.
    /// </param>
    internal static string OpenExecutable(string executable, string rootFinalPath, HandleHold hold, bool requireSingleLink = false) =>
        OpenExecutable(executable, rootFinalPath, hold, requireSingleLink, out _);

    /// <param name="handle">The held handle of the executable (owned by <paramref name="hold"/>), for further checks on the open file.</param>
    internal static string OpenExecutable(string executable, string rootFinalPath, HandleHold hold, bool requireSingleLink, out SafeFileHandle handle)
    {
        // The last component is opened itself rather than followed, so a link is detected and refused.
        handle = LaunchFileSystem.Open(
            executable,
            GenericRead,
            FileShareRead,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            out var error);
        if (handle.IsInvalid)
        {
            throw Fail(error switch
            {
                ErrorFileNotFound or ErrorPathNotFound or ErrorNotReady or ErrorBadNetPath or ErrorBadNetName => GameLaunchError.ExecutableNotFound,
                ErrorAccessDenied => GameLaunchError.AccessDenied,
                ErrorSharingViolation or ErrorLockViolation => GameLaunchError.ExecutableInUse,
                _ => GameLaunchError.ExecutableNotAllowed
            });
        }

        hold.Add(handle);
        if (GetFileType(handle) != FileTypeDisk ||
            LaunchFileSystem.GetAttributes(handle) is not { } attributes ||
            (attributes & (FileAttributeDirectory | FileAttributeReparsePoint)) != 0)
        {
            throw Fail(GameLaunchError.ExecutableNotAllowed);
        }

        if (requireSingleLink && LaunchFileSystem.GetLinkCount(handle) != 1)
        {
            throw Fail(GameLaunchError.ExecutableNotAllowed);
        }

        var finalPath = LaunchFileSystem.GetFinalPath(handle);
        if (!LaunchPathRules.IsCanonicalLocalPath(finalPath, LaunchPathRules.MaxExecutablePathLength, allowDriveRoot: false))
        {
            throw Fail(GameLaunchError.ExecutableNotAllowed);
        }

        if (!IsStrictlyWithin(rootFinalPath, finalPath))
        {
            throw Fail(GameLaunchError.ExecutableOutsideGameRoot);
        }

        if (!LaunchPathRules.HasExecutableExtension(finalPath))
        {
            throw Fail(GameLaunchError.UnsupportedExecutableType);
        }

        if (GetDriveType(finalPath[..3]) != DriveFixed)
        {
            throw Fail(GameLaunchError.ExecutableNotAllowed);
        }

        return finalPath;
    }

    internal static string OpenWorkingDirectory(string workingDirectory, string rootFinalPath, HandleHold hold)
    {
        // Read access makes the share mode effective, which prevents renaming or deleting the folder.
        var handle = LaunchFileSystem.Open(
            workingDirectory,
            GenericRead,
            FileShareRead | FileShareWrite,
            FileFlagBackupSemantics,
            out var error);
        if (handle.IsInvalid)
        {
            throw Fail(error switch
            {
                ErrorAccessDenied => GameLaunchError.AccessDenied,
                ErrorSharingViolation or ErrorLockViolation => GameLaunchError.InvalidWorkingDirectory,
                _ => GameLaunchError.WorkingDirectoryNotFound
            });
        }

        hold.Add(handle);
        if (LaunchFileSystem.GetAttributes(handle) is not { } attributes || (attributes & FileAttributeDirectory) == 0)
        {
            throw Fail(GameLaunchError.WorkingDirectoryNotFound);
        }

        var finalPath = LaunchFileSystem.GetFinalPath(handle);
        if (finalPath is null || !LaunchPathRules.IsSameOrWithin(rootFinalPath, finalPath))
        {
            throw Fail(GameLaunchError.WorkingDirectoryOutsideGameRoot);
        }

        return LaunchPathRules.IsCanonicalLocalPath(finalPath, LaunchPathRules.MaxWorkingDirectoryLength, allowDriveRoot: false)
            ? finalPath
            : throw Fail(GameLaunchError.InvalidWorkingDirectory);
    }

    internal static bool IsStrictlyWithin(string root, string path) =>
        LaunchPathRules.IsSameOrWithin(root, path) &&
        !LaunchPathRules.IsSameOrWithin(path, root);

    private static void Check(GameLaunchError error)
    {
        if (error != GameLaunchError.None)
        {
            throw Fail(error);
        }
    }

    private static GameLaunchException Fail(GameLaunchError error) => new(error);

    internal sealed class HandleHold : IDisposable
    {
        private readonly List<SafeFileHandle> _handles = [];

        public void Add(SafeFileHandle handle) => _handles.Add(handle);

        public void Dispose()
        {
            foreach (var handle in _handles)
            {
                handle.Dispose();
            }

            _handles.Clear();
        }
    }
}
