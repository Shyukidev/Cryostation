using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Launcher.Infrastructure.Diagnostics;

/// <summary>The local names that must not leave the PC inside a diagnostics bundle.</summary>
public sealed record DiagnosticsIdentity(string? UserName, string? UserProfilePath, string? MachineName)
{
    public static DiagnosticsIdentity FromEnvironment() => new(
        Environment.UserName,
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.MachineName);
}

/// <summary>
/// Replaces the user profile path, the drive, UNC, device and network paths it recognises, the
/// user name and the machine name in text with fixed placeholders, and the user information and
/// query of a URL with <see cref="SecretPlaceholder"/>. It is a best-effort safety net behind the
/// rule that logs and crash reports contain no paths: it prefers removing too much over leaving
/// a name behind, and it does not recognise e-mail addresses, personal names or account IDs.
/// </summary>
internal sealed partial class DiagnosticsRedactor
{
    public const string ProfilePlaceholder = "%USERPROFILE%";
    public const string PathPlaceholder = "<path>";

    /// <summary>
    /// A path below the profile. It uses a slash, because a backslash would be an invalid
    /// escape inside a JSON string.
    /// </summary>
    public const string ProfileSubPathPlaceholder = ProfilePlaceholder + "/" + PathPlaceholder;
    public const string UserPlaceholder = "<user>";
    public const string MachinePlaceholder = "<machine>";

    /// <summary>The user information or the query of a URL, which can hold a password or a token.</summary>
    public const string SecretPlaceholder = "<redacted>";

    // While a text is being redacted, every placeholder is one private-use character. A name
    // pattern can therefore never match inside a placeholder (a user called "User" or "path"),
    // and a placeholder that is already in the text is left exactly as it is, so redacting
    // twice changes nothing more. The marks become the placeholder texts in the last step.
    private const char ProfileMark = '\uE000';
    private const char PathMark = '\uE001';
    private const char UserMark = '\uE002';
    private const char MachineMark = '\uE003';
    private const char SecretMark = '\uE004';
    private const string ProfileMarkText = "\uE000";
    private const string ProfileSubPathMarkText = "\uE000/\uE001";
    private const string PathMarkText = "\uE001";
    private const string UserMarkText = "\uE002";
    private const string MachineMarkText = "\uE003";
    private const string SecretMarkText = "\uE004";

    private const RegexOptions NameOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(5);

    // A separator is a JSON-escaped backslash, a single backslash that does not escape a quote,
    // or a slash, so a redacted JSON line keeps its string boundaries.
    private const string Separator = """(?:\\\\|\\(?!["\\])|/)""";

    // Text that is still JSON-escaped (a line that did not parse) spells a line break as \n and
    // an apostrophe as \u0027. Such an escape ends in a letter or a digit, so a path or a name
    // directly after it would otherwise look like the middle of a word.
    private const string AfterEscape = """(?<=\\[nrtbf])|(?<=\\u[0-9A-Fa-f]{4})""";

    // Where a path starts: a drive letter; a device prefix (\\?\ or \\.\, also before UNC,
    // Volume{GUID} or a drive); a UNC host (plain or JSON-escaped); //host, also after "file:";
    // an environment variable such as %LOCALAPPDATA%; or the profile placeholder. A drive letter
    // normally stands after something that is not a letter or a digit; \G also accepts it exactly
    // where the previous path ended, which is where a path stops before the next drive (see
    // AnyPath). A profile placeholder keeps the "/<path>" that belongs to it (the group is
    // atomic), so an already redacted list such as "%USERPROFILE%/<path>;<path>" is not read as
    // one path below the profile, and redacting it again changes nothing.
    private const string PathStart =
        $$"""
        (?:
            (?:(?<![A-Za-z0-9])|\G|{{AfterEscape}})[A-Za-z]:(?=[\\/])
          | (?:(?<![\\A-Za-z0-9])|{{AfterEscape}})(?:\\\\\\\\|\\\\)[?.](?=\\)(?:(?:\\\\|\\)[A-Za-z]:(?=[\\/]))?
          | (?:(?<![\\A-Za-z0-9])|{{AfterEscape}})(?:\\\\\\\\|\\\\)(?=[A-Za-z0-9._-])[^\\/:*?"<>|\s]+
          | (?:(?<=[Ff][Ii][Ll][Ee]:)|(?<![:/\\A-Za-z0-9])|{{AfterEscape}})//(?=[A-Za-z0-9._-])[^\\/:*?"<>|\s]+(?:/[A-Za-z]:(?=/))?
          | %[A-Za-z_][A-Za-z0-9_()]*%(?=[\\/])
          | \uE000(?>(?:/\uE001)?)
        )
        """;

    // Folder names may contain spaces; each is followed by another separator.
    private const string MiddleComponents =
        "(?:" + Separator + """[^\\/:*?"<>|\r\n]+(?=""" + Separator + "))*";

    private readonly Regex? _profile;
    private readonly IReadOnlyList<(Regex Pattern, string Mark)> _names;

    public DiagnosticsRedactor(DiagnosticsIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var profile = identity.UserProfilePath?.Trim().TrimEnd('\\', '/');
        string? profileLeaf = null;
        if (!string.IsNullOrEmpty(profile) && profile.Length > 3)
        {
            // The same folder appears with single backslashes, JSON-escaped backslashes or slashes,
            // and behind a device prefix. What follows it decides whether a path is the profile.
            var separator = @"(?:\\\\|\\|/)";
            var parts = profile.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape);
            _profile = new Regex(
                @"\A(?:(?:\\\\\\\\|\\\\)[?.](?:\\\\|\\))?" + string.Join(separator, parts) + @"(?<rest>.*)\z",
                NameOptions | RegexOptions.Singleline,
                MatchTimeout);
            profileLeaf = Path.GetFileName(profile);
        }

        // The profile folder is often named differently from the account, so both count as the
        // user. A text that is listed twice is replaced once, as the user when it is both.
        var names = new List<(string Text, string Mark)>();
        Add(names, identity.UserName, UserMarkText);
        Add(names, profileLeaf, UserMarkText);
        Add(names, identity.MachineName, MachineMarkText);
        _names = names
            .DistinctBy(name => name.Text, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(name => name.Text.Length)
            .Select(name => (new Regex(NamePattern(name.Text), NameOptions, MatchTimeout), name.Mark))
            .ToList();
    }

    /// <summary>The placeholders this redactor writes, for the bundle's manifest.</summary>
    public static IReadOnlyList<string> Placeholders { get; } =
        [ProfilePlaceholder, PathPlaceholder, UserPlaceholder, MachinePlaceholder, SecretPlaceholder];

    /// <summary>
    /// Redacts a whole file. JSON (one document, or one document per line as in the logs) is
    /// parsed, and every string value is redacted in its decoded form, so an escape such as
    /// <c>\n</c> is never mistaken for a path separator and the result is valid JSON again.
    /// Property names keep their spelling: only paths in them are replaced, never a name,
    /// because they are the launcher's own vocabulary. Half a surrogate pair written as an
    /// escape, which cannot be decoded, becomes the replacement character U+FFFD first. Anything
    /// that does not parse, or still cannot be decoded, is redacted as plain text.
    /// </summary>
    /// <exception cref="RegexMatchTimeoutException">The text could not be redacted in time; do not use it.</exception>
    public string RedactDocument(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var body = text.AsSpan().TrimEnd();
        if (TryRedactJson(text, indented: body.Contains('\n')) is { } document)
        {
            return document + text[body.Length..];
        }

        var builder = new StringBuilder(text.Length);
        var start = 0;
        while (start < text.Length)
        {
            var newline = text.IndexOf('\n', start);
            var next = newline < 0 ? text.Length : newline + 1;
            var contentEnd = newline < 0 ? text.Length : newline;
            if (contentEnd > start && text[contentEnd - 1] == '\r')
            {
                contentEnd--;
            }

            var line = text[start..contentEnd];
            builder.Append(TryRedactJson(line, indented: false) ?? Redact(line));
            builder.Append(text, contentEnd, next - contentEnd);
            start = next;
        }

        return builder.ToString();
    }

    /// <summary>Redacts plain text. JSON files go through <see cref="RedactDocument"/>.</summary>
    /// <exception cref="RegexMatchTimeoutException">The text could not be redacted in time; do not use it.</exception>
    public string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Restore(RedactNames(RedactPaths(Protect(text))));
    }

    /// <summary>
    /// Redacts one decoded JSON string. A value that is a path from its first to its last
    /// character is replaced as a whole, so a file name with spaces leaves nothing behind.
    /// </summary>
    private string RedactValue(string value)
    {
        var text = RedactUrls(Protect(value));
        return WholePath().IsMatch(text)
            ? Restore(Classify(text))
            : Restore(RedactNames(RedactPathsOnly(text)));
    }

    /// <summary>Redacts the paths in a JSON property name and leaves every other word as it is.</summary>
    private string RedactPropertyName(string name) => Restore(RedactPaths(Protect(name)));

    private string RedactPaths(string text) => RedactPathsOnly(RedactUrls(text));

    private string RedactPathsOnly(string text) => AnyPath().Replace(text, match => Classify(match.Value));

    private static string RedactUrls(string text) => text.Contains("://", StringComparison.Ordinal)
        ? Url().Replace(text, static match =>
        {
            var scheme = match.Groups["scheme"].Value;
            if (scheme.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                // A file URL is a path; the path rules handle it.
                return match.Value;
            }

            return scheme
                + (match.Groups["userinfo"].Success ? SecretMarkText + "@" : string.Empty)
                + match.Groups["rest"].Value
                + (match.Groups["query"].Success ? "?" + SecretMarkText : string.Empty)
                + (match.Groups["fragment"].Success ? "#" + SecretMarkText : string.Empty);
        })
        : text;

    private string RedactNames(string text)
    {
        foreach (var (pattern, mark) in _names)
        {
            text = pattern.Replace(text, mark);
        }

        return text;
    }

    /// <summary>The placeholder for one matched path: the profile, something below it, or any other path.</summary>
    private string Classify(string path)
    {
        if (path[0] == ProfileMark)
        {
            return path.Length > 1 ? ProfileSubPathMarkText : ProfileMarkText;
        }

        if (_profile is not null && _profile.Match(path) is { Success: true } match)
        {
            var rest = match.Groups["rest"].ValueSpan;
            if (rest.TrimStart(['\\', '/']).IsEmpty)
            {
                return ProfileMarkText;
            }

            if (rest[0] is '\\' or '/')
            {
                return ProfileSubPathMarkText;
            }

            // Only the beginning is spelled like the profile, as in C:\Users\tim and C:\Users\timothy.
        }

        return PathMarkText;
    }

    /// <summary>Turns placeholders that are already in the text into marks, so nothing rewrites them.</summary>
    private static string Protect(string text) =>
        text.AsSpan().IndexOfAny('<', '%') < 0
            ? text
            : text
                .Replace(ProfilePlaceholder, ProfileMarkText, StringComparison.Ordinal)
                .Replace(PathPlaceholder, PathMarkText, StringComparison.Ordinal)
                .Replace(UserPlaceholder, UserMarkText, StringComparison.Ordinal)
                .Replace(MachinePlaceholder, MachineMarkText, StringComparison.Ordinal)
                .Replace(SecretPlaceholder, SecretMarkText, StringComparison.Ordinal);

    private static string Restore(string text)
    {
        if (text.AsSpan().IndexOfAnyInRange(ProfileMark, SecretMark) < 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length + 16);
        foreach (var character in text)
        {
            switch (character)
            {
                case ProfileMark:
                    builder.Append(ProfilePlaceholder);
                    break;
                case PathMark:
                    builder.Append(PathPlaceholder);
                    break;
                case UserMark:
                    builder.Append(UserPlaceholder);
                    break;
                case MachineMark:
                    builder.Append(MachinePlaceholder);
                    break;
                case SecretMark:
                    builder.Append(SecretPlaceholder);
                    break;
                default:
                    builder.Append(character);
                    break;
            }
        }

        return builder.ToString();
    }

    private string? TryRedactJson(string text, bool indented)
    {
        var trimmed = text.AsSpan().TrimStart();
        if (trimmed.IsEmpty || (trimmed[0] != '{' && trimmed[0] != '['))
        {
            return null;
        }

        try
        {
            return RedactJson(text, indented);
        }
        catch (JsonException)
        {
            // Not JSON after all, for example the unfinished last line of the active log.
            return null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            // Well-formed JSON whose text cannot be decoded or written back: a lone surrogate
            // escape. Handled below.
        }

        // Half a surrogate pair is no character. With the replacement character in its place
        // the document decodes, so it is still redacted string by string; the plain-text rules
        // would have to guess at every other escape in it.
        var repaired = SurrogateEscape().Replace(
            text,
            static match => match.Length == LoneSurrogateEscapeLength ? ReplacementCharacterEscape : match.Value);
        if (string.Equals(repaired, text, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            return RedactJson(repaired, indented);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            // Still not decodable. It is redacted as plain text instead of failing the export.
            return null;
        }
    }

    private string RedactJson(string text, bool indented)
    {
        using var document = JsonDocument.Parse(text);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = indented,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            WriteRedacted(document.RootElement, writer);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private void WriteRedacted(JsonElement element, Utf8JsonWriter writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(RedactPropertyName(property.Name));
                    WriteRedacted(property.Value, writer);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteRedacted(item, writer);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(RedactValue(element.GetString() ?? string.Empty));
                break;
            default:
                // Numbers, true, false and null hold no names and are copied as written.
                writer.WriteRawValue(element.GetRawText(), skipInputValidation: true);
                break;
        }
    }

    private static void Add(List<(string Text, string Mark)> names, string? name, string mark)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        names.Add((name, mark));
        // System.Text.Json writes non-ASCII letters as \uXXXX escapes; that spelling is the same name.
        var escaped = JavaScriptEncoder.Default.Encode(name);
        if (!string.Equals(escaped, name, StringComparison.Ordinal))
        {
            names.Add((escaped, mark));
        }
    }

    /// <summary>
    /// A name of any length is replaced only where it stands alone: not directly before or
    /// after an ASCII letter or digit. Replacing it inside longer words would rewrite ordinary
    /// vocabulary ("Timestamp" for a user called Tim) and give the name away. In text that is
    /// still JSON-escaped, a name directly after an escape such as <c>\n</c> or <c>\u0027</c>
    /// also stands alone.
    /// </summary>
    private static string NamePattern(string name) =>
        "(?:(?<![A-Za-z0-9])|" + AfterEscape + ")" + Regex.Escape(name) + "(?![A-Za-z0-9])";

    // A path directly after a quote runs to the closing quote, so its last name may contain
    // spaces. Otherwise the last name ends at the first white space or character that a
    // Windows file name cannot contain, and before the next drive in a list such as
    // C:\a;D:\b (with the ';' or ',' that separates them), so that the second path is found
    // as a path of its own. The quote is captured by the look-behind; a back-reference to a
    // quote that was not there cannot match, so each of the first two endings applies only
    // after its own kind of quote.
    [GeneratedRegex(
        """(?:(?<=(?<sq>'))|(?<=(?<dq>"))|(?=.))"""
        + PathStart
        + MiddleComponents
        + """
        (?:
            (?:\\\\|\\(?!["\\])|/)[^\\/:*?"<>|\r\n]*?(?=\k<sq>(?![A-Za-z0-9]))
          | (?:\\\\|\\(?!["\\])|/)[^\\/:*?"<>|\r\n]*(?=\\?\k<dq>)
          | (?:\\\\|\\(?!["\\])|/)(?:(?![;,]?[A-Za-z]:[\\/])[^\\/:*?"<>|\s])*
        )?
        """,
        RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 5000)]
    private static partial Regex AnyPath();

    // A text that is one path from start to end, on one line.
    [GeneratedRegex(
        @"\A" + PathStart + MiddleComponents + "(?:" + Separator + """[^\\/:*?"<>|\r\n]*)?\z""",
        RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 5000)]
    private static partial Regex WholePath();

    // scheme://[userinfo@]host/path[?query][#fragment]. The user information, the query and the
    // fragment can hold a password or a token. The user information runs to the last '@' before
    // the path, because a password may contain one; the query and the fragment run to the next
    // white space or quote and may contain backslashes. A backslash is taken as a JSON-escaped
    // pair, or alone when it does not escape a quote or another backslash, so that a line that
    // is still JSON-escaped keeps its string boundaries (see Separator).
    [GeneratedRegex(
        """(?<![A-Za-z0-9+.\-])(?<scheme>[A-Za-z][A-Za-z0-9+.\-]*://)"""
        + """(?<userinfo>(?:[^\s/?#"'<>\\]|\\\\|\\(?!["\\]))*@)?"""
        + """(?<rest>[^\s?#"'<>]*)"""
        + """(?<query>\?(?:[^\s#"'<>\\]|\\\\|\\(?!["\\]))*)?"""
        + """(?<fragment>#(?:[^\s"'<>\\]|\\\\|\\(?!["\\]))*)?""",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 5000)]
    private static partial Regex Url();

    private const int LoneSurrogateEscapeLength = 6;
    private const string ReplacementCharacterEscape = @"�";

    // In JSON text: an escaped backslash (so that the 'u' after it is not read as an escape), a
    // complete surrogate pair, or half a pair on its own. Only the last one is six characters long.
    [GeneratedRegex(
        @"\\\\|\\u[Dd][89ABab][0-9A-Fa-f]{2}\\u[Dd][C-Fc-f][0-9A-Fa-f]{2}|\\u[Dd][89A-Fa-f][0-9A-Fa-f]{2}",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 5000)]
    private static partial Regex SurrogateEscape();
}
