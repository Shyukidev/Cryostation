using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Launcher.UmodPacker;

/// <summary>A file's identity on its volume: the volume serial number and the file ID (128-bit where the file system has one).</summary>
internal readonly record struct FileIdentity(ulong VolumeSerialNumber, ulong FileIdLow, ulong FileIdHigh);

/// <summary>
/// The Windows file calls the packer needs and .NET does not expose: the final path of an open handle
/// (every link and junction resolved), a file's identity, the file type, and rename or delete through an
/// already open handle. The packer runs on Windows only; <see cref="UmodPacker.Pack"/> refuses elsewhere.
/// </summary>
internal static unsafe partial class NativeFile
{
    private const uint FileReadAttributes = 0x80;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint ShareRead = 0x1;
    private const uint ShareWrite = 0x2;
    private const uint ShareDelete = 0x4;
    private const uint CreateNewDisposition = 1;
    private const uint OpenExistingDisposition = 3;
    private const uint FileAttributeNormal = 0x80;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileAttributeReparsePoint = 0x400;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FsctlGetReparsePoint = 0x000900A8;
    private const int MaximumReparseDataBufferSize = 16 * 1024;
    private const int FileAttributeTagInfoClass = 9;
    private const uint FileTypeDisk = 0x1;
    private const int FileRenameInfoClass = 3;
    private const int FileDispositionInfoClass = 4;
    private const int FileIdInfoClass = 18;
    private const uint Synchronize = 0x00100000;
    private const uint FileGenericRead = 0x00120089;
    private const uint NtFileOpen = 1;
    private const uint NtFileSequentialOnly = 0x4;
    private const uint NtFileSynchronousIoNonAlert = 0x20;
    private const uint NtFileOpenReparsePoint = 0x00200000;
    private const uint ObjCaseInsensitive = 0x40;
    private const uint VolumeNameNt = 0x2;
    private const int InsufficientBufferError = 122;

    /// <summary>
    /// Creates <paramref name="path"/> (it must not exist) for read, write and delete with no sharing at all,
    /// so no other handle can write, read, rename or delete it while this one is open.
    /// </summary>
    public static SafeFileHandle CreateExclusive(string path)
    {
        var handle = CreateFile(
            path, GenericRead | GenericWrite | DeleteAccess, 0, 0, CreateNewDisposition, FileAttributeNormal, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException($"The partial package file cannot be created: {Marshal.GetPInvokeErrorMessage(error)}");
        }

        return handle;
    }

    /// <summary>The final path of an existing folder, with every link and junction on the way resolved.</summary>
    public static string FinalDirectoryPath(string directory)
    {
        using var handle = CreateFile(
            directory, FileReadAttributes, ShareRead | ShareWrite | ShareDelete, 0, OpenExistingDisposition, FileFlagBackupSemantics, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            throw new IOException($"The folder cannot be opened to resolve its final path: {Marshal.GetPInvokeErrorMessage(error)}");
        }

        return FinalPath(handle);
    }

    /// <summary>
    /// Opens an existing folder by name, following links on the way as Windows does, with only attribute access.
    /// It shares reading and writing but not deletion, so the folder cannot be renamed or deleted while it is open.
    /// </summary>
    public static SafeFileHandle OpenFolder(string directory)
    {
        var handle = CreateFile(
            directory, FileReadAttributes, ShareRead | ShareWrite, 0, OpenExistingDisposition, FileFlagBackupSemantics, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException(Marshal.GetPInvokeErrorMessage(error), HResultFromWin32(error));
        }

        return handle;
    }

    /// <summary>
    /// Opens the entry <paramref name="name"/> (one path component, no separator) inside the open folder
    /// <paramref name="folder"/> by its handle (NtCreateFile with a root directory), so no path is resolved by
    /// name again: what was checked is what is opened. The entry itself is not followed when it is a link or
    /// junction (FILE_OPEN_REPARSE_POINT). The handle has only attribute access and shares reading and writing
    /// but not deletion. Throws <see cref="IOException"/> whose <see cref="Exception.HResult"/> carries the Win32 error.
    /// </summary>
    public static SafeFileHandle OpenChildWithoutFollowing(SafeFileHandle folder, string name) =>
        OpenChild(folder, name, FileReadAttributes | Synchronize, ShareRead | ShareWrite, NtFileOpenReparsePoint);

    /// <summary>
    /// Opens the entry <paramref name="name"/> inside the open folder <paramref name="folder"/> by its handle for
    /// reading, without following it even when it is a reparse point (FILE_OPEN_REPARSE_POINT), sharing only
    /// reading (no other handle may write or delete it).
    /// </summary>
    public static SafeFileHandle OpenChildForReading(SafeFileHandle folder, string name) =>
        OpenChild(folder, name, FileGenericRead, ShareRead, NtFileSequentialOnly | NtFileOpenReparsePoint);

    /// <summary>
    /// Opens the file of the already open <paramref name="file"/> a second time for reading, sharing only reading,
    /// so that a reparse point holding the file's own data (a cloud placeholder, deduplication) is handled by its
    /// file system filter. The open is relative to <paramref name="file"/> with an empty name (NtCreateFile with
    /// the handle as root directory, as ReOpenFile does), so no name is resolved again: it reaches the same file
    /// whatever happens to its name or folder. If the reparse point was replaced by a symbolic link in the
    /// meantime, Windows cannot reparse an empty relative name and the open fails
    /// (STATUS_IO_REPARSE_DATA_INVALID) instead of following the link.
    /// </summary>
    public static SafeFileHandle ReopenForReading(SafeFileHandle file) =>
        Open(file, string.Empty, FileGenericRead, ShareRead, NtFileSequentialOnly);

    private static SafeFileHandle OpenChild(SafeFileHandle folder, string name, uint access, uint share, uint options)
    {
        if (name.Length is 0 or > 32_767 || name.AsSpan().IndexOfAny('\\', '/', '\0') >= 0)
        {
            throw new IOException($"\"{name}\" is not a single path component.");
        }

        return Open(folder, name, access, share, options);
    }

    /// <summary>NtCreateFile (open existing) of <paramref name="name"/> relative to the open <paramref name="folder"/>; an empty name reopens it.</summary>
    private static SafeFileHandle Open(SafeFileHandle folder, string name, uint access, uint share, uint options)
    {
        var added = false;
        folder.DangerousAddRef(ref added);
        try
        {
            fixed (char* buffer = name)
            {
                var objectName = new UnicodeString
                {
                    Length = (ushort)(name.Length * sizeof(char)),
                    MaximumLength = (ushort)(name.Length * sizeof(char)),
                    Buffer = buffer
                };
                var attributes = new ObjectAttributes
                {
                    Length = (uint)sizeof(ObjectAttributes),
                    RootDirectory = folder.DangerousGetHandle(),
                    ObjectName = &objectName,
                    Attributes = ObjCaseInsensitive
                };
                IoStatusBlock ioStatus;
                nint handle;
                var status = NtCreateFile(
                    &handle, access, &attributes, &ioStatus, null, 0, share, NtFileOpen, options | NtFileSynchronousIoNonAlert, null, 0);
                if (status < 0)
                {
                    var error = (int)RtlNtStatusToDosError(status);
                    throw new IOException(Marshal.GetPInvokeErrorMessage(error), HResultFromWin32(error));
                }

                return new SafeFileHandle(handle, ownsHandle: true);
            }
        }
        finally
        {
            if (added)
            {
                folder.DangerousRelease();
            }
        }
    }

    /// <summary>
    /// The device a DOS device name (<c>C:</c> or <c>Volume{GUID}</c>) currently stands for, such as
    /// <c>\Device\HarddiskVolume3</c>, or <c>\??\C:\folder</c> for a <c>subst</c> drive; <see langword="null"/>
    /// when the name is not defined.
    /// </summary>
    public static string? DosDeviceTarget(string name)
    {
        var capacity = 1024;
        while (true)
        {
            var buffer = new char[capacity];
            uint length;
            fixed (char* pointer = buffer)
            {
                length = QueryDosDevice(name, pointer, (uint)capacity);
            }

            if (length == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == InsufficientBufferError && capacity < 65_536)
                {
                    capacity *= 4;
                    continue;
                }

                return null;
            }

            // A list of NUL-terminated strings; the first is the current definition.
            var end = Array.IndexOf(buffer, '\0');
            return new string(buffer, 0, end < 0 ? (int)Math.Min(length, (uint)capacity) : end);
        }
    }

    /// <summary>The final path of an open handle in NT form, such as <c>\Device\HarddiskVolume3\folder</c>.</summary>
    public static string FinalNtPath(SafeFileHandle handle) => FinalPathName(handle, VolumeNameNt);

    /// <summary>
    /// Opens the file or folder named by <paramref name="path"/> itself, without following it when it is a link
    /// or junction (FILE_FLAG_OPEN_REPARSE_POINT; earlier components are followed as usual). The handle has only
    /// attribute access and shares reading and writing but not deletion, so while it is open the entry cannot
    /// be renamed, deleted or replaced by a link. Throws <see cref="IOException"/> whose
    /// <see cref="Exception.HResult"/> carries the Win32 error.
    /// </summary>
    public static SafeFileHandle OpenEntryWithoutFollowing(string path)
    {
        var handle = CreateFile(
            path,
            FileReadAttributes,
            ShareRead | ShareWrite,
            0,
            OpenExistingDisposition,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException(Marshal.GetPInvokeErrorMessage(error), HResultFromWin32(error));
        }

        return handle;
    }

    /// <summary>The reparse tag of an open entry, or <see langword="null"/> when it is not a reparse point.</summary>
    public static uint? ReparseTag(SafeFileHandle handle) => EntryInfo(handle).Tag;

    /// <summary>Whether an open entry is a folder, and its reparse tag (<see langword="null"/> when it is not a reparse point).</summary>
    public static (bool IsDirectory, uint? Tag) EntryInfo(SafeFileHandle handle)
    {
        FileAttributeTagInfo info;
        if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfoClass, &info, (uint)sizeof(FileAttributeTagInfo)))
        {
            var error = Marshal.GetLastPInvokeError();
            throw new IOException($"The entry's attributes cannot be read: {Marshal.GetPInvokeErrorMessage(error)}", HResultFromWin32(error));
        }

        return (
            (info.FileAttributes & FileAttributeDirectory) != 0,
            (info.FileAttributes & FileAttributeReparsePoint) != 0 ? info.ReparseTag : null);
    }

    /// <summary>The substitute name (an NT path such as <c>\??\C:\target</c>) of an open junction or volume mount point.</summary>
    public static string MountPointSubstituteName(SafeFileHandle handle)
    {
        var buffer = new byte[MaximumReparseDataBufferSize];
        uint returned;
        fixed (byte* pointer = buffer)
        {
            if (!DeviceIoControl(handle, FsctlGetReparsePoint, null, 0, pointer, (uint)buffer.Length, &returned, 0))
            {
                var error = Marshal.GetLastPInvokeError();
                throw new IOException($"The junction cannot be read: {Marshal.GetPInvokeErrorMessage(error)}", HResultFromWin32(error));
            }
        }

        // REPARSE_DATA_BUFFER: tag (4), data length (2), reserved (2); MountPointReparseBuffer: substitute name
        // offset and length, print name offset and length (2 each), then the path buffer at byte 16.
        const int pathBufferStart = 16;
        if (returned < pathBufferStart || BitConverter.ToUInt32(buffer, 0) != ReparseTagMountPoint)
        {
            throw new IOException("The junction's reparse data is not a mount point.");
        }

        int offset = BitConverter.ToUInt16(buffer, 8);
        int length = BitConverter.ToUInt16(buffer, 10);
        if (length % 2 != 0 || pathBufferStart + offset + length > returned)
        {
            throw new IOException("The junction's reparse data is malformed.");
        }

        return System.Text.Encoding.Unicode.GetString(buffer, pathBufferStart + offset, length);
    }

    /// <summary>
    /// Whether the volume root (<c>C:\</c> or <c>\\?\Volume{GUID}\</c>) is a local fixed or removable drive.
    /// Network, unknown, optical (CD-ROM) and RAM drives are not: an optical drive's letter stands for
    /// <c>\Device\CdRom0</c> and a RAM disk's for a driver-specific device, which <see cref="InputLocation.IsVolumeDevice"/>
    /// refuses anyway, so both rules agree (q100 L3). A disk-mode user-mode file system (WinFsp or Dokan, as used
    /// by rclone mount or sshfs-win) reports a fixed drive on a volume device even when a remote store backs it;
    /// such drives are out of scope for this check.
    /// </summary>
    public static bool IsLocalDrive(string root) => IsLocalDriveType(GetDriveType(root));

    /// <summary>DRIVE_REMOVABLE (2) and DRIVE_FIXED (3) count as local; DRIVE_UNKNOWN 0, DRIVE_NO_ROOT_DIR 1, DRIVE_REMOTE 4, DRIVE_CDROM 5 and DRIVE_RAMDISK 6 do not.</summary>
    internal static bool IsLocalDriveType(uint type) => type is 2 or 3;

    internal const uint ReparseTagMountPoint = 0xA0000003;
    internal const uint ReparseTagSymlink = 0xA000000C;
    internal const uint ReparseTagNameSurrogateBit = 0x20000000;

    private static int HResultFromWin32(int error) => error <= 0 ? error : unchecked((int)(0x80070000u | (uint)(error & 0xFFFF)));

    /// <summary>
    /// The final path of an open handle in DOS form: <c>C:\...</c> for a drive, <c>\\server\share\...</c> for a
    /// network path. Throws when the handle has no DOS path (for example a device).
    /// </summary>
    public static string FinalPath(SafeFileHandle handle)
    {
        var path = FinalPathName(handle, 0);
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[8..];
        }

        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    private static string FinalPathName(SafeFileHandle handle, uint flags)
    {
        var capacity = 512u;
        while (true)
        {
            var buffer = new char[capacity];
            uint length;
            fixed (char* pointer = buffer)
            {
                length = GetFinalPathNameByHandle(handle, pointer, capacity, flags);
            }

            if (length == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                throw new IOException($"The final path cannot be resolved: {Marshal.GetPInvokeErrorMessage(error)}");
            }

            if (length < capacity)
            {
                return new string(buffer, 0, (int)length);
            }

            if (length > 32_768)
            {
                throw new IOException("The final path is too long.");
            }

            capacity = length + 1;
        }
    }

    /// <summary>Whether the handle is a file on a disk (not a pipe, console or other character device).</summary>
    public static bool IsDiskFile(SafeFileHandle handle) => GetFileType(handle) == FileTypeDisk;

    /// <summary>The volume serial number and file ID of an open file.</summary>
    public static FileIdentity Identity(SafeFileHandle handle)
    {
        FileIdInfo idInfo;
        if (GetFileInformationByHandleEx(handle, FileIdInfoClass, &idInfo, (uint)sizeof(FileIdInfo)))
        {
            return new FileIdentity(idInfo.VolumeSerialNumber, idInfo.FileIdLow, idInfo.FileIdHigh);
        }

        // File systems without 128-bit IDs (FAT) still have the 64-bit index.
        ByHandleFileInformation info;
        if (!GetFileInformationByHandle(handle, &info))
        {
            var error = Marshal.GetLastPInvokeError();
            throw new IOException($"The file's identity cannot be read: {Marshal.GetPInvokeErrorMessage(error)}");
        }

        return new FileIdentity(info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow, 0);
    }

    /// <summary>
    /// Renames the file of <paramref name="handle"/> (opened with delete access) to the fully qualified
    /// <paramref name="fullTargetPath"/>, replacing an existing file only when <paramref name="replace"/> is set.
    /// The bytes that move are the ones behind this handle, whatever happens to the old name.
    /// </summary>
    public static void Rename(SafeFileHandle handle, string fullTargetPath, bool replace)
    {
        // FILE_RENAME_INFO goes to the kernel as is, so the name is an NT path.
        var name = @"\??\" + fullTargetPath;
        var nameOffset = (int)Marshal.OffsetOf<FileRenameInfo>(nameof(FileRenameInfo.FileNameLength)) + sizeof(uint);
        var size = Math.Max(nameOffset + ((name.Length + 1) * sizeof(char)), sizeof(FileRenameInfo));
        var buffer = new byte[size];
        fixed (byte* pointer = buffer)
        {
            var info = (FileRenameInfo*)pointer;
            info->ReplaceIfExists = replace ? 1u : 0u;
            info->RootDirectory = 0;
            info->FileNameLength = (uint)(name.Length * sizeof(char));
            name.AsSpan().CopyTo(new Span<char>(pointer + nameOffset, name.Length));
            if (!SetFileInformationByHandle(handle, FileRenameInfoClass, pointer, (uint)size))
            {
                var error = Marshal.GetLastPInvokeError();
                throw new IOException($"The package cannot be moved into place: {Marshal.GetPInvokeErrorMessage(error)}");
            }
        }
    }

    /// <summary>Marks the file of <paramref name="handle"/> (opened with delete access) for deletion when the handle closes.</summary>
    public static void DeleteOnClose(SafeFileHandle handle)
    {
        byte delete = 1;
        if (!SetFileInformationByHandle(handle, FileDispositionInfoClass, &delete, sizeof(byte)))
        {
            var error = Marshal.GetLastPInvokeError();
            throw new IOException($"The partial package file cannot be deleted: {Marshal.GetPInvokeErrorMessage(error)}");
        }
    }

    // FILE_RENAME_INFO without its variable-length name: the BOOLEAN/DWORD union, the root handle and the
    // name length; the name follows the length field.
    [StructLayout(LayoutKind.Sequential)]
    private struct FileRenameInfo
    {
        public uint ReplaceIfExists;
        public nint RootDirectory;
        public uint FileNameLength;
    }

    // UNICODE_STRING: lengths in bytes, without a terminating NUL.
    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public char* Buffer;
    }

    // OBJECT_ATTRIBUTES.
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public uint Length;
        public nint RootDirectory;
        public UnicodeString* ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    // IO_STATUS_BLOCK: the status/pointer union and the information value.
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public nint Status;
        public nuint Information;
    }

    // FILE_ATTRIBUTE_TAG_INFO.
    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public uint FileAttributes;
        public uint ReparseTag;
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

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        nint securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        nint templateFile);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static partial uint GetFinalPathNameByHandle(SafeFileHandle file, char* filePath, uint bufferSize, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetFileType(SafeFileHandle file);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int fileInformationClass, void* information, uint bufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, ByHandleFileInformation* information);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle file, int fileInformationClass, void* information, uint bufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle device, uint ioControlCode, void* inBuffer, uint inBufferSize, void* outBuffer, uint outBufferSize, uint* bytesReturned, nint overlapped);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDriveTypeW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetDriveType(string rootPathName);

    [LibraryImport("ntdll.dll")]
    private static partial int NtCreateFile(
        nint* fileHandle,
        uint desiredAccess,
        ObjectAttributes* objectAttributes,
        IoStatusBlock* ioStatusBlock,
        long* allocationSize,
        uint fileAttributes,
        uint shareAccess,
        uint createDisposition,
        uint createOptions,
        void* eaBuffer,
        uint eaLength);

    [LibraryImport("ntdll.dll")]
    private static partial uint RtlNtStatusToDosError(int status);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint QueryDosDevice(string deviceName, char* targetPath, uint max);
}
