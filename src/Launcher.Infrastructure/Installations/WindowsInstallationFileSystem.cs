using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using Launcher.Core.Installations;
using Microsoft.Win32.SafeHandles;
using static Launcher.Infrastructure.Installations.InstallationNativeMethods;

namespace Launcher.Infrastructure.Installations;

/// <summary>
/// Windows implementation of <see cref="IInstallationFileSystem"/>. Each child is opened with
/// <c>NtCreateFile</c> relative to its parent's handle without following reparse points.
/// Held directory handles deny delete sharing, so no held directory can be renamed, deleted,
/// or replaced by a link until the handle closes.
/// </summary>
public sealed class WindowsInstallationFileSystem : IInstallationFileSystem
{
    public ISecureRootDirectory OpenRoot(string fullPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(fullPath);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The installation file system requires Windows.");
        }

        if (!Path.IsPathFullyQualified(fullPath)
            || fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            || fullPath.StartsWith("//", StringComparison.Ordinal))
        {
            throw new InstallationFileSystemException(
                FileSystemErrorKind.UnsupportedLocation,
                "The directory must be a fully qualified path on a local drive.");
        }

        var normalized = Path.GetFullPath(fullPath);
        var volumeRoot = Path.GetPathRoot(normalized);
        if (volumeRoot is not { Length: 3 } || GetDriveType(volumeRoot) != DriveFixed)
        {
            throw new InstallationFileSystemException(
                FileSystemErrorKind.UnsupportedLocation,
                "The directory must be on a local fixed drive.");
        }

        var rootHandle = CreateFile(
            volumeRoot,
            WindowsSecureDirectory.HeldAccess,
            WindowsSecureDirectory.HeldShare,
            0,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            0);
        if (rootHandle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            rootHandle.Dispose();
            throw NativeFileSystem.Win32Exception(error, "Opening the directory");
        }

        var ancestors = new List<SafeFileHandle>();
        var ancestorIds = new List<FileSystemObjectId>();
        SafeFileHandle current = rootHandle;
        try
        {
            var rootEntry = NativeFileSystem.Describe(rootHandle);
            var currentId = rootEntry.Id;
            if (rootEntry.IsReparsePoint || rootEntry.Kind != FileSystemEntryKind.Directory)
            {
                throw new InstallationFileSystemException(
                    FileSystemErrorKind.ReparsePoint,
                    "The volume root is not a plain directory.");
            }

            if (!NativeFileSystem.IsNtfs(rootHandle))
            {
                throw new InstallationFileSystemException(
                    FileSystemErrorKind.UnsupportedLocation,
                    "The directory must be on an NTFS volume.");
            }

            NativeFileSystem.RequireVolumeRoot(rootHandle);

            foreach (var component in normalized[volumeRoot.Length..].Split(
                         [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                         StringSplitOptions.RemoveEmptyEntries))
            {
                var status = NativeFileSystem.Open(
                    current,
                    component,
                    WindowsSecureDirectory.HeldAccess,
                    WindowsSecureDirectory.HeldShare,
                    FileOpen,
                    FileDirectoryFile | FileOpenReparsePoint | FileSynchronousIoNonAlert,
                    0,
                    out var child);
                NativeFileSystem.ThrowIfFailed(status, "Opening directory", component);
                var entry = NativeFileSystem.Describe(child);
                if (entry.IsReparsePoint)
                {
                    child.Dispose();
                    throw new InstallationFileSystemException(
                        FileSystemErrorKind.ReparsePoint,
                        "A directory component is a reparse point.");
                }

                if (entry.Kind != FileSystemEntryKind.Directory)
                {
                    child.Dispose();
                    throw new InstallationFileSystemException(
                        FileSystemErrorKind.WrongKind,
                        "A path component is not a directory.");
                }

                ancestors.Add(current);
                ancestorIds.Add(currentId);
                current = child;
                currentId = entry.Id;
            }

            var finalEntry = NativeFileSystem.Describe(current);
            return new WindowsSecureDirectory(current, finalEntry.Id, ancestors, ancestorIds);
        }
        catch
        {
            current.Dispose();
            foreach (var ancestor in ancestors)
            {
                ancestor.Dispose();
            }

            throw;
        }
    }
}

/// <summary>
/// A held directory. Only <see cref="WindowsInstallationFileSystem.OpenRoot"/> passes the
/// ancestor chain; a directory opened relative to another holds no ancestors itself.
/// </summary>
internal sealed class WindowsSecureDirectory : ISecureRootDirectory
{
    // No DELETE access: the I/O manager opens a rename's destination directory for write
    // with read/write sharing, which a held DELETE access would block.
    internal const uint HeldAccess = FileListDirectory | FileTraverse | FileReadAttributes | Synchronize;
    internal const uint HeldShare = FileShareRead | FileShareWrite;
    private readonly IReadOnlyList<SafeFileHandle> _ancestors;

    internal WindowsSecureDirectory(
        SafeFileHandle handle,
        FileSystemObjectId id,
        IReadOnlyList<SafeFileHandle>? ancestors = null,
        IReadOnlyList<FileSystemObjectId>? ancestorIds = null)
    {
        Handle = handle;
        Id = id;
        _ancestors = ancestors ?? [];
        AncestorIds = ancestorIds ?? [];
    }

    internal SafeFileHandle Handle { get; }

    public FileSystemObjectId Id { get; }

    public IReadOnlyList<FileSystemObjectId> AncestorIds { get; }

    public FileSystemEntry? Inspect(string name)
    {
        var status = NativeFileSystem.Open(
            Handle,
            name,
            FileReadAttributes | Synchronize,
            FileShareRead | FileShareWrite | FileShareDelete,
            FileOpen,
            FileOpenReparsePoint | FileSynchronousIoNonAlert,
            0,
            out var child);
        using (child)
        {
            if (NativeFileSystem.IsNotFound(status))
            {
                return null;
            }

            NativeFileSystem.ThrowIfFailed(status, "Inspecting", name);
            return NativeFileSystem.Describe(child);
        }
    }

    public void SetHiddenDirectory(string name, FileSystemObjectId expectedId)
    {
        var status = NativeFileSystem.Open(
            Handle,
            name,
            FileWriteAttributes | FileReadAttributes | Synchronize,
            FileShareRead | FileShareWrite,
            FileOpen,
            FileDirectoryFile | FileOpenReparsePoint | FileSynchronousIoNonAlert,
            0,
            out var child);
        using (child)
        {
            NativeFileSystem.ThrowIfFailed(status, "Opening directory attributes for", name);
            var entry = NativeFileSystem.Describe(child);
            if (entry.IsReparsePoint)
            {
                throw new InstallationFileSystemException(
                    FileSystemErrorKind.ReparsePoint,
                    "The directory is a reparse point.");
            }

            if (entry.Kind != FileSystemEntryKind.Directory)
            {
                throw new InstallationFileSystemException(
                    FileSystemErrorKind.WrongKind,
                    "The entry is not a directory.");
            }

            if (entry.Id != expectedId)
            {
                throw new InstallationFileSystemException(
                    FileSystemErrorKind.Other,
                    "The directory identity changed before its attributes were updated.");
            }

            NativeFileSystem.SetHidden(child);
        }
    }

    public ISecureDirectory OpenDirectory(string name) => OpenOrCreateDirectory(name, FileOpen);

    public ISecureDirectory CreateDirectory(string name) => OpenOrCreateDirectory(name, FileCreate);

    /// <summary>
    /// Creates a new subdirectory with <paramref name="securityDescriptor"/> (self-relative form) as its
    /// security, set atomically by the create itself, so no other principal can open it in between.
    /// </summary>
    internal ISecureDirectory CreateDirectoryWithSecurity(string name, byte[] securityDescriptor)
    {
        ArgumentNullException.ThrowIfNull(securityDescriptor);
        if (securityDescriptor.Length == 0)
        {
            throw new ArgumentException("The security descriptor is empty.", nameof(securityDescriptor));
        }

        return OpenOrCreateDirectory(name, FileCreate, HeldAccess, securityDescriptor);
    }

    /// <summary>
    /// Reads the owner and DACL of the entry <paramref name="name"/> (a file, directory or reparse point
    /// itself) through a handle opened without following reparse points, after checking that it is still
    /// the object <paramref name="expectedId"/>. Only READ_CONTROL is requested, which no share mode blocks.
    /// With <paramref name="requireSingleLink"/>, an entry with more than one hard link is refused, read
    /// through the same handle.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal System.Security.AccessControl.RawSecurityDescriptor ReadEntrySecurity(
        string name,
        FileSystemObjectId expectedId,
        bool requireSingleLink = false)
    {
        using var child = OpenEntryForSecurity(name, expectedId, ReadControl, requireSingleLink);
        return NativeFileSystem.ReadOwnerAndDacl(child);
    }

    /// <summary>
    /// Replaces the DACL of the entry <paramref name="name"/> (a reparse point is changed itself, never
    /// its target) with the DACL of <paramref name="securityDescriptor"/> (self-relative form), after
    /// checking that it is still the object <paramref name="expectedId"/>. Nothing is propagated into a
    /// directory's contents. With <paramref name="requireSingleLink"/>, an entry with more than one hard
    /// link is refused before anything is written, read through the handle the DACL is written with
    /// (a file's DACL is shared by all its names).
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal void WriteEntryDacl(
        string name,
        FileSystemObjectId expectedId,
        byte[] securityDescriptor,
        bool requireSingleLink = false)
    {
        ArgumentNullException.ThrowIfNull(securityDescriptor);
        using var child = OpenEntryForSecurity(name, expectedId, ReadControl | WriteDac, requireSingleLink);
        NativeFileSystem.WriteDacl(child, securityDescriptor);
    }

    private SafeFileHandle OpenEntryForSecurity(string name, FileSystemObjectId expectedId, uint access, bool requireSingleLink)
    {
        var status = NativeFileSystem.Open(
            Handle,
            name,
            access | FileReadAttributes | Synchronize,
            FileShareRead | FileShareWrite | FileShareDelete,
            FileOpen,
            FileOpenReparsePoint | FileSynchronousIoNonAlert,
            0,
            out var child);
        try
        {
            NativeFileSystem.ThrowIfFailed(status, "Opening the security of", name);
            var described = NativeFileSystem.Describe(child);
            if (described.Id != expectedId)
            {
                throw new InstallationFileSystemException(
                    FileSystemErrorKind.Other,
                    "The entry identity changed before its security was read or written.");
            }

            if (requireSingleLink && described.LinkCount != 1)
            {
                throw new InstallationFileSystemException(
                    FileSystemErrorKind.UnsupportedLocation,
                    "An entry in the installation workspace has a second hard link.");
            }

            return child;
        }
        catch
        {
            child.Dispose();
            throw;
        }
    }

    public ISecureDirectory CreateDirectoryForMove(string name) =>
        OpenOrCreateDirectory(name, FileCreate, HeldAccess | Delete);

    public ISecureFile OpenFile(string name) => OpenOrCreateFile(
        name,
        FileReadData | FileReadAttributes | Delete | Synchronize,
        FileShareRead,
        FileOpen);

    // No DELETE and no write access: for code that only compares content.
    public ISecureFile OpenFileForRead(string name) => OpenOrCreateFile(
        name,
        FileReadData | FileReadAttributes | Synchronize,
        FileShareRead,
        FileOpen);

    public ISecureFile CreateFile(string name) => OpenOrCreateFile(
        name,
        FileReadData | FileWriteData | FileReadAttributes | FileWriteAttributes | Delete | Synchronize,
        0,
        FileCreate);

    public ISecureFile OpenOrCreateGuardFile(string name) => OpenOrCreateFile(
        name,
        FileReadData | FileWriteData | FileReadAttributes | FileWriteAttributes | Synchronize,
        FileShareRead | FileShareWrite,
        FileOpenIf,
        requireSingleLink: true);

    public ISecureFile OpenGuardFile(string name) => OpenOrCreateFile(
        name,
        FileReadData | FileWriteData | FileReadAttributes | FileWriteAttributes | Synchronize,
        FileShareRead | FileShareWrite,
        FileOpen,
        requireSingleLink: true);

    public ISecureFile OpenOrCreateExclusiveFile(string name) => OpenOrCreateFile(
        name,
        FileReadData | FileWriteData | FileReadAttributes | Delete | Synchronize,
        0,
        FileOpenIf,
        requireSingleLink: true);

    public DirectoryRemovalResult RemoveEmptyDirectory(string name, FileSystemObjectId expectedId)
    {
        var status = NativeFileSystem.Open(
            Handle,
            name,
            Delete | FileReadAttributes | Synchronize,
            FileShareRead | FileShareWrite | FileShareDelete,
            FileOpen,
            FileDirectoryFile | FileOpenReparsePoint | FileSynchronousIoNonAlert,
            0,
            out var child);
        using (child)
        {
            if (NativeFileSystem.IsNotFound(status))
            {
                return DirectoryRemovalResult.Missing;
            }

            if (status == NativeFileSystem.StatusNotADirectory)
            {
                return DirectoryRemovalResult.Changed;
            }

            NativeFileSystem.ThrowIfFailed(status, "Opening directory", name);
            var entry = NativeFileSystem.Describe(child);
            if (entry.IsReparsePoint || entry.Kind != FileSystemEntryKind.Directory || entry.Id != expectedId)
            {
                return DirectoryRemovalResult.Changed;
            }

            var deleteStatus = NativeFileSystem.MarkForDeletion(child);
            if (deleteStatus == NativeFileSystem.StatusDirectoryNotEmpty)
            {
                return DirectoryRemovalResult.NotEmpty;
            }

            NativeFileSystem.ThrowIfFailed(deleteStatus, "Removing directory", name);
            return DirectoryRemovalResult.Removed;
        }
    }

    public unsafe IReadOnlyList<string> ListNames(int maxEntries)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxEntries);

        const int BufferBytes = 64 * 1024;
        var names = new List<string>();
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            var informationClass = FileFullDirectoryRestartInfoClass;
            while (true)
            {
                bool listed;
                fixed (byte* start = buffer)
                {
                    listed = GetFileInformationByHandleEx(Handle, informationClass, start, BufferBytes);
                }

                if (!listed)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == ErrorNoMoreFiles)
                    {
                        return names;
                    }

                    throw NativeFileSystem.Win32Exception(error, "Listing a directory");
                }

                informationClass = FileFullDirectoryInfoClass;
                names.AddRange(ParseFullDirectoryBuffer(buffer.AsSpan(0, BufferBytes), maxEntries - names.Count));
                if (names.Count > maxEntries)
                {
                    return names;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // FILE_FULL_DIR_INFO: NextEntryOffset at 0, FileNameLength at 60, FileName at 68 (bytes).
    private const int FullDirectoryNameLengthOffset = 60;
    private const int FullDirectoryNameOffset = 68;

    /// <summary>
    /// The entry names (without <c>.</c> and <c>..</c>) of one buffer of <c>FILE_FULL_DIR_INFO</c>
    /// records, at most <paramref name="maxEntries"/> plus one. Every record must lie inside the
    /// buffer, have a non-empty name of whole UTF-16 characters, and link to the next record only
    /// forward, 8-byte aligned and past its own name (or end the chain with 0); the number of records
    /// read is capped by what the buffer can hold. Anything else is a malformed listing and throws,
    /// so no offset can loop, go backwards or read outside the buffer.
    /// </summary>
    internal static List<string> ParseFullDirectoryBuffer(ReadOnlySpan<byte> buffer, int maxEntries)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxEntries);
        var names = new List<string>();

        // Each valid record is at least 72 bytes (68-byte header, rounded up to the 8-byte link).
        var maxRecords = (buffer.Length / 72) + 1;
        var offset = 0;
        for (var record = 0; ; record++)
        {
            var remaining = buffer.Length - offset;
            if (record >= maxRecords || remaining < FullDirectoryNameOffset)
            {
                throw Malformed();
            }

            var entry = buffer[offset..];
            var next = BinaryPrimitives.ReadUInt32LittleEndian(entry);
            var nameBytes = BinaryPrimitives.ReadUInt32LittleEndian(entry[FullDirectoryNameLengthOffset..]);
            if (nameBytes == 0 || nameBytes % sizeof(char) != 0 || nameBytes > (uint)(remaining - FullDirectoryNameOffset))
            {
                throw Malformed();
            }

            if (next != 0 && (next < FullDirectoryNameOffset + nameBytes || next % 8 != 0 || next > (uint)remaining))
            {
                throw Malformed();
            }

            var name = new string(MemoryMarshal.Cast<byte, char>(entry.Slice(FullDirectoryNameOffset, (int)nameBytes)));
            if (name is not ("." or ".."))
            {
                names.Add(name);
                if (names.Count > maxEntries)
                {
                    return names;
                }
            }

            if (next == 0)
            {
                return names;
            }

            offset += (int)next;
        }

        static InstallationFileSystemException Malformed() =>
            new(FileSystemErrorKind.Other, "A directory listing was malformed.");
    }

    public unsafe bool IsCaseSensitive()
    {
        // FILE_CASE_SENSITIVE_INFO: one ULONG of flags. A failure (also "not supported") throws, so a
        // caller that needs case-insensitive names refuses rather than guesses.
        uint flags = 0;
        if (!GetFileInformationByHandleEx(Handle, FileCaseSensitiveInfoClass, &flags, sizeof(uint)))
        {
            throw NativeFileSystem.Win32Exception(Marshal.GetLastPInvokeError(), "Querying directory case sensitivity");
        }

        return (flags & FileCsFlagCaseSensitiveDir) != 0;
    }

    public unsafe void MoveTo(ISecureDirectory destination, string name)
    {
        ArgumentNullException.ThrowIfNull(destination);
        NativeFileSystem.ValidateName(name);
        if (destination is not WindowsSecureDirectory directory)
        {
            throw new ArgumentException("The destination was not opened by this file system.", nameof(destination));
        }

        var rootOffset = IntPtr.Size;
        var lengthOffset = rootOffset + IntPtr.Size;
        var nameOffset = lengthOffset + sizeof(uint);
        var nameBytes = name.Length * sizeof(char);
        var structSize = (nameOffset + sizeof(char) + IntPtr.Size - 1) & ~(IntPtr.Size - 1);
        var size = Math.Max(structSize, nameOffset + nameBytes);
        var buffer = stackalloc long[(size + sizeof(long) - 1) / sizeof(long)];
        var bytes = (byte*)buffer;
        new Span<byte>(bytes, size).Clear();

        var added = false;
        directory.Handle.DangerousAddRef(ref added);
        try
        {
            *(nint*)(bytes + rootOffset) = directory.Handle.DangerousGetHandle();
            *(uint*)(bytes + lengthOffset) = (uint)nameBytes;
            name.AsSpan().CopyTo(new Span<char>(bytes + nameOffset, name.Length));
            IoStatusBlock io;
            var status = NtSetInformationFile(Handle, &io, bytes, (uint)size, FileRenameInformationClass);
            NativeFileSystem.ThrowIfFailed(status, "Moving a directory to", name);
        }
        finally
        {
            if (added)
            {
                directory.Handle.DangerousRelease();
            }
        }
    }

    public void Dispose()
    {
        Handle.Dispose();
        foreach (var ancestor in _ancestors)
        {
            ancestor.Dispose();
        }
    }

    private WindowsSecureDirectory OpenOrCreateDirectory(
        string name,
        uint disposition,
        uint access = HeldAccess,
        byte[]? securityDescriptor = null)
    {
        var status = NativeFileSystem.Open(
            Handle,
            name,
            access,
            HeldShare,
            disposition,
            FileDirectoryFile | FileOpenReparsePoint | FileSynchronousIoNonAlert,
            0,
            out var child,
            securityDescriptor);
        try
        {
            NativeFileSystem.ThrowIfFailed(status, disposition == FileCreate ? "Creating directory" : "Opening directory", name);
            var entry = NativeFileSystem.Describe(child);
            if (entry.IsReparsePoint)
            {
                throw new InstallationFileSystemException(
                    FileSystemErrorKind.ReparsePoint,
                    string.Create(CultureInfo.InvariantCulture, $"'{name}' is a reparse point."));
            }

            return new WindowsSecureDirectory(child, entry.Id);
        }
        catch
        {
            child.Dispose();
            throw;
        }
    }

    private WindowsSecureFile OpenOrCreateFile(
        string name,
        uint access,
        uint share,
        uint disposition,
        bool requireSingleLink = false)
    {
        var status = NativeFileSystem.Open(
            Handle,
            name,
            access,
            share,
            disposition,
            FileNonDirectoryFile | FileOpenReparsePoint | FileSynchronousIoNonAlert,
            FileAttributeNormal,
            out var child);
        try
        {
            NativeFileSystem.ThrowIfFailed(status, disposition == FileCreate ? "Creating file" : "Opening file", name);
            var entry = NativeFileSystem.Describe(child);
            if (entry.IsReparsePoint)
            {
                throw new InstallationFileSystemException(
                    FileSystemErrorKind.ReparsePoint,
                    string.Create(CultureInfo.InvariantCulture, $"'{name}' is a reparse point."));
            }

            if (entry.Kind != FileSystemEntryKind.File)
            {
                throw new InstallationFileSystemException(
                    FileSystemErrorKind.WrongKind,
                    string.Create(CultureInfo.InvariantCulture, $"'{name}' is not a regular file."));
            }

            if (requireSingleLink && entry.LinkCount != 1)
            {
                throw new InstallationFileSystemException(
                    FileSystemErrorKind.UnsupportedLocation,
                    string.Create(CultureInfo.InvariantCulture, $"'{name}' has multiple hard links."));
            }

            return new WindowsSecureFile(child);
        }
        catch
        {
            child.Dispose();
            throw;
        }
    }
}

internal sealed class WindowsSecureFile : ISecureFile
{
    private readonly SafeFileHandle _handle;

    internal WindowsSecureFile(SafeFileHandle handle) => _handle = handle;

    public FileSystemEntry Describe() => NativeFileSystem.Describe(_handle);

    public int Read(Span<byte> buffer, long fileOffset) => RandomAccess.Read(_handle, buffer, fileOffset);

    public void Write(ReadOnlySpan<byte> buffer, long fileOffset)
    {
        try
        {
            RandomAccess.Write(_handle, buffer, fileOffset);
        }
        catch (IOException exception) when ((exception.HResult & 0xFFFF) is 112 or 39)
        {
            throw new InstallationFileSystemException(FileSystemErrorKind.DiskFull, "The disk is full.", exception.HResult);
        }
    }

    public void Flush()
    {
        if (!FlushFileBuffers(_handle))
        {
            throw NativeFileSystem.Win32Exception(Marshal.GetLastPInvokeError(), "Flushing a file");
        }
    }

    public unsafe void MoveTo(ISecureDirectory destination, string name)
    {
        ArgumentNullException.ThrowIfNull(destination);
        NativeFileSystem.ValidateName(name);
        if (destination is not WindowsSecureDirectory directory)
        {
            throw new ArgumentException("The destination was not opened by this file system.", nameof(destination));
        }

        // FILE_RENAME_INFORMATION: BOOLEAN ReplaceIfExists; HANDLE RootDirectory; ULONG FileNameLength; WCHAR FileName[].
        var rootOffset = IntPtr.Size;
        var lengthOffset = rootOffset + IntPtr.Size;
        var nameOffset = lengthOffset + sizeof(uint);
        var nameBytes = name.Length * sizeof(char);
        var structSize = (nameOffset + sizeof(char) + IntPtr.Size - 1) & ~(IntPtr.Size - 1);
        var size = Math.Max(structSize, nameOffset + nameBytes);
        var buffer = stackalloc long[(size + sizeof(long) - 1) / sizeof(long)];
        var bytes = (byte*)buffer;
        new Span<byte>(bytes, size).Clear();

        var added = false;
        directory.Handle.DangerousAddRef(ref added);
        try
        {
            *(nint*)(bytes + rootOffset) = directory.Handle.DangerousGetHandle();
            *(uint*)(bytes + lengthOffset) = (uint)nameBytes;
            name.AsSpan().CopyTo(new Span<char>(bytes + nameOffset, name.Length));
            IoStatusBlock io;
            var status = NtSetInformationFile(_handle, &io, bytes, (uint)size, FileRenameInformationClass);
            NativeFileSystem.ThrowIfFailed(status, "Moving a file to", name);
        }
        finally
        {
            if (added)
            {
                directory.Handle.DangerousRelease();
            }
        }
    }

    public void Delete() => NativeFileSystem.ThrowIfFailed(NativeFileSystem.MarkForDeletion(_handle), "Deleting a file", null);

    public void Dispose() => _handle.Dispose();
}

internal static unsafe class NativeFileSystem
{
    internal const int StatusDirectoryNotEmpty = unchecked((int)0xC0000101);
    internal const int StatusNotADirectory = unchecked((int)0xC0000103);

    private const int StatusObjectNameInvalid = unchecked((int)0xC0000033);
    private const int StatusObjectNameNotFound = unchecked((int)0xC0000034);
    private const int StatusObjectNameCollision = unchecked((int)0xC0000035);
    private const int StatusObjectPathNotFound = unchecked((int)0xC000003A);
    private const int StatusAccessDenied = unchecked((int)0xC0000022);
    private const int StatusSharingViolation = unchecked((int)0xC0000043);
    private const int StatusDeletePending = unchecked((int)0xC0000056);
    private const int StatusDiskFull = unchecked((int)0xC000007F);
    private const int StatusFileIsADirectory = unchecked((int)0xC00000BA);
    private const int StatusNotSameDevice = unchecked((int)0xC00000D4);
    private const int StatusCannotDelete = unchecked((int)0xC0000121);
    private const int StatusFileDeleted = unchecked((int)0xC0000123);
    private const int StatusReparsePointEncountered = unchecked((int)0xC000050B);
    private const int StatusInvalidInfoClass = unchecked((int)0xC0000003);
    private const int StatusInvalidParameter = unchecked((int)0xC000000D);
    private const int StatusNotSupported = unchecked((int)0xC00000BB);

    private static readonly SearchValues<char> InvalidNameCharacters = SearchValues.Create(
        "\\/:*?\"<>|\0\u0001\u0002\u0003\u0004\u0005\u0006\u0007\b\t\n\u000B\f\r\u000E\u000F"
        + "\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001A\u001B\u001C\u001D\u001E\u001F");

    internal static void RequireVolumeRoot(SafeFileHandle handle)
    {
        // A SUBST drive may open a subdirectory instead of the volume root, omitting
        // ancestors from the overlap check. Only the volume-relative "\" is safe.
        char* path = stackalloc char[2];
        var length = GetFinalPathNameByHandle(handle, path, 2, VolumeNameNone);
        if (length == 0)
        {
            throw Win32Exception(Marshal.GetLastPInvokeError(), "Verifying the volume root");
        }

        if (length != 1 || path[0] != '\\')
        {
            throw new InstallationFileSystemException(
                FileSystemErrorKind.UnsupportedLocation,
                "The drive must resolve to a volume root, not a mapped subdirectory.");
        }
    }

    // The Win32 device names (as PackagePath rejects them), plus the superscript-digit ports
    // Windows also maps to devices. Compared case-insensitively on the part before the first dot.
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³"
    };

    /// <summary>
    /// Refuses anything but one ordinary name component. A device name (<c>CON</c>, <c>NUL</c>,
    /// <c>COM1.txt</c> and the like) is refused too: opened relative to a directory handle it would
    /// create a real entry that Win32 tools cannot open or delete.
    /// </summary>
    internal static void ValidateName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length is 0 or > 255
            || name is "." or ".."
            || name[0] == ' '
            || name[^1] is ' ' or '.'
            || name.AsSpan().IndexOfAny(InvalidNameCharacters) >= 0
            || IsReservedDeviceName(name))
        {
            throw new InstallationFileSystemException(
                FileSystemErrorKind.InvalidName,
                "The name is not a single valid file name component.");
        }
    }

    internal static bool IsReservedDeviceName(string name)
    {
        // Win32 ignores everything from the first dot, and spaces before it.
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        var stem = (dot >= 0 ? name[..dot] : name).TrimEnd(' ');
        return ReservedDeviceNames.Contains(stem);
    }

    internal static int Open(
        SafeFileHandle parent,
        string name,
        uint access,
        uint share,
        uint disposition,
        uint options,
        uint attributes,
        out SafeFileHandle handle,
        byte[]? securityDescriptor = null)
    {
        ValidateName(name);
        var added = false;
        parent.DangerousAddRef(ref added);
        try
        {
            fixed (char* buffer = name)
            fixed (byte* security = securityDescriptor)
            {
                var objectName = new UnicodeString
                {
                    Length = (ushort)(name.Length * sizeof(char)),
                    MaximumLength = (ushort)(name.Length * sizeof(char)),
                    Buffer = buffer
                };
                var objectAttributes = new ObjectAttributes
                {
                    Length = sizeof(ObjectAttributes),
                    RootDirectory = parent.DangerousGetHandle(),
                    ObjectName = &objectName,
                    Attributes = ObjCaseInsensitive,
                    SecurityDescriptor = security
                };
                IoStatusBlock io;
                return NtCreateFile(
                    out handle,
                    access,
                    &objectAttributes,
                    &io,
                    null,
                    attributes,
                    share,
                    disposition,
                    options,
                    null,
                    0);
            }
        }
        finally
        {
            if (added)
            {
                parent.DangerousRelease();
            }
        }
    }

    internal static FileSystemEntry Describe(SafeFileHandle handle)
    {
        FileAttributeTagInfo tag;
        FileStandardInfo standard;
        FileIdInfo id;
        Query(handle, FileAttributeTagInfoClass, &tag, (uint)sizeof(FileAttributeTagInfo));
        Query(handle, FileStandardInfoClass, &standard, (uint)sizeof(FileStandardInfo));
        Query(handle, FileIdInfoClass, &id, (uint)sizeof(FileIdInfo));
        var isDirectory = (tag.FileAttributes & FileAttributeDirectory) != 0;
        return new FileSystemEntry(
            isDirectory ? FileSystemEntryKind.Directory : FileSystemEntryKind.File,
            new FileSystemObjectId(id.VolumeSerialNumber, new UInt128(id.FileIdHigh, id.FileIdLow)),
            isDirectory ? 0 : standard.EndOfFile,
            (int)standard.NumberOfLinks,
            (tag.FileAttributes & FileAttributeReparsePoint) != 0);
    }

    /// <summary>The owner and DACL of an object opened with READ_CONTROL access.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static System.Security.AccessControl.RawSecurityDescriptor ReadOwnerAndDacl(SafeFileHandle handle)
    {
        nint descriptor;
        var error = GetSecurityInfo(
            handle,
            SeFileObject,
            OwnerSecurityInformation | DaclSecurityInformation,
            null,
            null,
            null,
            null,
            &descriptor);
        if (error != 0)
        {
            throw Win32Exception((int)error, "Reading the security descriptor");
        }

        try
        {
            // GetSecurityInfo returns a self-relative descriptor in one LocalAlloc block.
            var length = GetSecurityDescriptorLength(descriptor);
            var bytes = new byte[length];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            return new System.Security.AccessControl.RawSecurityDescriptor(bytes, 0);
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    /// <summary>
    /// Replaces the DACL of an object opened with WRITE_DAC access. A descriptor whose control has
    /// SE_DACL_PROTECTED set makes the DACL protected: nothing is inherited from the parent.
    /// </summary>
    internal static void WriteDacl(SafeFileHandle handle, byte[] securityDescriptor)
    {
        fixed (byte* descriptor = securityDescriptor)
        {
            if (!SetKernelObjectSecurity(handle, DaclSecurityInformation, descriptor))
            {
                throw Win32Exception(Marshal.GetLastPInvokeError(), "Writing the access control list");
            }
        }
    }

    internal static void SetHidden(SafeFileHandle handle)
    {
        FileAttributeTagInfo tag;
        Query(handle, FileAttributeTagInfoClass, &tag, (uint)sizeof(FileAttributeTagInfo));
        var info = new FileBasicInfo
        {
            FileAttributes = (tag.FileAttributes & ~FileAttributeNormal) | FileAttributeHidden
        };
        IoStatusBlock io;
        var status = NtSetInformationFile(
            handle,
            &io,
            &info,
            (uint)sizeof(FileBasicInfo),
            FileBasicInformationClass);
        ThrowIfFailed(status, "Setting directory attributes", null);
    }

    internal static bool IsNtfs(SafeFileHandle handle)
    {
        const int Capacity = 261;
        var fileSystemName = stackalloc char[Capacity];
        if (!GetVolumeInformationByHandle(handle, null, 0, null, null, null, fileSystemName, Capacity))
        {
            throw Win32Exception(Marshal.GetLastPInvokeError(), "Reading volume information");
        }

        return new string(fileSystemName).Equals("NTFS", StringComparison.Ordinal);
    }

    /// <summary>
    /// Marks an open file or directory for deletion with POSIX semantics, so its name is
    /// removed immediately even if another process still has it open.
    /// </summary>
    internal static int MarkForDeletion(SafeFileHandle handle)
    {
        IoStatusBlock io;
        var info = new FileDispositionInfoEx
        {
            Flags = FileDispositionDelete | FileDispositionPosixSemantics | FileDispositionIgnoreReadOnlyAttribute
        };
        var status = NtSetInformationFile(handle, &io, &info, (uint)sizeof(FileDispositionInfoEx), FileDispositionInformationExClass);
        if (status is StatusInvalidInfoClass or StatusInvalidParameter or StatusNotSupported)
        {
            byte deleteFile = 1;
            status = NtSetInformationFile(handle, &io, &deleteFile, sizeof(byte), FileDispositionInformationClass);
        }

        return status;
    }

    internal static bool IsNotFound(int status) =>
        status is StatusObjectNameNotFound or StatusObjectPathNotFound or StatusFileDeleted;

    internal static void ThrowIfFailed(int status, string operation, string? name)
    {
        if (status >= 0)
        {
            return;
        }

        var kind = status switch
        {
            StatusObjectNameNotFound or StatusObjectPathNotFound or StatusFileDeleted => FileSystemErrorKind.NotFound,
            StatusObjectNameCollision => FileSystemErrorKind.AlreadyExists,
            StatusSharingViolation or StatusDeletePending => FileSystemErrorKind.InUse,
            StatusAccessDenied or StatusCannotDelete => FileSystemErrorKind.AccessDenied,
            StatusNotADirectory or StatusFileIsADirectory => FileSystemErrorKind.WrongKind,
            StatusDirectoryNotEmpty => FileSystemErrorKind.NotEmpty,
            StatusObjectNameInvalid => FileSystemErrorKind.InvalidName,
            StatusNotSameDevice => FileSystemErrorKind.CrossVolume,
            StatusDiskFull => FileSystemErrorKind.DiskFull,
            StatusReparsePointEncountered => FileSystemErrorKind.ReparsePoint,
            _ => FileSystemErrorKind.Other
        };
        var subject = name is null ? string.Empty : $" '{name}'";
        throw new InstallationFileSystemException(
            kind,
            string.Create(CultureInfo.InvariantCulture, $"{operation}{subject} failed with status 0x{status:X8}."),
            status);
    }

    internal static InstallationFileSystemException Win32Exception(int error, string operation)
    {
        var kind = error switch
        {
            2 or 3 => FileSystemErrorKind.NotFound,
            5 => FileSystemErrorKind.AccessDenied,
            32 => FileSystemErrorKind.InUse,
            17 => FileSystemErrorKind.CrossVolume,
            39 or 112 => FileSystemErrorKind.DiskFull,
            80 or 183 => FileSystemErrorKind.AlreadyExists,
            123 => FileSystemErrorKind.InvalidName,
            145 => FileSystemErrorKind.NotEmpty,
            267 => FileSystemErrorKind.WrongKind,
            _ => FileSystemErrorKind.Other
        };
        return new InstallationFileSystemException(
            kind,
            string.Create(CultureInfo.InvariantCulture, $"{operation} failed with Windows error {error}."),
            error);
    }

    private static void Query(SafeFileHandle handle, int informationClass, void* buffer, uint size)
    {
        if (!GetFileInformationByHandleEx(handle, informationClass, buffer, size))
        {
            throw Win32Exception(Marshal.GetLastPInvokeError(), "Querying file information");
        }
    }
}
