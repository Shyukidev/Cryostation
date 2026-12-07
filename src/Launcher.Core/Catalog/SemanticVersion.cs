using System.Diagnostics.CodeAnalysis;

namespace Launcher.Core.Catalog;

/// <summary>
/// A strict SemVer 2.0.0 version. Only ASCII is accepted; there is no "v" prefix,
/// whitespace, or leading zero in numeric identifiers. Equality and ordering follow
/// SemVer precedence, which ignores build metadata.
/// </summary>
public sealed class SemanticVersion : IComparable<SemanticVersion>, IEquatable<SemanticVersion>
{
    public const int MaxLength = 128;

    private readonly string[] _prerelease;
    private readonly string _text;

    private SemanticVersion(long major, long minor, long patch, string[] prerelease, string? buildMetadata, string text)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        _prerelease = prerelease;
        BuildMetadata = buildMetadata;
        _text = text;
    }

    public long Major { get; }
    public long Minor { get; }
    public long Patch { get; }
    public IReadOnlyList<string> PrereleaseIdentifiers => _prerelease;
    public string? BuildMetadata { get; }
    public bool IsPrerelease => _prerelease.Length > 0;

    public static SemanticVersion Parse(string text) =>
        TryParse(text, out var version)
            ? version
            : throw new FormatException("The value is not a supported SemVer 2.0.0 version.");

    public static bool TryParse([NotNullWhen(true)] string? text, [NotNullWhen(true)] out SemanticVersion? version)
    {
        version = null;
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength)
        {
            return false;
        }

        var span = text.AsSpan();
        string? build = null;
        var plus = span.IndexOf('+');
        if (plus >= 0)
        {
            var buildSpan = span[(plus + 1)..];
            if (!IsValidIdentifierList(buildSpan, isPrerelease: false))
            {
                return false;
            }

            build = buildSpan.ToString();
            span = span[..plus];
        }

        string[] prerelease = [];
        var dash = span.IndexOf('-');
        if (dash >= 0)
        {
            var prereleaseSpan = span[(dash + 1)..];
            if (!IsValidIdentifierList(prereleaseSpan, isPrerelease: true))
            {
                return false;
            }

            prerelease = prereleaseSpan.ToString().Split('.');
            span = span[..dash];
        }

        Span<Range> parts = stackalloc Range[4];
        if (span.Split(parts, '.') != 3
            || !TryParseNumericCore(span[parts[0]], out var major)
            || !TryParseNumericCore(span[parts[1]], out var minor)
            || !TryParseNumericCore(span[parts[2]], out var patch))
        {
            return false;
        }

        version = new SemanticVersion(major, minor, patch, prerelease, build, text);
        return true;
    }

    public int CompareTo(SemanticVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var result = Major.CompareTo(other.Major);
        if (result == 0)
        {
            result = Minor.CompareTo(other.Minor);
        }

        if (result == 0)
        {
            result = Patch.CompareTo(other.Patch);
        }

        return result != 0 ? result : ComparePrerelease(_prerelease, other._prerelease);
    }

    public bool Equals(SemanticVersion? other) => other is not null && CompareTo(other) == 0;

    public override bool Equals(object? obj) => Equals(obj as SemanticVersion);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Major);
        hash.Add(Minor);
        hash.Add(Patch);
        foreach (var identifier in _prerelease)
        {
            hash.Add(identifier, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    /// <summary>The exact text that was parsed, including any build metadata.</summary>
    public override string ToString() => _text;

    public static bool operator ==(SemanticVersion? left, SemanticVersion? right) =>
        left is null ? right is null : left.Equals(right);

    public static bool operator !=(SemanticVersion? left, SemanticVersion? right) => !(left == right);

    public static bool operator <(SemanticVersion? left, SemanticVersion? right) =>
        left is null ? right is not null : left.CompareTo(right) < 0;

    public static bool operator <=(SemanticVersion? left, SemanticVersion? right) =>
        left is null || left.CompareTo(right) <= 0;

    public static bool operator >(SemanticVersion? left, SemanticVersion? right) =>
        left is not null && left.CompareTo(right) > 0;

    public static bool operator >=(SemanticVersion? left, SemanticVersion? right) =>
        left is null ? right is null : left.CompareTo(right) >= 0;

    private static int ComparePrerelease(string[] left, string[] right)
    {
        // A version without prerelease identifiers has higher precedence.
        if (left.Length == 0 || right.Length == 0)
        {
            return right.Length.CompareTo(left.Length) switch
            {
                < 0 => -1,
                > 0 => 1,
                _ => 0
            };
        }

        var count = Math.Min(left.Length, right.Length);
        for (var i = 0; i < count; i++)
        {
            var result = CompareIdentifier(left[i], right[i]);
            if (result != 0)
            {
                return result;
            }
        }

        return left.Length.CompareTo(right.Length);
    }

    private static int CompareIdentifier(string left, string right)
    {
        var leftNumeric = IsAllDigits(left);
        var rightNumeric = IsAllDigits(right);
        if (leftNumeric && rightNumeric)
        {
            // Numeric identifiers have no leading zeros, so a longer one is larger;
            // this also compares values that would overflow an integer type.
            var byLength = left.Length.CompareTo(right.Length);
            return byLength != 0 ? byLength : string.CompareOrdinal(left, right);
        }

        if (leftNumeric != rightNumeric)
        {
            return leftNumeric ? -1 : 1;
        }

        return Math.Sign(string.CompareOrdinal(left, right));
    }

    private static bool IsValidIdentifierList(ReadOnlySpan<char> list, bool isPrerelease)
    {
        if (list.IsEmpty)
        {
            return false;
        }

        foreach (var range in list.Split('.'))
        {
            var identifier = list[range];
            if (identifier.IsEmpty)
            {
                return false;
            }

            var allDigits = true;
            foreach (var c in identifier)
            {
                if (c is >= '0' and <= '9')
                {
                    continue;
                }

                if (c is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '-'))
                {
                    return false;
                }

                allDigits = false;
            }

            if (isPrerelease && allDigits && identifier.Length > 1 && identifier[0] == '0')
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryParseNumericCore(ReadOnlySpan<char> text, out long value)
    {
        value = 0;
        if (text.IsEmpty || (text.Length > 1 && text[0] == '0'))
        {
            return false;
        }

        foreach (var c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }

            var digit = c - '0';
            if (value > (long.MaxValue - digit) / 10)
            {
                return false;
            }

            value = (value * 10) + digit;
        }

        return true;
    }

    private static bool IsAllDigits(string value)
    {
        foreach (var c in value)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }
}
