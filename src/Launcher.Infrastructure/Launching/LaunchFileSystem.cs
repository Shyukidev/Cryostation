using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static Launcher.Infrastructure.Launching.LaunchingNativeMethods;

namespace Launcher.Infrastructure.Launching;

internal readonly record struct LaunchFileIdentity(ulong VolumeSerialNumber, ulong FileIdLow, ulong FileIdHigh);

/// <summary>Handle-based file queries that resolve what a path actually refers to.</summary>
internal static unsafe class LaunchFileSystem
{
    private const string DevicePrefix = @"\\?\";

    internal static SafeFileHandle Open(string path, uint access, uint share, uint flags, out int error)
    {
        var handle = CreateFile(path, access, share, 0, OpenExisting, flags, 0);
        error = handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        if (handle.IsInvalid)
        {
            handle.Dispose();
        }

        return handle;
    }

    internal static uint? GetAttributes(SafeFileHandle handle)
    {
        FileAttributeTagInfo info;
        return GetFileInformationByHandleEx(handle, FileAttributeTagInfoClass, &info, (uint)sizeof(FileAttributeTagInfo))
            ? info.FileAttributes
            : null;
    }

    /// <summary>The number of hard links of the open file, or null when it cannot be read.</summary>
    internal static uint? GetLinkCount(SafeFileHandle handle)
    {
        FileStandardInfo info;
        return GetFileInformationByHandleEx(handle, FileStandardInfoClass, &info, (uint)sizeof(FileStandardInfo))
            ? info.NumberOfLinks
            : null;
    }

    /// <summary>The size of the open file in bytes (its end-of-file position), or null when it cannot be read.</summary>
    internal static long? GetSize(SafeFileHandle handle)
    {
        FileStandardInfo info;
        return GetFileInformationByHandleEx(handle, FileStandardInfoClass, &info, (uint)sizeof(FileStandardInfo))
            ? info.EndOfFile
            : null;
    }

    internal static LaunchFileIdentity? GetIdentity(SafeFileHandle handle)
    {
        FileIdInfo info;
        return GetFileInformationByHandleEx(handle, FileIdInfoClass, &info, (uint)sizeof(FileIdInfo))
            ? new LaunchFileIdentity(info.VolumeSerialNumber, info.FileIdLow, info.FileIdHigh)
            : null;
    }

    /// <summary>Returns the drive-letter final path of an open file, or null for UNC, volume GUID, or unreadable paths.</summary>
    internal static string? GetFinalPath(SafeFileHandle handle)
    {
        return FinalPathQuery.Read(buffer =>
        {
            fixed (char* pointer = buffer)
            {
                return GetFinalPathNameByHandle(handle, pointer, (uint)buffer.Length, 0);
            }
        }) is { } path
            ? ToDrivePath(path)
            : null;
    }

    internal static LaunchFileIdentity? ReadIdentity(string path)
    {
        using var handle = Open(path, FileReadAttributes, FileShareRead | FileShareWrite | FileShareDelete, FileFlagBackupSemantics, out _);
        return handle.IsInvalid ? null : GetIdentity(handle);
    }

    private static string? ToDrivePath(string path)
    {
        if (!path.StartsWith(DevicePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var drivePath = path[DevicePrefix.Length..];
        return drivePath.Length >= 3 && char.IsAsciiLetter(drivePath[0]) && drivePath[1] == ':' && drivePath[2] == '\\'
            ? drivePath
            : null;
    }
}
