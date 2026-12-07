using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Launcher.CatalogSigner;

/// <summary>
/// Tells whether two paths name the same file (q89): first by the full, normalized path, then, on
/// Windows, by the file identity read through a handle to each file, so a hard link, an 8.3 short
/// name, a different letter case or a path through a link to a folder is still recognized as the
/// same file. The identity is the 64-bit volume serial number and 128-bit file ID (FileIdInfo) when
/// both files have one, otherwise the 32-bit volume serial number and 64-bit file index
/// (GetFileInformationByHandle), as the packer does. When neither can be read for both files, the
/// check fails closed (q99): it throws instead of treating the files as different. It also fails
/// closed when both paths exist but either cannot be opened for the check (q100 L5), for example
/// because another program holds it without sharing; a path that does not exist is left to the
/// caller, which reads both files next and reports it.
/// </summary>
internal static partial class CatalogFileIdentity
{
    private const int FileIdInfoClass = 18;

    public static bool AreSameFile(string first, string second) => AreSameFile(first, second, ReadIdentity, TryOpen);

    /// <summary>
    /// <paramref name="readIdentity"/> reads both kinds of identity from an open file; tests replace it to
    /// simulate a file system that offers neither.
    /// </summary>
    internal static bool AreSameFile(string first, string second, Func<SafeFileHandle, FileIdentity> readIdentity) =>
        AreSameFile(first, second, readIdentity, TryOpen);

    /// <summary>
    /// <paramref name="tryOpen"/> opens a path for the identity check, giving <see langword="null"/> and the
    /// reason when it cannot; tests replace it to simulate a file that exists but cannot be opened.
    /// </summary>
    internal static bool AreSameFile(
        string first, string second, Func<SafeFileHandle, FileIdentity> readIdentity, TryOpenFile tryOpen)
    {
        if (string.Equals(
            Path.GetFullPath(first),
            Path.GetFullPath(second),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return true;
        }

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        // A path that does not exist is not decided here: the caller reads both files next and reports
        // that failure itself. When both exist, a file that cannot be opened could still be the other one
        // (a hard link held open without sharing), so the check refuses instead of calling them different.
        // Both handles stay open while they are compared.
        using var firstHandle = tryOpen(first, out var firstReason);
        using var secondHandle = tryOpen(second, out var secondReason);
        if (firstHandle is null || secondHandle is null)
        {
            if (!Path.Exists(first) || !Path.Exists(second))
            {
                return false;
            }

            var (option, reason) = firstHandle is null ? ("--catalog", firstReason) : ("--published", secondReason);
            throw new IOException(
                $"{option} cannot be opened to check that --catalog and --published are different files ({reason}), "
                + "so a hard link or another path to the same file cannot be ruled out. Close any program that holds it "
                + "and try again. Nothing was written.");
        }

        var firstId = readIdentity(firstHandle);
        var secondId = readIdentity(secondHandle);
        if (firstId.Extended is { } firstExtended && secondId.Extended is { } secondExtended)
        {
            return firstExtended == secondExtended;
        }

        if (firstId.Legacy is { } firstLegacy && secondId.Legacy is { } secondLegacy)
        {
            return firstLegacy == secondLegacy;
        }

        throw new IOException(
            "--catalog and --published cannot be told apart: the file system reports no file ID for at least one of them, "
            + "so a hard link or another path to the same file cannot be ruled out. Copy both files to an NTFS or ReFS "
            + "folder and try again. Nothing was written.");
    }

    /// <summary>Both kinds of file identity an open file can have; either is <see langword="null"/> when it cannot be read or is zero.</summary>
    internal readonly record struct FileIdentity((ulong Volume, UInt128 File)? Extended, (uint Volume, ulong Index)? Legacy);

    internal static FileIdentity ReadIdentity(SafeFileHandle handle) => new(ReadExtended(handle), ReadLegacy(handle));

    /// <summary>The 64-bit volume serial number and 128-bit file ID; a zero file ID identifies nothing.</summary>
    internal static (ulong Volume, UInt128 File)? ReadExtended(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, FileIdInfoClass, out var info, (uint)Marshal.SizeOf<FileIdInfo>()))
        {
            return null;
        }

        var fileId = new UInt128(info.FileIdHigh, info.FileIdLow);
        return fileId == UInt128.Zero ? null : (info.VolumeSerialNumber, fileId);
    }

    /// <summary>The 32-bit volume serial number and 64-bit file index; a zero index identifies nothing.</summary>
    internal static (uint Volume, ulong Index)? ReadLegacy(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
        {
            return null;
        }

        var index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        return index == 0 ? null : (info.VolumeSerialNumber, index);
    }

    /// <summary>Opens <paramref name="path"/> for the identity check, or gives <see langword="null"/> and <paramref name="reason"/>.</summary>
    internal delegate SafeFileHandle? TryOpenFile(string path, out string? reason);

    internal static SafeFileHandle? TryOpen(string path, out string? reason)
    {
        reason = null;
        try
        {
            return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            reason = exception.Message;
            return null;
        }
    }

    // FILE_ID_INFO: the 64-bit volume serial number and the 128-bit file ID, low half first.
    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    // BY_HANDLE_FILE_INFORMATION; each FILETIME is two DWORDs (4-byte aligned).
    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(
        SafeFileHandle file,
        int fileInformationClass,
        out FileIdInfo fileInformation,
        uint bufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation fileInformation);
}
