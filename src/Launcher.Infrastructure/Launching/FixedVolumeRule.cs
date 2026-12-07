using Microsoft.Win32.SafeHandles;
using static Launcher.Infrastructure.Launching.LaunchingNativeMethods;

namespace Launcher.Infrastructure.Launching;

/// <summary>The Windows volume queries <see cref="FixedVolumeRule"/> needs; tests replace them.</summary>
internal interface IVolumeQueries
{
    /// <summary>
    /// <c>GetFinalPathNameByHandleW</c> with <c>VOLUME_NAME_GUID</c>: the open file's final path on its
    /// volume's GUID path (<c>\\?\Volume{...}\folder\file</c>), or null when it cannot be read.
    /// </summary>
    string? GetVolumeGuidPath(SafeFileHandle handle);

    /// <summary><c>GetDriveTypeW</c> for a drive root or a volume GUID path.</summary>
    DriveType GetDriveType(string rootPathName);
}

/// <summary>
/// Decides whether an open file lies on a fixed volume (q69 Low 1, q71 Low 1). The drive letter of
/// the final path alone is not enough: a removable, virtual or network-backed volume can be mounted
/// into a folder of a fixed drive (for example <c>C:\Mounts\USB</c>) without a letter of its own,
/// and a final path through it still starts with <c>C:\</c>. And asking by path after the open would
/// let a remount between the open and the question change the answer. So the volume is taken from
/// the held handle itself: its volume GUID path is read with <c>GetFinalPathNameByHandleW</c>
/// (<c>VOLUME_NAME_GUID</c>) and <c>GetDriveTypeW</c> on that volume root must report a fixed drive.
/// The drive letter of the drive-letter final path must be fixed as well. Anything that cannot be
/// resolved is refused. "Fixed" is what Windows reports: external USB hard disks and attached VHDs
/// count as fixed (accepted limit, ADR 0014). Both drive-type questions name the volume (the letter,
/// and the GUID read from the handle), so they are only as trustworthy as the user's DOS device
/// namespace: code running as the same user could redirect either name (accepted residual, ADR 0014
/// "q75 hardening").
/// </summary>
internal sealed class FixedVolumeRule
{
    private const string VolumeGuidPrefix = @"\\?\Volume{";

    /// <summary><c>\\?\Volume{</c> + 36-character GUID + <c>}\</c>.</summary>
    private const int VolumeGuidRootLength = 49;

    private readonly IVolumeQueries _queries;

    public FixedVolumeRule(IVolumeQueries queries)
    {
        ArgumentNullException.ThrowIfNull(queries);
        _queries = queries;
    }

    /// <summary>The rule with the real Windows queries.</summary>
    public static FixedVolumeRule Windows { get; } = new(new WindowsVolumeQueries());

    /// <summary>
    /// True only when the file open as <paramref name="handle"/> lies on a fixed volume and the drive
    /// letter of its drive-letter final path <paramref name="finalPath"/> (<c>X:\...</c>) is fixed too.
    /// The handle must stay open while this runs: the volume is read from it, not from the path.
    /// </summary>
    public bool IsOnFixedVolume(SafeFileHandle handle, string finalPath)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(finalPath);
        if (handle.IsInvalid || handle.IsClosed ||
            finalPath.Length < 3 || !char.IsAsciiLetter(finalPath[0]) || finalPath[1] != ':' || finalPath[2] != '\\')
        {
            return false;
        }

        try
        {
            if (_queries.GetDriveType(finalPath[..3]) != DriveType.Fixed)
            {
                return false;
            }

            // The volume the open file really lies on, whatever is mounted where by now.
            return GetVolumeRoot(_queries.GetVolumeGuidPath(handle)) is { } volumeRoot
                && _queries.GetDriveType(volumeRoot) == DriveType.Fixed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>The <c>\\?\Volume{GUID}\</c> root of a volume GUID path, or null when the path has another shape.</summary>
    internal static string? GetVolumeRoot(string? volumeGuidPath)
    {
        if (volumeGuidPath is null ||
            volumeGuidPath.Length < VolumeGuidRootLength ||
            !volumeGuidPath.StartsWith(VolumeGuidPrefix, StringComparison.OrdinalIgnoreCase) ||
            volumeGuidPath[VolumeGuidRootLength - 2] != '}' ||
            volumeGuidPath[VolumeGuidRootLength - 1] != '\\' ||
            !Guid.TryParseExact(volumeGuidPath.AsSpan(VolumeGuidPrefix.Length, 36), "D", out _))
        {
            return null;
        }

        return volumeGuidPath[..VolumeGuidRootLength];
    }

    private sealed unsafe class WindowsVolumeQueries : IVolumeQueries
    {
        /// <summary><c>FILE_NAME_NORMALIZED</c> (0) with <c>VOLUME_NAME_GUID</c>.</summary>
        private const uint VolumeNameGuid = 0x1;

        public string? GetVolumeGuidPath(SafeFileHandle handle) => FinalPathQuery.Read(buffer =>
        {
            fixed (char* pointer = buffer)
            {
                return GetFinalPathNameByHandle(handle, pointer, (uint)buffer.Length, VolumeNameGuid);
            }
        });

        public DriveType GetDriveType(string rootPathName) => (DriveType)LaunchingNativeMethods.GetDriveType(rootPathName);
    }
}
