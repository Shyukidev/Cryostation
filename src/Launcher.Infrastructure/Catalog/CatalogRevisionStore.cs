using System.Diagnostics;
using System.Text.Json;
using Launcher.Catalog;

namespace Launcher.Infrastructure.Catalog;

/// <summary>
/// The highest catalog revision ever accepted with a signature by one signing key, and the SHA-256
/// of that document. It is shared by every catalog source of a data folder and only ever raised:
/// a signed document with a lower revision, or the same revision with other content, is a rollback.
/// </summary>
public sealed record CatalogRevisionRecord(string KeyId, long Revision, string Sha256);

/// <summary>
/// Durable rollback records for signed catalogs, one per signing key ID, kept apart from the
/// per-URL document cache so that a damaged or deleted cache never lowers them. Callers hold
/// <see cref="AcquireLockAsync"/> while they read and write a record and the cache beside it.
/// </summary>
public interface ICatalogRevisionStore
{
    /// <summary>
    /// Takes the inter-process lock that guards the records and the catalog caches of this data
    /// folder. Throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when the lock
    /// cannot be taken within the timeout.
    /// </summary>
    Task<IDisposable> AcquireLockAsync(CancellationToken cancellationToken);

    /// <summary>Returns the record of a key, or <see langword="null"/> when there is none.</summary>
    /// <exception cref="InvalidDataException">
    /// The record is damaged; marked by <see cref="DamagedCatalogRevisionRecord"/> when the store knows when the
    /// damaged record was last written.
    /// </exception>
    /// <exception cref="IOException">
    /// The record could not be read (also when its path is not a file, or is a link or other reparse point).
    /// </exception>
    CatalogRevisionRecord? Read(string keyId);

    /// <summary>
    /// Whether a record of the key is present, valid or not, without taking the lock or parsing it. Records
    /// are only ever replaced by an atomic rename and never removed by the launcher, so a lock-free probe
    /// sees either the old or the new file. Throws <see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/> when that cannot be determined; callers fail closed. Every
    /// implementation (also a test wrapper) must answer it consistently with <see cref="Read"/>: whenever
    /// <see cref="Read"/> returns <see langword="null"/>, this returns <see langword="false"/>, and wherever
    /// it returns <see langword="false"/>, <see cref="Read"/> returns <see langword="null"/>.
    /// </summary>
    bool Exists(string keyId);

    /// <summary>Replaces the record of <see cref="CatalogRevisionRecord.KeyId"/> durably.</summary>
    void Write(CatalogRevisionRecord record);
}

/// <summary>
/// Marks the <see cref="InvalidDataException"/> of a damaged revision record with the time its file was last
/// written (UTC), read from the open file. The catalog service uses that time to bound the repair of a retiring
/// key's damaged record: only a signature issued after it (within the allowed clock skew) may replace the record
/// on its own (security review 2026-12-08 follow-up, L1). <see cref="InvalidDataException"/> is sealed, so the time
/// travels in <see cref="Exception.Data"/>; an exception without it means "unknown", which never allows a repair
/// by issue time.
/// </summary>
public static class DamagedCatalogRevisionRecord
{
    private const string LastWriteTimeKey = "Cryostation.CatalogRevisionRecord.LastWriteTimeUtc";

    /// <summary>Creates the exception for a damaged record last written at <paramref name="lastWriteTimeUtc"/>.</summary>
    public static InvalidDataException Create(string message, DateTimeOffset lastWriteTimeUtc, Exception? innerException = null)
    {
        var exception = new InvalidDataException(message, innerException);
        exception.Data[LastWriteTimeKey] = lastWriteTimeUtc.ToUniversalTime();
        return exception;
    }

    /// <summary>When the damaged record's file was last written, or <see langword="null"/> when unknown.</summary>
    public static DateTimeOffset? LastWriteTimeOf(InvalidDataException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Data[LastWriteTimeKey] is DateTimeOffset written ? written : null;
    }
}

/// <summary>Records that last for the session only; for tests and sources without a data folder.</summary>
public sealed class InMemoryCatalogRevisionStore : ICatalogRevisionStore
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, CatalogRevisionRecord> _records = new(StringComparer.Ordinal);

    public Task<IDisposable> AcquireLockAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IDisposable>(NoLock.Instance);

    public CatalogRevisionRecord? Read(string keyId)
    {
        lock (_sync)
        {
            return _records.GetValueOrDefault(keyId);
        }
    }

    public bool Exists(string keyId)
    {
        lock (_sync)
        {
            return _records.ContainsKey(keyId);
        }
    }

    public void Write(CatalogRevisionRecord record)
    {
        FileCatalogRevisionStore.Validate(record);
        lock (_sync)
        {
            _records[record.KeyId] = record;
        }
    }

    private sealed class NoLock : IDisposable
    {
        public static NoLock Instance { get; } = new();

        public void Dispose()
        {
        }
    }
}

/// <summary>
/// Stores each record as <c>&lt;root&gt;\signed-revisions\&lt;keyId&gt;.json</c>, replaced atomically,
/// and serialises access across launcher processes with an exclusively opened
/// <c>&lt;root&gt;\catalog.lock</c>. The root is the catalog cache root of a data folder, so all
/// catalog URLs of that folder share one record per key.
/// </summary>
public sealed class FileCatalogRevisionStore : ICatalogRevisionStore
{
    public const int RecordVersion = 1;
    public const int MaxRecordBytes = 4 * 1024;
    public const string LockFileName = "catalog.lock";
    public const string RecordDirectoryName = "signed-revisions";

    private const string TemporarySuffix = ".tmp";
    private static readonly string[] RecordProperties = ["version", "keyId", "revision", "sha256"];

    private readonly string _root;
    private readonly TimeSpan _lockTimeout;
    private readonly TimeSpan _lockRetryDelay;

    public FileCatalogRevisionStore(string root, TimeSpan? lockTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (!Path.IsPathFullyQualified(root))
        {
            throw new ArgumentException("The catalog root must be a fully qualified path.", nameof(root));
        }

        _root = Path.GetFullPath(root);
        _lockTimeout = lockTimeout ?? TimeSpan.FromSeconds(15);
        _lockRetryDelay = TimeSpan.FromMilliseconds(25);
    }

    private string RecordDirectory => Path.Combine(_root, RecordDirectoryName);

    public async Task<IDisposable> AcquireLockAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, LockFileName);

        // A monotonic clock: a wall-clock change (time sync, manual change) neither ends the wait early
        // nor extends it.
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                // FileShare.None: any other launcher process that holds the lock makes this open fail
                // with a sharing violation until it closes its handle (also when it exits or crashes).
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                && Stopwatch.GetElapsedTime(started) < _lockTimeout)
            {
                // Access denied is retried like a sharing violation: Windows also reports it while another
                // process's handle to the lock file is being closed and the file is pending deletion
                // (for example by a scanner). A lasting denial still fails once the timeout has passed.
                await Task.Delay(_lockRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Reads the record (security review 2026-12-08, L1): only a missing file or folder means "no
    /// record". <see cref="File.Exists"/> would also answer false for access denied or a path that is a
    /// folder, which would silently un-retire a key; those are storage failures (<see cref="IOException"/>).
    /// </summary>
    /// <remarks>
    /// Security review 2026-12-08 follow-up, L3: the record path is probed first with
    /// <see cref="File.GetAttributes(string)"/>, which does not follow links, exactly like <see cref="Exists"/>. A
    /// link or other reparse point at the record path (also a dangling one, which a plain open would report as
    /// "not found") is refused with <see cref="IOException"/>, and "no record" is answered only when nothing at
    /// all is at the path, so <see cref="Read"/> and <see cref="Exists"/> never disagree. The launcher itself only
    /// ever writes plain files there.
    /// </remarks>
    public CatalogRevisionRecord? Read(string keyId)
    {
        var path = PathFor(keyId);
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            ThrowIfLinkInPlaceOfRecord(path);
            return null;
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new IOException("A catalog revision record could not be examined: access is denied.", exception);
        }

        if (attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException("A catalog revision record's path is a link or another reparse point, not a record file.");
        }

        if (attributes.HasFlag(FileAttributes.Directory))
        {
            throw new IOException("A catalog revision record's path is a folder, not a record file.");
        }

        FileStream opened;
        try
        {
            opened = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // Records are replaced by an atomic rename and never removed by the launcher: a record that vanished
            // between the probe and the open was moved by something else. Fail closed; the next load reads again.
            throw new IOException("A catalog revision record disappeared while it was being read.", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new IOException("A catalog revision record could not be opened: access is denied or its path is not a file.", exception);
        }

        byte[] bytes;
        DateTimeOffset lastWrite;
        using (var stream = opened)
        {
            lastWrite = new DateTimeOffset(File.GetLastWriteTimeUtc(stream.SafeFileHandle), TimeSpan.Zero);
            if (stream.Length > MaxRecordBytes)
            {
                throw DamagedCatalogRevisionRecord.Create("A catalog revision record exceeds its size limit.", lastWrite);
            }

            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }

        CatalogRevisionRecord record;
        try
        {
            record = Parse(bytes);
        }
        catch (InvalidDataException exception)
        {
            throw DamagedCatalogRevisionRecord.Create(exception.Message, lastWrite, exception);
        }

        if (!string.Equals(record.KeyId, keyId, StringComparison.Ordinal))
        {
            throw DamagedCatalogRevisionRecord.Create("A catalog revision record names another key.", lastWrite);
        }

        return record;
    }

    /// <summary>
    /// Probes the record path without opening the file, so it never conflicts with the atomic replace of a
    /// writer. A folder, or a link (also a dangling one), at the path counts as present (it is not "no record").
    /// </summary>
    public bool Exists(string keyId)
    {
        var path = PathFor(keyId);
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            ThrowIfLinkInPlaceOfRecord(path);
            return false;
        }
    }

    /// <summary>
    /// Called when nothing was found at <paramref name="path"/>. Throws <see cref="IOException"/> when a link is
    /// there after all (a second probe that reads the link itself), or when the record folder is a link or other
    /// reparse point (a dangling one hides every record): the launcher creates neither, so neither may be read as
    /// "no record", which would un-retire a key.
    /// </summary>
    private void ThrowIfLinkInPlaceOfRecord(string path)
    {
        if (LinkTargetOf(new FileInfo(path)) is not null)
        {
            throw new IOException("A catalog revision record's path is a link whose target is missing.");
        }

        FileAttributes folder;
        try
        {
            folder = File.GetAttributes(RecordDirectory);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return;
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new IOException("The catalog revision record folder could not be examined: access is denied.", exception);
        }

        if (folder.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException("The catalog revision record folder is a link or another reparse point.");
        }
    }

    private static string? LinkTargetOf(FileSystemInfo info)
    {
        try
        {
            return info.LinkTarget;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new IOException("A catalog revision record's path could not be examined: access is denied.", exception);
        }
    }

    public void Write(CatalogRevisionRecord record)
    {
        Validate(record);
        Directory.CreateDirectory(RecordDirectory);
        var path = PathFor(record.KeyId);
        var temporary = path + TemporarySuffix;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(Serialize(record));
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The next write replaces it.
            }

            throw;
        }
    }

    internal static void Validate(CatalogRevisionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!CatalogSignatures.IsValidKeyId(record.KeyId)
            || record.Revision is < 1 or > CatalogLimits.MaxRevision
            || !IsSha256(record.Sha256))
        {
            throw new ArgumentException("The catalog revision record is not valid.", nameof(record));
        }
    }

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private static byte[] Serialize(CatalogRevisionRecord record)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", RecordVersion);
            writer.WriteString("keyId", record.KeyId);
            writer.WriteNumber("revision", record.Revision);
            writer.WriteString("sha256", record.Sha256);
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static CatalogRevisionRecord Parse(byte[] utf8Json)
    {
        try
        {
            using var document = JsonDocument.Parse(utf8Json, new JsonDocumentOptions { MaxDepth = 2 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw Invalid();
            }

            var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!RecordProperties.Contains(property.Name, StringComparer.Ordinal) || !properties.TryAdd(property.Name, property.Value))
                {
                    throw Invalid();
                }
            }

            if (properties.Count != RecordProperties.Length
                || properties["version"].ValueKind != JsonValueKind.Number
                || !properties["version"].TryGetInt32(out var version)
                || version != RecordVersion
                || properties["keyId"].ValueKind != JsonValueKind.String
                || properties["sha256"].ValueKind != JsonValueKind.String
                || properties["revision"].ValueKind != JsonValueKind.Number
                || !properties["revision"].TryGetInt64(out var revision)
                || revision is < 1 or > CatalogLimits.MaxRevision)
            {
                throw Invalid();
            }

            var keyId = properties["keyId"].GetString();
            var sha256 = properties["sha256"].GetString();
            if (!CatalogSignatures.IsValidKeyId(keyId) || !IsSha256(sha256))
            {
                throw Invalid();
            }

            return new CatalogRevisionRecord(keyId!, revision, sha256!);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("A catalog revision record is not valid JSON.", exception);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidDataException("A catalog revision record contains invalid Unicode.", exception);
        }
    }

    private string PathFor(string keyId)
    {
        // Key IDs are lowercase letters, digits and hyphens only, so they are safe file names.
        if (!CatalogSignatures.IsValidKeyId(keyId))
        {
            throw new ArgumentException("The key ID is not valid.", nameof(keyId));
        }

        return Path.Combine(RecordDirectory, keyId + ".json");
    }

    private static InvalidDataException Invalid() => new("A catalog revision record is malformed.");
}
