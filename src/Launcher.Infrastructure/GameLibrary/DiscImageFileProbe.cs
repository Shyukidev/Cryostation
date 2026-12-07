using Launcher.Infrastructure.Launching;
using static Launcher.Infrastructure.Launching.LaunchingNativeMethods;

namespace Launcher.Infrastructure.GameLibrary;

/// <summary>
/// What the registration learned by opening a disc image by handle (q64 L-A).
/// <see cref="FinalPath"/> is the drive-letter final path, or null when the file resolves to a UNC,
/// volume GUID or otherwise unreadable location. <see cref="IsOnFixedVolume"/> is the
/// <see cref="FixedVolumeRule"/> answer for the open handle, asked while it was still open (q71 Low 1);
/// it is false whenever there is no drive-letter final path.
/// </summary>
internal readonly record struct DiscImageProbeResult(bool IsRegularNonEmptyFile, string? FinalPath, bool IsOnFixedVolume)
{
    public static DiscImageProbeResult Missing { get; } = new(false, null, false);
}

/// <summary>
/// Opens a disc image the way the PCSX2 planner does (without following a final reparse point, by
/// handle) so the registration sees where the path really leads, through folder links and mount
/// points. Unlike the planner it asks only for attribute access, shares everything and does not
/// keep the handle: the registration only looks, and never reads the image's content. While the
/// handle is open, the given <see cref="FixedVolumeRule"/> decides from the handle itself whether the file lies
/// on a fixed volume, so the answer belongs to the file that was opened (q71 Low 1).
/// </summary>
internal static class DiscImageFileProbe
{
    public static DiscImageProbeResult Probe(string path, FixedVolumeRule volumes)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(volumes);
        using var handle = LaunchFileSystem.Open(
            path,
            FileReadAttributes,
            FileShareRead | FileShareWrite | FileShareDelete,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            out _);
        if (handle.IsInvalid)
        {
            return DiscImageProbeResult.Missing;
        }

        if (GetFileType(handle) != FileTypeDisk ||
            LaunchFileSystem.GetAttributes(handle) is not { } attributes ||
            (attributes & (FileAttributeDirectory | FileAttributeReparsePoint)) != 0 ||
            LaunchFileSystem.GetSize(handle) is not > 0)
        {
            return DiscImageProbeResult.Missing;
        }

        var finalPath = LaunchFileSystem.GetFinalPath(handle);
        return new DiscImageProbeResult(true, finalPath, finalPath is not null && volumes.IsOnFixedVolume(handle, finalPath));
    }
}
