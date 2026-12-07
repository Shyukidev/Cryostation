using System.Text;
using Launcher.Catalog;
using Launcher.Infrastructure.Catalog;

namespace Launcher.Infrastructure.Tests;

public sealed class CatalogCacheTests
{
    private const string DocumentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static readonly DateTimeOffset RetrievedAt = new(2026, 11, 1, 12, 30, 15, TimeSpan.FromHours(2));

    // Property names with their values as raw JSON text.
    private static readonly (string Name, string Value)[] ValidState =
    [
        ("version", "1"),
        ("sha256", $"\"{DocumentHash}\""),
        ("revision", "7"),
        ("etag", "\"\\\"v1\\\"\""),
        ("retrievedAt", "\"2026-11-01T12:30:15.0000000+02:00\"")
    ];

    public static TheoryData<string> MalformedStates => new()
    {
        string.Empty,
        "{",
        "null",
        "[]",
        "\"state\"",
        "{}",
        State(("version", null)),
        State(("sha256", null)),
        State(("revision", null)),
        State(("etag", null)),
        State(("retrievedAt", null)),
        State(("unexpected", "1")),
        "{\"version\":1," + State()[1..],
        State(("version", "2")),
        State(("version", "0")),
        State(("version", "1.0")),
        State(("version", "4294967297")),
        State(("version", "\"1\"")),
        State(("version", "null")),
        State(("version", "true")),
        State(("revision", "0")),
        State(("revision", "-1")),
        State(("revision", "1.5")),
        State(("revision", "9223372036854775808")),
        State(("revision", "\"7\"")),
        State(("revision", "null")),
        State(("revision", "true")),
        State(("sha256", $"\"{DocumentHash[..63]}\"")),
        State(("sha256", $"\"{DocumentHash}0\"")),
        State(("sha256", $"\"{DocumentHash.ToUpperInvariant()}\"")),
        State(("sha256", $"\"g{DocumentHash[1..]}\"")),
        State(("sha256", "1")),
        State(("sha256", "null")),
        State(("sha256", "\"\\uD800\"")),
        State(("etag", "\"\"")),
        State(("etag", $"\"{new string('a', FileCatalogCache.MaxETagLength + 1)}\"")),
        State(("etag", "1")),
        State(("etag", "\"\\uD800\"")),
        State(("etag", "[[[[[[\"deep\"]]]]]]")),
        State(("retrievedAt", "\"2026-11-01\"")),
        State(("retrievedAt", "\"not a time\"")),
        State(("retrievedAt", "\"\"")),
        State(("retrievedAt", "0")),
        State(("retrievedAt", "null")),
        State(("retrievedAt", "\"\\uD800\"")),
        State(("\\uD800", "1")),
        State(("version", "1"), ("signature", "null")),
        State(("version", "2"), ("signature", "1")),
        State(("version", "2"), ("signature", "\"\"")),
        State(("version", "2"), ("signature", "\"not base64!\"")),
        State(("version", "2"), ("signature", "{}")),
        State(("version", "2"), ("signature", $"\"{Convert.ToBase64String(new byte[CatalogSignatures.MaxDocumentBytes + 1])}\""))
    };

    // Each '#' is replaced by the byte 0xFF, which is never valid UTF-8.
    public static TheoryData<string> StatesWithInvalidUtf8 => new()
    {
        State(("etag", "\"#\"")),
        State(("sha256", "\"#\"")),
        State(("retrievedAt", "\"#\"")),
        State(("#", "1"))
    };

    [Fact]
    public void ReturnsNothingWhenNothingIsCached()
    {
        using var temp = new TemporaryDirectory();
        var directory = Path.Combine(temp.Path, "cache");

        Assert.Null(new FileCatalogCache(directory).Read());
        Assert.False(Directory.Exists(directory));
    }

    [Theory]
    [InlineData("\"v1\"")]
    [InlineData("W/\"weak\"")]
    [InlineData(null)]
    public void ReadsBackWhatItWrote(string? etag)
    {
        using var temp = new TemporaryDirectory();
        var directory = Path.Combine(temp.Path, "cache");
        var cache = new FileCatalogCache(directory);
        var document = TestFixtures.CatalogBytes();
        var entry = new CatalogCacheEntry(document, TestFixtures.Sha256(document), 7, etag, RetrievedAt);

        cache.Write(entry);
        var read = cache.Read();

        Assert.NotNull(read);
        Assert.Equal(document, read.Document);
        Assert.Equal(entry.Sha256, read.Sha256);
        Assert.Equal(7, read.Revision);
        Assert.Equal(etag, read.ETag);
        Assert.Equal(RetrievedAt, read.RetrievedAt);
        Assert.Equal(RetrievedAt.Offset, read.RetrievedAt.Offset);
        string[] files = [FileCatalogCache.EntryFileName];
        Assert.Equal(files, FileNames(directory));
    }

    [Fact]
    public void AcceptsTheStatePropertiesInAnyOrder()
    {
        using var temp = new TemporaryDirectory();
        var reversed = "{" + string.Join(",", ValidState.Reverse().Select(property => $"\"{property.Name}\":{property.Value}")) + "}";
        WriteRaw(temp.Path, Encoding.UTF8.GetBytes(reversed));

        var read = new FileCatalogCache(temp.Path).Read();

        Assert.NotNull(read);
        Assert.Equal(DocumentHash, read.Sha256);
        Assert.Equal(7, read.Revision);
        Assert.Equal("\"v1\"", read.ETag);
        Assert.Equal(RetrievedAt, read.RetrievedAt);
    }

    [Fact]
    public void KeepsTheCatalogUrlOffTheDisk()
    {
        using var temp = new TemporaryDirectory();
        var uri = new Uri("https://catalog.example.test/private-path/catalog.json?token=hidden-query");
        var document = TestFixtures.CatalogBytes();
        new FileCatalogCache(FileCatalogCache.DirectoryFor(temp.Path, uri))
            .Write(new CatalogCacheEntry(
                document, TestFixtures.Sha256(document), TestFixtures.Revision(document), "\"v1\"", RetrievedAt));

        var entries = Directory.EnumerateFileSystemEntries(temp.Path, "*", SearchOption.AllDirectories).ToArray();

        // The hashed directory and the single entry file.
        Assert.Equal(2, entries.Length);
        foreach (var path in entries)
        {
            var name = Path.GetRelativePath(temp.Path, path);
            var content = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
            foreach (var secret in new[] { "catalog.example.test", "private-path", "hidden-query" })
            {
                Assert.DoesNotContain(secret, name, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(secret, content, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void NamesEachCacheDirectoryAfterAHashOfItsUrl()
    {
        var root = Path.Combine(Path.GetTempPath(), "catalog-cache-root");
        var directory = FileCatalogCache.DirectoryFor(root, new Uri("https://catalog.example.test/catalog.json"));

        Assert.Equal(root, Path.GetDirectoryName(directory));
        var name = Path.GetFileName(directory);
        Assert.Equal(16, name.Length);
        Assert.True(name.All(char.IsAsciiHexDigitLower), name);
        Assert.Equal(directory, FileCatalogCache.DirectoryFor(root, new Uri("https://catalog.example.test/catalog.json")));
        Assert.Equal(directory, FileCatalogCache.DirectoryFor(root, new Uri("HTTPS://CATALOG.EXAMPLE.TEST/catalog.json")));
        Assert.NotEqual(directory, FileCatalogCache.DirectoryFor(root, new Uri("https://catalog.example.test/catalog.json?channel=beta")));
        Assert.NotEqual(directory, FileCatalogCache.DirectoryFor(root, new Uri("https://mirror.example.test/catalog.json")));
    }

    [Fact]
    public void DirectoryForRequiresARootAndAUrl()
    {
        var uri = new Uri("https://catalog.example.test/catalog.json");

        Assert.Throws<ArgumentNullException>(() => FileCatalogCache.DirectoryFor(null!, uri));
        Assert.Throws<ArgumentException>(() => FileCatalogCache.DirectoryFor(" ", uri));
        Assert.Throws<ArgumentNullException>(() => FileCatalogCache.DirectoryFor(Path.GetTempPath(), null!));
    }

    [Theory]
    [InlineData("cache")]
    [InlineData("relative\\cache")]
    [InlineData("\\cache")]
    [InlineData("C:cache")]
    [InlineData(" ")]
    public void RequiresAFullyQualifiedDirectory(string directory)
    {
        Assert.Throws<ArgumentException>(() => new FileCatalogCache(directory));
    }

    [Fact]
    public void RequiresADirectory()
    {
        Assert.Throws<ArgumentNullException>(() => new FileCatalogCache(null!));
    }

    [Theory]
    [InlineData("catalog.json")]
    [InlineData("state.json")]
    public void RejectsAnIncompleteCache(string presentFile)
    {
        using var temp = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(temp.Path, presentFile), "{}");

        Assert.Throws<InvalidDataException>(() => new FileCatalogCache(temp.Path).Read());
    }

    [Theory]
    [MemberData(nameof(MalformedStates))]
    public void RejectsAMalformedState(string state)
    {
        using var temp = new TemporaryDirectory();
        WriteRaw(temp.Path, Encoding.UTF8.GetBytes(state));

        Assert.Throws<InvalidDataException>(() => new FileCatalogCache(temp.Path).Read());
    }

    [Theory]
    [MemberData(nameof(StatesWithInvalidUtf8))]
    public void RejectsAStateThatIsNotValidUtf8(string state)
    {
        using var temp = new TemporaryDirectory();
        var bytes = Encoding.UTF8.GetBytes(state);
        bytes[Array.IndexOf(bytes, (byte)'#')] = 0xFF;
        WriteRaw(temp.Path, bytes);

        Assert.Throws<InvalidDataException>(() => new FileCatalogCache(temp.Path).Read());
    }

    [Fact]
    public void AcceptsAStateAtTheSizeLimitButNotLarger()
    {
        using var temp = new TemporaryDirectory();
        var state = State();
        var atLimit = state + new string(' ', FileCatalogCache.MaxStateBytes - state.Length);

        WriteRaw(temp.Path, Encoding.UTF8.GetBytes(atLimit));
        Assert.NotNull(new FileCatalogCache(temp.Path).Read());

        WriteRaw(temp.Path, Encoding.UTF8.GetBytes(atLimit + " "));
        Assert.Throws<InvalidDataException>(() => new FileCatalogCache(temp.Path).Read());
    }

    [Fact]
    public void AcceptsADocumentAtTheSizeLimitButNotLarger()
    {
        using var temp = new TemporaryDirectory();
        var state = Encoding.UTF8.GetBytes(State());

        WriteRaw(temp.Path, state, new byte[CatalogLimits.MaxDocumentBytes]);
        Assert.Equal(CatalogLimits.MaxDocumentBytes, new FileCatalogCache(temp.Path).Read()!.Document.Length);

        WriteRaw(temp.Path, state, new byte[CatalogLimits.MaxDocumentBytes + 1]);
        Assert.Throws<InvalidDataException>(() => new FileCatalogCache(temp.Path).Read());
    }

    [Fact]
    public void RefusesToWriteAnOversizedDocument()
    {
        using var temp = new TemporaryDirectory();
        var directory = Path.Combine(temp.Path, "cache");
        var entry = new CatalogCacheEntry(new byte[CatalogLimits.MaxDocumentBytes + 1], DocumentHash, 1, null, RetrievedAt);

        Assert.Throws<ArgumentException>(() => new FileCatalogCache(directory).Write(entry));
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void ReadsBackASignatureAndRefusesAnOversizedOne()
    {
        using var temp = new TemporaryDirectory();
        var cache = new FileCatalogCache(temp.Path);
        var document = TestFixtures.CatalogBytes();
        byte[] signature = [.. "{\"signature\":true}\n"u8];

        cache.Write(new CatalogCacheEntry(
            document, TestFixtures.Sha256(document), TestFixtures.Revision(document), null, RetrievedAt, signature));

        Assert.Equal(signature, cache.Read()!.Signature);
        using (var state = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(temp.Path, FileCatalogCache.EntryFileName))))
        {
            Assert.Equal(FileCatalogCache.EntryVersion, state.RootElement.GetProperty("version").GetInt32());
            Assert.Equal(document, state.RootElement.GetProperty("document").GetBytesFromBase64());
        }

        var oversized = new CatalogCacheEntry(document, TestFixtures.Sha256(document), 1, null, RetrievedAt, new byte[CatalogSignatures.MaxDocumentBytes + 1]);
        Assert.Throws<ArgumentException>(() => cache.Write(oversized));
        Assert.Equal(signature, cache.Read()!.Signature);
    }

    [Fact]
    public void ReadsVersionOneAndUnsignedVersionTwoStatesWithoutASignature()
    {
        using var temp = new TemporaryDirectory();

        WriteRaw(temp.Path, Encoding.UTF8.GetBytes(State()));
        Assert.Null(new FileCatalogCache(temp.Path).Read()!.Signature);

        WriteRaw(temp.Path, Encoding.UTF8.GetBytes(State(("version", "2"), ("signature", "null"))));
        var read = new FileCatalogCache(temp.Path).Read()!;
        Assert.Null(read.Signature);
        Assert.Equal(7, read.Revision);
    }

    [Fact]
    public void ReplacesAnEarlierEntryWithoutLeavingTemporaryFiles()
    {
        using var temp = new TemporaryDirectory();
        var cache = new FileCatalogCache(temp.Path);
        var first = TestFixtures.CatalogBytes();
        var firstRevision = TestFixtures.Revision(first);
        var secondRevision = firstRevision + 1;
        var second = TestFixtures.WithRevision(first, secondRevision);
        cache.Write(new CatalogCacheEntry(first, TestFixtures.Sha256(first), firstRevision, "\"v1\"", RetrievedAt));

        cache.Write(new CatalogCacheEntry(
            second, TestFixtures.Sha256(second), secondRevision, "\"v2\"", RetrievedAt.AddHours(1)));
        var read = cache.Read()!;

        Assert.Equal(second, read.Document);
        Assert.Equal(TestFixtures.Sha256(second), read.Sha256);
        Assert.Equal(secondRevision, read.Revision);
        Assert.Equal("\"v2\"", read.ETag);
        Assert.Equal(RetrievedAt.AddHours(1), read.RetrievedAt);
        string[] files = [FileCatalogCache.EntryFileName];
        Assert.Equal(files, FileNames(temp.Path));
    }

    // Variant V10: the document and its state are one file replaced atomically, so a failed (or
    // interrupted) write leaves the previous entry whole; the next start never finds a document beside
    // another document's state, which used to discard the cache.
    [Fact]
    public void AFailedWriteLeavesThePreviousEntryWhole()
    {
        using var temp = new TemporaryDirectory();
        var cache = new FileCatalogCache(temp.Path);
        var first = TestFixtures.CatalogBytes();
        var firstRevision = TestFixtures.Revision(first);
        var secondRevision = firstRevision + 1;
        var second = TestFixtures.WithRevision(first, secondRevision);
        cache.Write(new CatalogCacheEntry(first, TestFixtures.Sha256(first), firstRevision, "\"v1\"", RetrievedAt));

        // A directory where the temporary entry file belongs makes the write fail.
        Directory.CreateDirectory(Path.Combine(temp.Path, FileCatalogCache.EntryFileName + ".tmp"));
        var failure = Record.Exception(() =>
            cache.Write(new CatalogCacheEntry(
                second, TestFixtures.Sha256(second), secondRevision, "\"v2\"", RetrievedAt)));
        var read = cache.Read()!;

        Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
        Assert.Equal(first, read.Document);
        Assert.Equal(TestFixtures.Sha256(first), read.Sha256);
        Assert.Equal(firstRevision, read.Revision);
        Assert.Equal("\"v1\"", read.ETag);
    }

    // A cache written by an earlier build (catalog.json and state.json) is still read, and the next write
    // replaces it with the single entry file.
    [Fact]
    public void ALegacyTwoFileCacheIsReadAndReplacedByTheNextWrite()
    {
        using var temp = new TemporaryDirectory();
        var document = TestFixtures.CatalogBytes();
        var revision = TestFixtures.Revision(document);
        WriteRaw(temp.Path, Encoding.UTF8.GetBytes(State(("sha256", $"\"{TestFixtures.Sha256(document)}\""), ("revision", revision.ToString(System.Globalization.CultureInfo.InvariantCulture)))), document);
        var cache = new FileCatalogCache(temp.Path);

        var legacy = cache.Read()!;
        Assert.Equal(document, legacy.Document);
        Assert.Equal(revision, legacy.Revision);

        cache.Write(legacy with { ETag = "\"v3\"" });

        string[] files = [FileCatalogCache.EntryFileName];
        Assert.Equal(files, FileNames(temp.Path));
        Assert.Equal("\"v3\"", cache.Read()!.ETag);
    }

    [Theory]
    [InlineData("no-document")]
    [InlineData("two-documents")]
    [InlineData("wrong-version")]
    [InlineData("legacy-version")]
    [InlineData("not-base64")]
    [InlineData("unknown-property")]
    public void RejectsAMalformedEntryFile(string variant)
    {
        using var temp = new TemporaryDirectory();
        var cache = new FileCatalogCache(temp.Path);
        var document = TestFixtures.CatalogBytes();
        cache.Write(new CatalogCacheEntry(document, TestFixtures.Sha256(document), TestFixtures.Revision(document), null, RetrievedAt));
        var path = Path.Combine(temp.Path, FileCatalogCache.EntryFileName);
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var text = variant switch
        {
            "no-document" => Without(node, "document"),
            "two-documents" => node.ToJsonString().TrimEnd('}') + ",\"document\":\"e30=\"}",
            "wrong-version" => With(node, "version", 4),
            "legacy-version" => With(node, "version", 2),
            "not-base64" => With(node, "document", "#"),
            _ => With(node, "extra", 1)
        };
        File.WriteAllText(path, text);

        Assert.Throws<InvalidDataException>(cache.Read);

        static string Without(System.Text.Json.Nodes.JsonObject node, string name)
        {
            node.Remove(name);
            return node.ToJsonString();
        }

        static string With(System.Text.Json.Nodes.JsonObject node, string name, System.Text.Json.Nodes.JsonNode value)
        {
            node[name] = value;
            return node.ToJsonString();
        }
    }

    [Fact]
    public void DeleteRemovesTheCacheAndUnfinishedWritesOnly()
    {
        using var temp = new TemporaryDirectory();
        foreach (var name in new[] { "entry.json", "entry.json.tmp", "catalog.json", "state.json", "catalog.json.tmp", "state.json.tmp", "notes.txt" })
        {
            File.WriteAllText(Path.Combine(temp.Path, name), "x");
        }

        new FileCatalogCache(temp.Path).Delete();

        string[] remaining = ["notes.txt"];
        Assert.Equal(remaining, FileNames(temp.Path));
    }

    [Fact]
    public void DeleteDoesNothingWhenTheDirectoryIsMissing()
    {
        using var temp = new TemporaryDirectory();
        var directory = Path.Combine(temp.Path, "cache");

        new FileCatalogCache(directory).Delete();

        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void TheInMemoryCacheHoldsOneEntryForTheSession()
    {
        var cache = new InMemoryCatalogCache();
        var entry = new CatalogCacheEntry([1], DocumentHash, 1, null, RetrievedAt);

        Assert.Null(cache.Read());
        cache.Write(entry);
        Assert.Same(entry, cache.Read());
        cache.Delete();
        Assert.Null(cache.Read());
        Assert.Throws<ArgumentNullException>(() => cache.Write(null!));
    }

    /// <summary>
    /// A valid state with some properties replaced, added, or (with a null value) removed.
    /// </summary>
    private static string State(params (string Name, string? Value)[] changes)
    {
        var properties = ValidState.ToList();
        foreach (var (name, value) in changes)
        {
            var index = properties.FindIndex(property => property.Name == name);
            if (value is null)
            {
                properties.RemoveAt(index);
            }
            else if (index >= 0)
            {
                properties[index] = (name, value);
            }
            else
            {
                properties.Add((name, value));
            }
        }

        return "{" + string.Join(",", properties.Select(property => $"\"{property.Name}\":{property.Value}")) + "}";
    }

    private static void WriteRaw(string directory, byte[] state, byte[]? document = null)
    {
        File.WriteAllBytes(Path.Combine(directory, "state.json"), state);
        File.WriteAllBytes(Path.Combine(directory, "catalog.json"), document ?? "{}"u8.ToArray());
    }

    private static string[] FileNames(string directory) =>
        [.. Directory.EnumerateFileSystemEntries(directory).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];
}
