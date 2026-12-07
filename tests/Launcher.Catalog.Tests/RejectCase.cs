using System.Text.Json.Nodes;

namespace Launcher.Catalog.Tests;

/// <summary>How the published JSON Schema treats a document that the reader rejects.</summary>
internal enum SchemaVerdict
{
    /// <summary>The schema rejects the document too, with every error at, inside, or enclosing the reader's location.</summary>
    Rejects,

    /// <summary>
    /// The document also has deliberate defects elsewhere that pin the reader's check order. The
    /// schema rejects it at the reader's location and reports the defects that the reader never reaches.
    /// </summary>
    RejectsWithOtherDefects,

    /// <summary>The schema accepts it; only the reader enforces this rule, as the schema descriptions state.</summary>
    ReaderOnly,

    /// <summary>A schema validator cannot see the problem, such as duplicate keys or invalid Unicode.</summary>
    NotApplicable
}

/// <summary>A document that the reader must reject with exactly this location and reason.</summary>
internal sealed record RejectCase(Func<byte[]> Build, string Location, string Reason, SchemaVerdict Schema);

/// <summary>Named documents derived from one valid base document.</summary>
internal sealed class CaseSet(string baseJson)
{
    public Dictionary<string, RejectCase> Rejects { get; } = new(StringComparer.Ordinal);

    /// <summary>Documents that both the reader and the published schema must accept.</summary>
    public Dictionary<string, Func<byte[]>> Accepts { get; } = new(StringComparer.Ordinal);

    public void Reject(
        string name,
        Action<JsonObject> mutate,
        string location,
        string reason,
        SchemaVerdict schema = SchemaVerdict.Rejects) =>
        Rejects.Add(name, new RejectCase(() => TestDocuments.Build(baseJson, mutate), location, reason, schema));

    public void RejectRaw(
        string name,
        Action<JsonObject> mutate,
        string rawJson,
        string location,
        string reason,
        SchemaVerdict schema) =>
        RejectRaw(name, mutate, TestDocuments.Utf8(rawJson), location, reason, schema);

    public void RejectRaw(
        string name,
        Action<JsonObject> mutate,
        byte[] raw,
        string location,
        string reason,
        SchemaVerdict schema) =>
        Rejects.Add(name, new RejectCase(() => TestDocuments.Build(baseJson, mutate, raw), location, reason, schema));

    public void RejectDocument(string name, string json, string location, string reason, SchemaVerdict schema = SchemaVerdict.Rejects) =>
        Rejects.Add(name, new RejectCase(() => TestDocuments.Utf8(json), location, reason, schema));

    public void Accept(string name, Action<JsonObject>? mutate = null) =>
        Accepts.Add(name, () => TestDocuments.Build(baseJson, mutate));

    public void AcceptRaw(string name, Action<JsonObject> mutate, byte[] raw) =>
        Accepts.Add(name, () => TestDocuments.Build(baseJson, mutate, raw));
}

/// <summary>The reader's exact reason texts, so each case states its expectation literally.</summary>
internal static class Reasons
{
    public const string MustBeObject = "must be an object";
    public const string MustBeArray = "must be an array";
    public const string MustBeString = "must be a string";
    public const string MustBeInteger = "must be an integer";
    public const string StableIdFormat = "must be a stable ID of at most 64 characters matching ^[a-z0-9]+(?:-[a-z0-9]+)*$";
    public const string VersionFormat = "must be a SemVer 2.0.0 version";
    public const string ConstraintFormat = "must be '*', an exact version, or a satisfiable comparator range";
    public const string Sha256Format = "must be 64 lowercase hexadecimal characters";
    public const string TimestampFormat = "must be a UTC timestamp such as 2026-01-01T00:00:00Z";
    public const string UrlFormat = "must be an absolute HTTPS URL of at most 2048 ASCII characters without credentials or a fragment";
    public const string Whitespace = "must not start or end with whitespace";
    public const string SingleLineCharacters = "must not contain control, formatting, or line-break characters";
    public const string MultiLineCharacters = "must not contain control, bidirectional formatting, or byte order mark characters";
    public const string Blank = "must not be blank";
    public const string InvalidUnicode = "contains invalid Unicode";
    public const string InvalidName = "contains a property name with invalid Unicode";
    public const string Duplicated = "is duplicated";
    public const string UnprintableName = "contains unsupported property (unprintable name)";

    public static string Missing(string name) => $"is missing required property '{name}'";

    public static string Unsupported(string name) => $"contains unsupported property '{name}'";

    public static string Items(int min, int max) => $"must contain {min} to {max} items";

    public static string Between(long min, long max) => $"must be between {min} and {max}";

    public static string OneOf(params string[] values) => $"must be one of: {string.Join(", ", values)}";

    public static string Length(int max) => $"must contain 1 to {max} characters";

    public static string NotExceed(int max) => $"must not exceed {max} characters";
}

internal static class TestData
{
    public static TheoryData<string> Names(IEnumerable<string> names)
    {
        var data = new TheoryData<string>();
        foreach (var name in names)
        {
            data.Add(name);
        }

        return data;
    }
}
