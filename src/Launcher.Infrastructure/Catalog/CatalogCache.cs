using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Launcher.Catalog;

namespace Launcher.Infrastructure.Catalog;

/// <summary>
/// A catalog document as last accepted, with the state needed for conditional requests
/// and rollback protection. <see cref="Sha256"/> is the lowercase hex hash of
/// <see cref="Document"/>. <see cref="Signature"/> is the detached signature document that
/// was accepted with it, if any; once a source was signed, an unsigned document is refused.
/// </summary>
public sealed record CatalogCacheEntry(
    byte[] Document,
    string Sha256,
    long Revision,
    string? ETag,
    DateTimeOffset RetrievedAt,
    byte[]? Signature = null);

/// <summary>Storage for the last accepted catalog. Callers validate what they read.</summary>
public interface ICatalogCache
{
    /// <summary>Returns the cached entry, or <see langword="null"/> when nothing is cached.</summary>
    /// <exception cref="InvalidDataException">The cache is incomplete or malformed.</exception>
    /// <exception cref="IOException">The cache could not be read.</exception>
    CatalogCacheEntry? Read();

    void Write(CatalogCacheEntry entry);

    void Delete();
}

/// <summary>A cache that lasts for the session only; used for development fixtures.</summary>
public sealed class InMemoryCatalogCache : ICatalogCache
{
    private readonly Lock _sync = new();
    private CatalogCacheEntry? _entry;

    public CatalogCacheEntry? Read()
    {
        lock (_sync)
        {
            return _entry;
        }
    }

    public void Write(CatalogCacheEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_sync)
        {
            _entry = entry;
        }
    }

    public void Delete()
    {
        lock (_sync)
        {
            _entry = null;
        }
    }
}

/// <summary>
/// Stores the catalog and its state as one file, <c>entry.json</c>, in a launcher-owned directory,
/// replaced atomically (security review 2026-12-07, variant V10): a crash or failure during a write
/// leaves either the previous entry or the new one, never a document beside another document's state,
/// so a write can no longer make the next start discard the cache. Caches written by earlier builds as
/// <c>catalog.json</c> plus <c>state.json</c> are still read while no <c>entry.json</c> exists; the next
/// write replaces them.
/// </summary>
public sealed class FileCatalogCache : ICatalogCache
{
    /// <summary>The version of the state in a legacy <c>state.json</c> written by the last build that used it.</summary>
    public const int StateVersion = 2;

    /// <summary>The version of <c>entry.json</c>: the version 2 state plus the base64 <c>document</c>.</summary>
    public const int EntryVersion = 3;

    public const int MaxStateBytes = 16 * 1024;
    public const int MaxETagLength = 256;

    /// <summary>The single file that holds the document and its state.</summary>
    public const string EntryFileName = "entry.json";

    private const string DocumentFileName = "catalog.json";
    private const string StateFileName = "state.json";
    private const string TemporarySuffix = ".tmp";

    /// <summary>The state limit plus the base64 form of the largest document.</summary>
    private const int MaxEntryBytes = MaxStateBytes + ((CatalogLimits.MaxDocumentBytes + 2) / 3 * 4);

    private static readonly string[] StateProperties = ["version", "sha256", "revision", "etag", "retrievedAt", "signature"];

    private readonly string _directory;

    public FileCatalogCache(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Path.IsPathFullyQualified(directory))
        {
            throw new ArgumentException("The cache directory must be a fully qualified path.", nameof(directory));
        }

        _directory = Path.GetFullPath(directory);
    }

    private string DocumentPath => Path.Combine(_directory, DocumentFileName);

    private string StatePath => Path.Combine(_directory, StateFileName);

    private string EntryPath => Path.Combine(_directory, EntryFileName);

    /// <summary>
    /// The cache directory for a catalog URL: a hash of the URL, so the URL itself is never
    /// written to disk and different sources never share state.
    /// </summary>
    public static string DirectoryFor(string root, Uri catalogUri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(catalogUri);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(catalogUri.AbsoluteUri));
        return Path.Combine(root, Convert.ToHexStringLower(hash)[..16]);
    }

    public CatalogCacheEntry? Read()
    {
        if (File.Exists(EntryPath))
        {
            return ReadEntry(ReadBounded(EntryPath, MaxEntryBytes));
        }

        // A cache written by an earlier build: two files.
        var documentExists = File.Exists(DocumentPath);
        var stateExists = File.Exists(StatePath);
        if (!documentExists && !stateExists)
        {
            return null;
        }

        if (!documentExists || !stateExists)
        {
            throw new InvalidDataException("The catalog cache is incomplete.");
        }

        var state = ReadState(ReadBounded(StatePath, MaxStateBytes));
        var document = ReadBounded(DocumentPath, CatalogLimits.MaxDocumentBytes);
        return new CatalogCacheEntry(document, state.Sha256, state.Revision, state.ETag, state.RetrievedAt, state.Signature);
    }

    public void Write(CatalogCacheEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Document.Length > CatalogLimits.MaxDocumentBytes
            || entry.Signature is { Length: > CatalogSignatures.MaxDocumentBytes })
        {
            throw new ArgumentException("The catalog document or signature exceeds the size limit.", nameof(entry));
        }

        Directory.CreateDirectory(_directory);
        WriteAtomically(EntryPath, SerializeEntry(entry));

        // The entry file is read first, so legacy files left behind by a failure here are never used.
        foreach (var legacy in new[] { StatePath, DocumentPath, StatePath + TemporarySuffix, DocumentPath + TemporarySuffix })
        {
            try
            {
                File.Delete(legacy);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Shadowed by the entry file; the next write or delete removes it.
            }
        }
    }

    public void Delete()
    {
        if (!Directory.Exists(_directory))
        {
            return;
        }

        foreach (var path in new[] { EntryPath, EntryPath + TemporarySuffix, StatePath, DocumentPath, StatePath + TemporarySuffix, DocumentPath + TemporarySuffix })
        {
            File.Delete(path);
        }
    }

    private static byte[] ReadBounded(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > maxBytes)
        {
            throw new InvalidDataException("A catalog cache file exceeds its size limit.");
        }

        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static void WriteAtomically(string path, byte[] content)
    {
        var temporary = path + TemporarySuffix;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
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

    private static byte[] SerializeEntry(CatalogCacheEntry entry)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", EntryVersion);
            writer.WriteString("sha256", entry.Sha256);
            writer.WriteNumber("revision", entry.Revision);
            if (entry.ETag is null)
            {
                writer.WriteNull("etag");
            }
            else
            {
                writer.WriteString("etag", entry.ETag);
            }

            writer.WriteString("retrievedAt", entry.RetrievedAt.ToString("O", CultureInfo.InvariantCulture));
            if (entry.Signature is null)
            {
                writer.WriteNull("signature");
            }
            else
            {
                writer.WriteBase64String("signature", entry.Signature);
            }

            writer.WriteBase64String("document", entry.Document);
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>Reads <c>entry.json</c>: the version 3 state with the document in <c>document</c>.</summary>
    private static CatalogCacheEntry ReadEntry(byte[] utf8Json)
    {
        try
        {
            using var json = JsonDocument.Parse(utf8Json, new JsonDocumentOptions { MaxDepth = 4 });
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("version", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var number)
                || number != EntryVersion)
            {
                throw new InvalidDataException("The catalog cache entry is malformed.");
            }

            byte[]? document = null;
            foreach (var property in json.RootElement.EnumerateObject())
            {
                if (property.NameEquals("document"))
                {
                    if (document is not null
                        || property.Value.ValueKind != JsonValueKind.String
                        || !property.Value.TryGetBytesFromBase64(out document)
                        || document.Length > CatalogLimits.MaxDocumentBytes)
                    {
                        throw new InvalidDataException("The catalog cache entry is malformed.");
                    }
                }
            }

            if (document is null)
            {
                throw new InvalidDataException("The catalog cache entry has no document.");
            }

            var state = ReadState(json.RootElement, EntryVersion);
            return new CatalogCacheEntry(document, state.Sha256, state.Revision, state.ETag, state.RetrievedAt, state.Signature);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The catalog cache entry is not valid JSON.", exception);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidDataException("The catalog cache entry contains invalid Unicode.", exception);
        }
    }

    private static CacheState ReadState(byte[] utf8Json)
    {
        try
        {
            using var document = JsonDocument.Parse(utf8Json, new JsonDocumentOptions { MaxDepth = 4 });
            return ReadState(document.RootElement, null);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The catalog cache state is not valid JSON.", exception);
        }
        catch (InvalidOperationException exception)
        {
            // Names and strings are decoded only when read, so invalid UTF-8 or an unpaired
            // surrogate escape fails here rather than in Parse.
            throw new InvalidDataException("The catalog cache state contains invalid Unicode.", exception);
        }
    }

    /// <summary>
    /// Validates the state properties of <paramref name="root"/>: a legacy <c>state.json</c> (version 1 or 2,
    /// <paramref name="entryVersion"/> null) or an <c>entry.json</c> (version 3, which also has <c>document</c>).
    /// </summary>
    private static CacheState ReadState(JsonElement root, int? entryVersion)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Invalid();
        }

        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (entryVersion is not null && property.NameEquals("document"))
            {
                continue;
            }

            if (!StateProperties.Contains(property.Name, StringComparer.Ordinal)
                || !properties.TryAdd(property.Name, property.Value))
            {
                throw Invalid();
            }
        }

        // Version 1 predates signatures and has no "signature" property; version 3 is the entry file.
        if (!properties.TryGetValue("version", out var versionElement)
            || versionElement.ValueKind != JsonValueKind.Number
            || !versionElement.TryGetInt32(out var version)
            || (entryVersion is { } expected ? version != expected : version is not (1 or StateVersion))
            || properties.Count != (version == 1 ? StateProperties.Length - 1 : StateProperties.Length)
            || (version == 1 && properties.ContainsKey("signature"))
            || properties["revision"].ValueKind != JsonValueKind.Number
            || !properties["revision"].TryGetInt64(out var revision)
            || revision < 1
            || properties["sha256"].ValueKind != JsonValueKind.String
            || properties["retrievedAt"].ValueKind != JsonValueKind.String
            || properties["etag"].ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
        {
            throw Invalid();
        }

        var sha256 = properties["sha256"].GetString()!;
        if (sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigitLower))
        {
            throw Invalid();
        }

        var etag = properties["etag"].GetString();
        if (etag is { Length: 0 or > MaxETagLength })
        {
            throw Invalid();
        }

        if (!DateTimeOffset.TryParseExact(
                properties["retrievedAt"].GetString(),
                "O",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var retrievedAt))
        {
            throw Invalid();
        }

        byte[]? signature = null;
        if (version != 1)
        {
            var signatureElement = properties["signature"];
            if (signatureElement.ValueKind == JsonValueKind.String)
            {
                if (!signatureElement.TryGetBytesFromBase64(out signature)
                    || signature.Length is 0 or > CatalogSignatures.MaxDocumentBytes)
                {
                    throw Invalid();
                }
            }
            else if (signatureElement.ValueKind != JsonValueKind.Null)
            {
                throw Invalid();
            }
        }

        return new CacheState(sha256, revision, etag, retrievedAt, signature);
    }

    private static InvalidDataException Invalid() => new("The catalog cache state is malformed.");

    private readonly record struct CacheState(string Sha256, long Revision, string? ETag, DateTimeOffset RetrievedAt, byte[]? Signature);
}
