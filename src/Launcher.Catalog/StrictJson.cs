using System.Globalization;
using System.Text;
using System.Text.Json;
using Launcher.Core.Catalog;

namespace Launcher.Catalog;

/// <summary>
/// Strict, path-aware readers over <see cref="JsonDocument"/>: no comments, trailing
/// commas, duplicate or unknown properties, or loosely typed values.
/// </summary>
internal static class StrictJson
{
    public static JsonDocument Parse(ReadOnlyMemory<byte> utf8Json, int maxBytes, int maxDepth)
    {
        if (utf8Json.Length > maxBytes)
        {
            throw Error("$", $"exceeds the {maxBytes}-byte document limit");
        }

        // Tolerate a UTF-8 byte order mark; the JSON text itself is still parsed strictly.
        if (utf8Json.Span.StartsWith("\uFEFF"u8))
        {
            utf8Json = utf8Json[3..];
        }

        try
        {
            return JsonDocument.Parse(utf8Json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = maxDepth
            });
        }
        catch (JsonException exception)
        {
            var line = (exception.LineNumber ?? 0) + 1;
            var position = (exception.BytePositionInLine ?? 0) + 1;
            throw Error("$", $"is not valid JSON (line {line}, byte {position})", exception);
        }
    }

    public static DocumentValidationException Error(string location, string reason, Exception? inner = null) =>
        new(location, reason, inner);

    public static string Child(string location, string property) => $"{location}.{property}";

    public static string Item(string location, int index) => $"{location}[{index}]";

    public static Dictionary<string, JsonElement> ReadObject(
        JsonElement element,
        string location,
        IReadOnlyCollection<string> allowed,
        IReadOnlyCollection<string> required)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw Error(location, "must be an object");
        }

        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            var name = ReadPropertyName(property, location);
            if (!allowed.Contains(name))
            {
                throw Error(location, $"contains unsupported property {DescribeName(name)}");
            }

            if (!properties.TryAdd(name, property.Value))
            {
                throw Error(Child(location, name), "is duplicated");
            }
        }

        foreach (var name in required)
        {
            if (!properties.ContainsKey(name))
            {
                throw Error(location, $"is missing required property '{name}'");
            }
        }

        return properties;
    }

    /// <summary>
    /// Finds a property of an object. Use this instead of <see cref="JsonElement.TryGetProperty(string, out JsonElement)"/>,
    /// which throws <see cref="InvalidOperationException"/> when it unescapes a name that holds a lone surrogate.
    /// </summary>
    public static bool TryGetProperty(JsonElement element, string location, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (ReadPropertyName(property, location) == name)
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string ReadPropertyName(JsonProperty property, string location)
    {
        try
        {
            // Decoding throws for invalid UTF-8 or an escaped lone surrogate.
            return property.Name;
        }
        catch (InvalidOperationException exception)
        {
            throw Error(location, "contains a property name with invalid Unicode", exception);
        }
    }

    public static List<JsonElement> ReadArray(JsonElement element, string location, int minCount, int maxCount)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            throw Error(location, "must be an array");
        }

        var length = element.GetArrayLength();
        if (length < minCount || length > maxCount)
        {
            throw Error(location, minCount == maxCount
                ? $"must contain exactly {minCount} items"
                : $"must contain {minCount} to {maxCount} items");
        }

        return [.. element.EnumerateArray()];
    }

    public static string ReadString(JsonElement element, string location)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            throw Error(location, "must be a string");
        }

        string? value;
        try
        {
            value = element.GetString();
        }
        catch (InvalidOperationException exception)
        {
            throw Error(location, "contains invalid Unicode", exception);
        }

        if (value is null || !IsWellFormedUtf16(value))
        {
            throw Error(location, "contains invalid Unicode");
        }

        return value;
    }

    public static long ReadInteger(JsonElement element, string location, long min, long max)
    {
        // TryGetInt64 rejects fractions and exponents such as 1.0 or 1e3.
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out var value))
        {
            throw Error(location, "must be an integer");
        }

        if (value < min || value > max)
        {
            throw Error(location, $"must be between {min} and {max}");
        }

        return value;
    }

    public static string ReadOneOf(JsonElement element, string location, IReadOnlyList<string> values)
    {
        var value = ReadString(element, location);
        if (!values.Contains(value))
        {
            throw Error(location, $"must be one of: {string.Join(", ", values)}");
        }

        return value;
    }

    public static string ReadId(JsonElement element, string location)
    {
        var value = ReadString(element, location);
        if (!StableId.IsValid(value))
        {
            throw Error(location, $"must be a stable ID of at most {StableId.MaxLength} characters matching {StableId.Pattern}");
        }

        return value;
    }

    public static SemanticVersion ReadVersion(JsonElement element, string location)
    {
        var value = ReadString(element, location);
        if (!SemanticVersion.TryParse(value, out var version))
        {
            throw Error(location, "must be a SemVer 2.0.0 version");
        }

        return version;
    }

    public static VersionConstraint ReadConstraint(JsonElement element, string location)
    {
        var value = ReadString(element, location);
        if (!VersionConstraint.TryParse(value, out var constraint))
        {
            throw Error(location, "must be '*', an exact version, or a satisfiable comparator range");
        }

        return constraint;
    }

    public static string ReadSha256(JsonElement element, string location)
    {
        var value = ReadString(element, location);
        if (value.Length != 64 || !value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')))
        {
            throw Error(location, "must be 64 lowercase hexadecimal characters");
        }

        return value;
    }

    public static DateTimeOffset ReadTimestamp(JsonElement element, string location)
    {
        var value = ReadString(element, location);
        if (value.Length != 20
            || !DateTimeOffset.TryParseExact(
                value,
                "yyyy'-'MM'-'dd'T'HH':'mm':'ss'Z'",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var timestamp))
        {
            throw Error(location, "must be a UTC timestamp such as 2026-01-01T00:00:00Z");
        }

        return timestamp;
    }

    public static Uri ReadHttpsUrl(JsonElement element, string location, int maxLength)
    {
        var value = ReadString(element, location);
        if (value.Length > maxLength
            || !value.StartsWith("https://", StringComparison.Ordinal)
            || value.Any(c => c is <= ' ' or > '~' or '\\' or '#')
            || HasAuthorityAt(value)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.UserInfo.Length != 0
            || uri.Host.Length == 0
            || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
        {
            throw Error(location, $"must be an absolute HTTPS URL of at most {maxLength} ASCII characters without credentials or a fragment");
        }

        return uri;
    }

    // Any '@' before the path or query would introduce user information, even an empty one.
    private static bool HasAuthorityAt(string httpsUrl)
    {
        const int start = 8;
        var end = httpsUrl.IndexOfAny(['/', '?'], start);
        return httpsUrl.AsSpan(start, (end < 0 ? httpsUrl.Length : end) - start).Contains('@');
    }

    public static string ReadSingleLineText(JsonElement element, string location, int maxLength)
    {
        var value = ReadString(element, location);
        if (value.Length == 0 || value.Length > maxLength)
        {
            throw Error(location, $"must contain 1 to {maxLength} characters");
        }

        if (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]))
        {
            throw Error(location, "must not start or end with whitespace");
        }

        foreach (var rune in value.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                throw Error(location, "must not contain control, formatting, or line-break characters");
            }
        }

        return value;
    }

    public static string ReadMultiLineText(JsonElement element, string location, int maxLength, bool allowEmpty)
    {
        var value = ReadString(element, location);
        if (value.Length > maxLength)
        {
            throw Error(location, $"must not exceed {maxLength} characters");
        }

        if (!allowEmpty && string.IsNullOrWhiteSpace(value))
        {
            throw Error(location, "must not be blank");
        }

        foreach (var c in value)
        {
            if ((char.IsControl(c) && c is not ('\n' or '\r' or '\t')) || IsBidirectionalControl(c) || c == '\uFEFF')
            {
                throw Error(location, "must not contain control, bidirectional formatting, or byte order mark characters");
            }
        }

        return value;
    }

    public static void RequireUnique<T>(HashSet<T> seen, T value, string location, string what)
    {
        if (!seen.Add(value))
        {
            throw Error(location, $"duplicates {what}");
        }
    }

    private static bool IsBidirectionalControl(char c) =>
        c is (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    private static bool IsWellFormedUtf16(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    return false;
                }

                i++;
            }
            else if (char.IsLowSurrogate(value[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static string DescribeName(string name) =>
        name.Length is > 0 and <= 64 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            ? $"'{name}'"
            : "(unprintable name)";
}
