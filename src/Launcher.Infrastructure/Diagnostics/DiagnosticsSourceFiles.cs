using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Launcher.Infrastructure.Diagnostics;

internal enum DiagnosticsSourceProblem
{
    None,
    Missing,
    ReparsePoint,
    NotARegularFile,
    HardLinked,
    Relocated,
    Locked,
    TooLarge,
    Unreadable
}

/// <summary>
/// What identifies a folder whichever path led to it: the volume it is on and its file ID
/// there. A junction, a substituted drive and a network share of the same PC all report the
/// identity of the folder they lead to.
/// </summary>
internal readonly record struct DiagnosticsFolderIdentity(ulong VolumeSerialNumber, UInt128 FileId);

/// <param name="FinalPath">
/// The path of the opened folder without the <c>\\?\</c> prefix, every link followed; a network
/// folder has the form <c>UNC\server\share\folder</c>.
/// </param>
/// <param name="Identity">Null when the file system reports no file ID.</param>
internal sealed record DiagnosticsFolderLocation(string FinalPath, DiagnosticsFolderIdentity? Identity);

/// <summary>
/// Reads the launcher's own log and crash-report files for the diagnostics bundle. A source
/// directory is held open and must not be, or lie below, a reparse point. Each file is opened
/// without following a link, with full sharing so the active log stays writable, and is read
/// only from the handle that was checked: a regular, single-link file whose final path is
/// directly inside the held directory.
/// </summary>
internal sealed unsafe partial class DiagnosticsSourceDirectory : IDisposable
{
    private const uint GenericRead = 0x8000_0000;
    private const uint FileListDirectory = 0x0001;
    private const uint FileReadAttributes = 0x0080;
    private const uint FileShareRead = 0x1;
    private const uint FileShareWrite = 0x2;
    private const uint FileShareDelete = 0x4;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x0200_0000;
    private const uint FileFlagOpenReparsePoint = 0x0020_0000;
    private const uint FileFlagSequentialScan = 0x0800_0000;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeReparsePoint = 0x400;
    private const int FileStandardInfoClass = 1;
    private const int FileAttributeTagInfoClass = 9;
    private const int FileIdInfoClass = 18;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;

    private readonly SafeFileHandle _handle;
    private readonly string _path;
    private readonly string _finalPath;

    private DiagnosticsSourceDirectory(SafeFileHandle handle, string path, string finalPath)
    {
        _handle = handle;
        _path = path;
        _finalPath = finalPath;
    }

    /// <summary>
    /// Opens a source directory, or reports why it is not used. The directory handle denies
    /// renaming and deleting the directory until it is disposed.
    /// </summary>
    public static DiagnosticsSourceDirectory? TryOpen(string? directory, out DiagnosticsSourceProblem problem)
    {
        problem = DiagnosticsSourceProblem.Missing;
        if (string.IsNullOrWhiteSpace(directory) || !OperatingSystem.IsWindows()
            || !Path.IsPathFullyQualified(directory) || directory.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        var path = Path.GetFullPath(directory);
        if (HasLinkedAncestor(path, out var missing))
        {
            problem = DiagnosticsSourceProblem.ReparsePoint;
            return null;
        }

        if (missing)
        {
            return null;
        }

        var handle = CreateFile(
            path,
            FileListDirectory | FileReadAttributes,
            FileShareRead | FileShareWrite,
            0,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            problem = error is ErrorFileNotFound or ErrorPathNotFound
                ? DiagnosticsSourceProblem.Missing
                : DiagnosticsSourceProblem.Unreadable;
            return null;
        }

        var attributes = GetAttributes(handle);
        var finalPath = GetFinalPath(handle);
        if (attributes is null || finalPath is null)
        {
            handle.Dispose();
            problem = DiagnosticsSourceProblem.Unreadable;
            return null;
        }

        if ((attributes.Value & FileAttributeReparsePoint) != 0 || (attributes.Value & FileAttributeDirectory) == 0)
        {
            handle.Dispose();
            problem = DiagnosticsSourceProblem.ReparsePoint;
            return null;
        }

        // The handle, not the name, decides which folder was opened. A link that appeared above
        // it after the ancestors were checked, or any other alias, leads somewhere else and is refused.
        if (!IsRequestedDirectory(finalPath, path))
        {
            handle.Dispose();
            problem = DiagnosticsSourceProblem.ReparsePoint;
            return null;
        }

        problem = DiagnosticsSourceProblem.None;
        return new DiagnosticsSourceDirectory(handle, path, finalPath);
    }

    /// <summary>
    /// True when the final path of an opened folder is exactly the folder that was asked for:
    /// <c>\\?\</c> followed by the requested full path, compared without case. Anything else,
    /// including a path through a substituted drive or a short (8.3) name, fails closed.
    /// </summary>
    internal static bool IsRequestedDirectory(string finalPath, string requestedFullPath)
    {
        ArgumentNullException.ThrowIfNull(finalPath);
        ArgumentNullException.ThrowIfNull(requestedFullPath);
        const string prefix = @"\\?\";
        return finalPath.StartsWith(prefix, StringComparison.Ordinal)
            && !requestedFullPath.StartsWith(@"\\", StringComparison.Ordinal)
            && string.Equals(
                Path.TrimEndingDirectorySeparator(finalPath[prefix.Length..]),
                Path.TrimEndingDirectorySeparator(requestedFullPath),
                StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The final path of an existing folder without the <c>\\?\</c> prefix (a network folder
    /// keeps the form <c>UNC\server\share</c>), following every link on the way, or null when
    /// the folder cannot be opened. Used to compare a chosen destination with the source folders.
    /// </summary>
    internal static string? TryGetFinalDirectoryPath(string directory) => TryLocateDirectory(directory)?.FinalPath;

    /// <summary>
    /// The final path and the identity of an existing folder, following every link on the way,
    /// or null when the folder cannot be opened. The final path tells where a local path really
    /// leads; the identity also recognises a folder behind a network name of this PC, whose
    /// final path stays a network path.
    /// </summary>
    internal static DiagnosticsFolderLocation? TryLocateDirectory(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        using var handle = CreateFile(
            directory,
            FileReadAttributes,
            FileShareRead | FileShareWrite | FileShareDelete,
            0,
            OpenExisting,
            FileFlagBackupSemantics,
            0);
        if (handle.IsInvalid)
        {
            return null;
        }

        var attributes = GetAttributes(handle);
        const string prefix = @"\\?\";
        if (attributes is null
            || (attributes.Value & FileAttributeDirectory) == 0
            || GetFinalPath(handle) is not { } finalPath
            || !finalPath.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        return new DiagnosticsFolderLocation(Path.TrimEndingDirectorySeparator(finalPath[prefix.Length..]), GetIdentity(handle));
    }

    /// <summary>The names and write times of the files directly inside the directory, at most <paramref name="scanLimit"/>.</summary>
    public IReadOnlyList<(string Name, DateTime LastWriteTimeUtc)> ListFiles(int scanLimit, out bool scanLimitReached)
    {
        var files = new List<(string, DateTime)>();
        scanLimitReached = false;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Directory | FileAttributes.ReparsePoint
        };
        foreach (var file in new DirectoryInfo(_path).EnumerateFiles("*", options))
        {
            if (files.Count == scanLimit)
            {
                scanLimitReached = true;
                break;
            }

            files.Add((file.Name, file.LastWriteTimeUtc));
        }

        return files;
    }

    /// <summary>Reads one file by name, or reports why it is left out. Never follows a link.</summary>
    public byte[]? TryRead(string name, int maximumBytes, out DiagnosticsSourceProblem problem)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.AsSpan().IndexOfAny(['\\', '/', ':']) >= 0 || name is "." or "..")
        {
            problem = DiagnosticsSourceProblem.NotARegularFile;
            return null;
        }

        using var handle = CreateFile(
            Path.Combine(_path, name),
            GenericRead,
            FileShareRead | FileShareWrite | FileShareDelete,
            0,
            OpenExisting,
            FileFlagOpenReparsePoint | FileFlagSequentialScan,
            0);
        if (handle.IsInvalid)
        {
            problem = Marshal.GetLastPInvokeError() switch
            {
                ErrorFileNotFound or ErrorPathNotFound => DiagnosticsSourceProblem.Missing,
                ErrorSharingViolation or ErrorLockViolation => DiagnosticsSourceProblem.Locked,
                _ => DiagnosticsSourceProblem.Unreadable
            };
            return null;
        }

        var attributes = GetAttributes(handle);
        FileStandardInfo standard;
        if (attributes is null
            || !GetFileInformationByHandleEx(handle, FileStandardInfoClass, &standard, (uint)sizeof(FileStandardInfo)))
        {
            problem = DiagnosticsSourceProblem.Unreadable;
            return null;
        }

        if ((attributes.Value & FileAttributeReparsePoint) != 0)
        {
            problem = DiagnosticsSourceProblem.ReparsePoint;
            return null;
        }

        if ((attributes.Value & FileAttributeDirectory) != 0 || standard.Directory != 0)
        {
            problem = DiagnosticsSourceProblem.NotARegularFile;
            return null;
        }

        if (standard.NumberOfLinks != 1)
        {
            problem = DiagnosticsSourceProblem.HardLinked;
            return null;
        }

        // The handle, not the name, decides where the file really is.
        var finalPath = GetFinalPath(handle);
        if (finalPath is null
            || !string.Equals(finalPath, _finalPath.TrimEnd('\\') + @"\" + name, StringComparison.OrdinalIgnoreCase))
        {
            problem = DiagnosticsSourceProblem.Relocated;
            return null;
        }

        if (standard.EndOfFile > maximumBytes)
        {
            problem = DiagnosticsSourceProblem.TooLarge;
            return null;
        }

        try
        {
            using var stream = new FileStream(handle, FileAccess.Read, 1, isAsync: false);
            var buffer = new byte[maximumBytes + 1];
            var length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (length > maximumBytes)
            {
                // The active log grew past the limit while it was being read.
                problem = DiagnosticsSourceProblem.TooLarge;
                return null;
            }

            problem = DiagnosticsSourceProblem.None;
            return buffer.AsSpan(0, length).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A byte-range lock held by another process surfaces here, not when opening.
            problem = DiagnosticsSourceProblem.Locked;
            return null;
        }
    }

    /// <summary>True when the directory, or a folder above it, became a reparse point since it was opened.</summary>
    public bool IsStillUnlinked() => !HasLinkedAncestor(_path, out var missing) && !missing;

    public void Dispose() => _handle.Dispose();

    /// <summary>Checks the directory and every folder above it without following a link.</summary>
    private static bool HasLinkedAncestor(string path, out bool missing)
    {
        missing = false;
        var first = true;
        for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
        {
            try
            {
                if ((File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                missing |= first;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A folder that cannot be inspected is treated like a link: the source is refused.
                return true;
            }

            first = false;
        }

        return false;
    }

    private static uint? GetAttributes(SafeFileHandle handle)
    {
        FileAttributeTagInfo info;
        return GetFileInformationByHandleEx(handle, FileAttributeTagInfoClass, &info, (uint)sizeof(FileAttributeTagInfo))
            ? info.FileAttributes
            : null;
    }

    private static DiagnosticsFolderIdentity? GetIdentity(SafeFileHandle handle)
    {
        FileIdInfo info;
        if (!GetFileInformationByHandleEx(handle, FileIdInfoClass, &info, (uint)sizeof(FileIdInfo)))
        {
            return null;
        }

        // A file system without file IDs reports zero for every folder; that identifies nothing.
        var fileId = new UInt128(info.FileIdHigh, info.FileIdLow);
        return fileId == UInt128.Zero ? null : new DiagnosticsFolderIdentity(info.VolumeSerialNumber, fileId);
    }

    private static string? GetFinalPath(SafeFileHandle handle)
    {
        return FinalPathQuery.Read(buffer =>
        {
            fixed (char* pointer = buffer)
            {
                return GetFinalPathNameByHandle(handle, pointer, (uint)buffer.Length, 0);
            }
        });
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    // FILE_ID_INFO: the 64-bit volume serial number and the 128-bit file ID, low half first.
    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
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

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(
        SafeFileHandle file,
        int fileInformationClass,
        void* fileInformation,
        uint bufferSize);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static partial uint GetFinalPathNameByHandle(
        SafeFileHandle file,
        char* filePath,
        uint bufferSize,
        uint flags);
}
