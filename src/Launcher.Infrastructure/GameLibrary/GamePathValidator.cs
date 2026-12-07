using System.Security;
using Launcher.Core;
using Launcher.Core.Launching;
using Launcher.Infrastructure.Launching;

namespace Launcher.Infrastructure.GameLibrary;

public sealed class GamePathValidator
{
    private readonly Func<string, DriveType> _driveType;
    private readonly Func<string, DiscImageProbeResult> _probeDiscImage;

    public GamePathValidator()
        : this(GetDriveType, FixedVolumeRule.Windows)
    {
    }

    /// <param name="driveType">The type of the drive whose root (<c>X:\</c>) is given; tests replace it.</param>
    /// <param name="volumes">
    /// Decides, from the probe's open handle, whether the image lies on a fixed volume, a volume
    /// mounted into a folder included (q69/q71 Low 1); the same rule as the PCSX2 planner's. Tests
    /// replace its queries.
    /// </param>
    internal GamePathValidator(Func<string, DriveType> driveType, FixedVolumeRule volumes)
        : this(driveType, ProbeWith(volumes))
    {
    }

    /// <param name="driveType">The type of the drive whose root (<c>X:\</c>) is given; tests replace it.</param>
    /// <param name="probeDiscImage">
    /// Opens a chosen disc image by handle and reports its final path and, asked while the handle was
    /// open, whether it lies on a fixed volume; tests replace it.
    /// </param>
    internal GamePathValidator(Func<string, DriveType> driveType, Func<string, DiscImageProbeResult> probeDiscImage)
    {
        ArgumentNullException.ThrowIfNull(driveType);
        ArgumentNullException.ThrowIfNull(probeDiscImage);
        _driveType = driveType;
        _probeDiscImage = probeDiscImage;
    }

    private static Func<string, DiscImageProbeResult> ProbeWith(FixedVolumeRule volumes)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        return path => DiscImageFileProbe.Probe(path, volumes);
    }

    /// <summary>
    /// True when the canonical <c>X:\</c> path names an entry directly in the drive root, so its
    /// folder would be the drive root. A disc image registration never has a drive root as its
    /// root path (q64 N1).
    /// </summary>
    internal static bool IsInDriveRoot(string canonicalPath)
    {
        ArgumentNullException.ThrowIfNull(canonicalPath);
        return canonicalPath.LastIndexOf('\\') == 2;
    }

    /// <summary>
    /// True when the canonical <c>X:\</c> path lies on a fixed drive. Only the drive letter's type is
    /// asked; the path itself is not touched, so a network or removable drive is never accessed.
    /// </summary>
    internal bool IsOnFixedDrive(string canonicalPath)
    {
        ArgumentNullException.ThrowIfNull(canonicalPath);
        try
        {
            return canonicalPath.Length >= 3 && _driveType(canonicalPath[..3]) == DriveType.Fixed;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    public GamePathOperationResult ValidateDirectory(string? directoryPath, string gameId)
    {
        if (!KnownGameIds.Contains(gameId))
        {
            return GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);
        }

        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return GamePathOperationResult.Failure(GamePathOperationError.EmptyPath);
        }

        if (!Path.IsPathFullyQualified(directoryPath))
        {
            return GamePathOperationResult.Failure(GamePathOperationError.InvalidPath);
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(directoryPath);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or SecurityException)
        {
            return GamePathOperationResult.Failure(GamePathOperationError.InvalidPath);
        }

        if (!Directory.Exists(fullPath))
        {
            return GamePathOperationResult.Failure(GamePathOperationError.DirectoryNotFound);
        }

        return GamePathOperationResult.Success(
            new GameInstallation(gameId, fullPath, GameInstallationOrigin.Manual, isAvailable: true));
    }

    public GamePathOperationResult ValidateExecutable(string? executablePath, string gameId)
    {
        if (!KnownGameIds.Contains(gameId))
        {
            return GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);
        }

        // A PS2 game is registered by its disc image, never by an executable (ADR 0014).
        if (EmulatedGames.UsesDiscImage(gameId))
        {
            return GamePathOperationResult.Failure(GamePathOperationError.ExecutableNotSupported);
        }

        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return GamePathOperationResult.Failure(GamePathOperationError.EmptyPath);
        }

        if (!Path.IsPathFullyQualified(executablePath)
            || !string.Equals(Path.GetExtension(executablePath), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            return GamePathOperationResult.Failure(GamePathOperationError.InvalidExecutable);
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(executablePath);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or SecurityException)
        {
            return GamePathOperationResult.Failure(GamePathOperationError.InvalidExecutable);
        }

        if (!File.Exists(fullPath))
        {
            return GamePathOperationResult.Failure(GamePathOperationError.ExecutableNotFound);
        }

        var rootPath = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return GamePathOperationResult.Failure(GamePathOperationError.DirectoryNotFound);
        }

        return GamePathOperationResult.Success(
            new GameInstallation(gameId, rootPath, GameInstallationOrigin.Manual, isAvailable: true, fullPath));
    }

    /// <summary>
    /// ADR 0014: a PS2 game is registered by the disc image the user chose; the image's folder becomes
    /// the game's root. The path must pass <see cref="DiscImagePathRules"/> as given (it is not
    /// normalized), must not lie directly in a drive root, and must name an existing, non-empty
    /// regular file that is not a link. The file is opened by handle (attribute access only, not
    /// held) like the PCSX2 planner opens it, and the rules and the fixed-drive check are applied
    /// again to its final path, so a folder link to a network share or another drive is refused
    /// here as the launch would refuse it (q64 L-A). Only file metadata is read, never the image's
    /// content. The PCSX2 planner checks the file again, by handle, immediately before every start.
    /// </summary>
    public GamePathOperationResult ValidateDiscImage(string? discImagePath, string gameId)
    {
        if (!KnownGameIds.Contains(gameId))
        {
            return GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);
        }

        if (!EmulatedGames.UsesDiscImage(gameId))
        {
            return GamePathOperationResult.Failure(GamePathOperationError.DiscImageNotSupported);
        }

        if (string.IsNullOrWhiteSpace(discImagePath))
        {
            return GamePathOperationResult.Failure(GamePathOperationError.EmptyPath);
        }

        if (DiscImagePathRules.Check(discImagePath) != GameLaunchError.None)
        {
            return GamePathOperationResult.Failure(GamePathOperationError.InvalidDiscImage);
        }

        // The image's folder becomes the game's root, which is never a drive root (q64 N1).
        if (IsInDriveRoot(discImagePath))
        {
            return GamePathOperationResult.Failure(GamePathOperationError.DiscImageInDriveRoot);
        }

        // The PCSX2 planner refuses an image that is not on a fixed drive; the registration refuses
        // it for the same reason before the file is touched (q58 I1).
        if (!IsOnFixedDrive(discImagePath))
        {
            return GamePathOperationResult.Failure(GamePathOperationError.DiscImageNotOnFixedDrive);
        }

        // The typed drive letter says nothing about folder links or mount points on the way. Open
        // the image as the planner does and check where it really is (q64 L-A).
        DiscImageProbeResult probe;
        try
        {
            probe = _probeDiscImage(discImagePath);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or SecurityException or UnauthorizedAccessException)
        {
            return GamePathOperationResult.Failure(GamePathOperationError.DiscImageNotFound);
        }

        if (!probe.IsRegularNonEmptyFile)
        {
            return GamePathOperationResult.Failure(GamePathOperationError.DiscImageNotFound);
        }

        // No drive-letter final path: the file is on a network share or a volume without a drive
        // letter, which the planner refuses.
        if (probe.FinalPath is not { } finalPath)
        {
            return GamePathOperationResult.Failure(GamePathOperationError.DiscImageNotOnFixedDrive);
        }

        if (!LaunchPathRules.IsCanonicalLocalPath(finalPath, DiscImagePathRules.MaxPathLength, allowDriveRoot: false)
            || DiscImagePathRules.Check(finalPath) != GameLaunchError.None)
        {
            return GamePathOperationResult.Failure(GamePathOperationError.InvalidDiscImage);
        }

        // The planner's rule: the drive letter is fixed and so is the volume the opened file really
        // lies on, read from the probe's handle while it was open (q69/q71 Low 1).
        if (!probe.IsOnFixedVolume)
        {
            return GamePathOperationResult.Failure(GamePathOperationError.DiscImageNotOnFixedDrive);
        }

        var rootPath = Path.GetDirectoryName(discImagePath);
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return GamePathOperationResult.Failure(GamePathOperationError.DirectoryNotFound);
        }

        return GamePathOperationResult.Success(new GameInstallation(
            gameId, rootPath, GameInstallationOrigin.Manual, isAvailable: true, discImagePath: discImagePath));
    }

    private static DriveType GetDriveType(string driveRoot) => new DriveInfo(driveRoot).DriveType;

    internal static IReadOnlySet<string> KnownGameIds { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "inscryption",
        "skul",
        "shadow-tower-abyss"
    };
}
