using System.Globalization;

namespace Launcher.Core.Installations;

public enum FileSystemEntryKind
{
    File,
    Directory
}

/// <summary>The identity of a file or directory: its volume and its file ID on that volume.</summary>
public readonly record struct FileSystemObjectId(ulong VolumeSerialNumber, UInt128 FileId)
{
    public override string ToString() =>
        VolumeSerialNumber.ToString("x16", CultureInfo.InvariantCulture) + ":"
        + FileId.ToString("x32", CultureInfo.InvariantCulture);

    public static FileSystemObjectId Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length != 16 + 1 + 32 || text[16] != ':'
            || !ulong.TryParse(text.AsSpan(0, 16), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var volume)
            || !UInt128.TryParse(text.AsSpan(17), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var file))
        {
            throw new FormatException("The file system object ID is malformed.");
        }

        return new FileSystemObjectId(volume, file);
    }
}

/// <summary>What a directory entry is, read without following a reparse point.</summary>
public sealed record FileSystemEntry(
    FileSystemEntryKind Kind,
    FileSystemObjectId Id,
    long Length,
    int LinkCount,
    bool IsReparsePoint);

public enum FileSystemErrorKind
{
    NotFound,
    AlreadyExists,
    ReparsePoint,
    WrongKind,
    InUse,
    AccessDenied,
    NotEmpty,
    InvalidName,
    UnsupportedLocation,
    CrossVolume,
    DiskFull,
    /// <summary>
    /// A launcher-owned directory (the <c>.cryostation</c> installation workspace) is owned by another
    /// user, so it is not used: that user could change what the launcher stages or records there.
    /// </summary>
    ForeignOwner,
    Other
}

public sealed class InstallationFileSystemException : IOException
{
    public InstallationFileSystemException(FileSystemErrorKind kind, string message, int nativeError = 0)
        : base(message)
    {
        Kind = kind;
        NativeError = nativeError;
    }

    public FileSystemErrorKind Kind { get; }

    /// <summary>The NTSTATUS or Win32 error code, or 0 when the failure was detected without one.</summary>
    public int NativeError { get; }
}

public enum DirectoryRemovalResult
{
    Removed,
    Missing,
    NotEmpty,
    Changed
}

/// <summary>
/// File operations that resolve every name relative to an open, verified directory handle,
/// one component at a time, never following a reparse point. Names are single components.
/// </summary>
public interface IInstallationFileSystem
{
    /// <summary>
    /// Opens an existing directory by walking each component from a local fixed NTFS volume
    /// root with held, non-delete-shared handles. No component may be a reparse point.
    /// </summary>
    ISecureRootDirectory OpenRoot(string fullPath);
}

/// <summary>
/// An open directory handle. While it is open, the directory cannot be renamed or deleted,
/// so names resolved relative to it cannot be redirected by swapping an ancestor.
/// </summary>
public interface ISecureDirectory : IDisposable
{
    FileSystemObjectId Id { get; }

    /// <summary>Describes an entry without following it; <see langword="null"/> when it does not exist.</summary>
    FileSystemEntry? Inspect(string name);

    /// <summary>Marks an existing directory hidden only if its held-entry identity matches.</summary>
    void SetHiddenDirectory(string name, FileSystemObjectId expectedId);

    /// <summary>Opens an existing subdirectory; fails for a reparse point or a file.</summary>
    ISecureDirectory OpenDirectory(string name);

    /// <summary>Creates a new subdirectory; fails if the name exists in any form.</summary>
    ISecureDirectory CreateDirectory(string name);

    /// <summary>Creates a new subdirectory opened for a later handle-relative rename.</summary>
    ISecureDirectory CreateDirectoryForMove(string name);

    /// <summary>Moves this open directory to another held directory without replacing an entry.</summary>
    void MoveTo(ISecureDirectory destination, string name);

    /// <summary>
    /// Opens an existing regular file for reading and moving. Others may read it but cannot
    /// write, rename, or delete it while it is open. Fails for a reparse point or a directory.
    /// </summary>
    ISecureFile OpenFile(string name);

    /// <summary>
    /// Opens an existing regular file for reading only: the handle cannot write, move or delete
    /// the file. Others may read it but cannot write to it while it is open. Fails for a
    /// reparse point or a directory.
    /// </summary>
    ISecureFile OpenFileForRead(string name);

    /// <summary>Creates a new, exclusively opened file; fails if the name exists in any form.</summary>
    ISecureFile CreateFile(string name);

    /// <summary>
    /// Opens or creates a single-link regular file while denying rename/delete sharing.
    /// Intended to anchor path-based libraries to a verified file for the handle's lifetime.
    /// </summary>
    ISecureFile OpenOrCreateGuardFile(string name);

    /// <summary>
    /// Opens an existing single-link regular file like <see cref="OpenOrCreateGuardFile"/>, but
    /// never creates it: a missing name fails with <see cref="FileSystemErrorKind.NotFound"/>.
    /// </summary>
    ISecureFile OpenGuardFile(string name);

    /// <summary>Opens or creates a regular file with exclusive sharing for a cross-process lock.</summary>
    ISecureFile OpenOrCreateExclusiveFile(string name);

    /// <summary>Removes an empty subdirectory only if it is still the expected directory.</summary>
    DirectoryRemovalResult RemoveEmptyDirectory(string name, FileSystemObjectId expectedId);

    /// <summary>
    /// Reads the names of the directory's entries (without <c>.</c> and <c>..</c>) through this held
    /// handle, in no particular order. It reads at most <paramref name="maxEntries"/> plus one name:
    /// a result longer than <paramref name="maxEntries"/> means that the directory has more entries
    /// than the caller allows. Nothing is opened, followed or changed.
    /// </summary>
    IReadOnlyList<string> ListNames(int maxEntries);

    /// <summary>
    /// Whether this directory compares the names of its entries with letter case significant
    /// (Windows per-directory case sensitivity), read through this held handle. Nothing is opened
    /// or changed. A failed query throws; the caller decides how to refuse.
    /// </summary>
    bool IsCaseSensitive();
}

/// <summary>A directory opened from its volume root, together with every ancestor it holds open.</summary>
public interface ISecureRootDirectory : ISecureDirectory
{
    /// <summary>
    /// The identities of the held directories above this one, from the volume root down to
    /// the parent. They cannot change while this handle is open, so containment between two
    /// open roots can be decided by identity rather than by comparing path text.
    /// </summary>
    IReadOnlyList<FileSystemObjectId> AncestorIds { get; }
}

public interface ISecureFile : IDisposable
{
    /// <summary>Describes the open file itself, wherever it has been moved.</summary>
    FileSystemEntry Describe();

    int Read(Span<byte> buffer, long fileOffset);

    void Write(ReadOnlySpan<byte> buffer, long fileOffset);

    /// <summary>Flushes the file's data and metadata to the device.</summary>
    void Flush();

    /// <summary>Moves the open file into a directory on the same volume; never replaces an existing entry.</summary>
    void MoveTo(ISecureDirectory destination, string name);

    /// <summary>Deletes the open file; the entry disappears when the handle closes.</summary>
    void Delete();
}
