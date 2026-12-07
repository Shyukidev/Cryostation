using System.Diagnostics.CodeAnalysis;

namespace Launcher.Core.Catalog;

/// <summary>
/// The v1 version-constraint subset: <c>*</c>, an exact version, or one or two
/// comparators separated by one space, with at most one lower bound (<c>&gt;=</c>,
/// <c>&gt;</c>) and one upper bound (<c>&lt;=</c>, <c>&lt;</c>). Versions in a
/// constraint must not carry build metadata, and unsatisfiable ranges are rejected.
/// Matching uses plain SemVer precedence; prereleases are not excluded.
/// </summary>
public sealed class VersionConstraint
{
    public const int MaxLength = (2 * (2 + SemanticVersion.MaxLength)) + 1;

    private VersionConstraint(
        string text,
        SemanticVersion? exact,
        SemanticVersion? minimum,
        bool minimumInclusive,
        SemanticVersion? maximum,
        bool maximumInclusive)
    {
        Text = text;
        Exact = exact;
        Minimum = minimum;
        MinimumInclusive = minimumInclusive;
        Maximum = maximum;
        MaximumInclusive = maximumInclusive;
    }

    public static VersionConstraint Any { get; } = new("*", null, null, false, null, false);

    public string Text { get; }
    public bool IsAny => Exact is null && Minimum is null && Maximum is null;
    public SemanticVersion? Exact { get; }
    public SemanticVersion? Minimum { get; }
    public bool MinimumInclusive { get; }
    public SemanticVersion? Maximum { get; }
    public bool MaximumInclusive { get; }

    public static VersionConstraint Parse(string text) =>
        TryParse(text, out var constraint)
            ? constraint
            : throw new FormatException("The value is not a supported version constraint.");

    public static bool TryParse([NotNullWhen(true)] string? text, [NotNullWhen(true)] out VersionConstraint? constraint)
    {
        constraint = null;
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength)
        {
            return false;
        }

        if (text == "*")
        {
            constraint = Any;
            return true;
        }

        if (text[0] is >= '0' and <= '9')
        {
            if (!TryParseBoundVersion(text, out var exact))
            {
                return false;
            }

            constraint = new VersionConstraint(text, exact, null, false, null, false);
            return true;
        }

        var comparators = text.Split(' ');
        if (comparators.Length > 2)
        {
            return false;
        }

        SemanticVersion? minimum = null;
        SemanticVersion? maximum = null;
        var minimumInclusive = false;
        var maximumInclusive = false;
        foreach (var comparator in comparators)
        {
            if (!TryParseComparator(comparator, out var isLower, out var inclusive, out var version))
            {
                return false;
            }

            if (isLower)
            {
                if (minimum is not null)
                {
                    return false;
                }

                minimum = version;
                minimumInclusive = inclusive;
            }
            else
            {
                if (maximum is not null)
                {
                    return false;
                }

                maximum = version;
                maximumInclusive = inclusive;
            }
        }

        if (minimum is not null && maximum is not null)
        {
            var order = minimum.CompareTo(maximum);
            if (order > 0 || (order == 0 && !(minimumInclusive && maximumInclusive)))
            {
                return false;
            }
        }

        constraint = new VersionConstraint(text, null, minimum, minimumInclusive, maximum, maximumInclusive);
        return true;
    }

    public bool IsSatisfiedBy(SemanticVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (Exact is not null)
        {
            return version.CompareTo(Exact) == 0;
        }

        if (Minimum is not null)
        {
            var order = version.CompareTo(Minimum);
            if (order < 0 || (order == 0 && !MinimumInclusive))
            {
                return false;
            }
        }

        if (Maximum is not null)
        {
            var order = version.CompareTo(Maximum);
            if (order > 0 || (order == 0 && !MaximumInclusive))
            {
                return false;
            }
        }

        return true;
    }

    public override string ToString() => Text;

    private static bool TryParseComparator(
        string comparator,
        out bool isLower,
        out bool inclusive,
        [NotNullWhen(true)] out SemanticVersion? version)
    {
        isLower = false;
        inclusive = false;
        version = null;
        int operatorLength;
        if (comparator.StartsWith(">=", StringComparison.Ordinal))
        {
            (isLower, inclusive, operatorLength) = (true, true, 2);
        }
        else if (comparator.StartsWith("<=", StringComparison.Ordinal))
        {
            (isLower, inclusive, operatorLength) = (false, true, 2);
        }
        else if (comparator.StartsWith('>'))
        {
            (isLower, inclusive, operatorLength) = (true, false, 1);
        }
        else if (comparator.StartsWith('<'))
        {
            (isLower, inclusive, operatorLength) = (false, false, 1);
        }
        else
        {
            return false;
        }

        var versionText = comparator[operatorLength..];
        return versionText.Length > 0
            && versionText[0] is >= '0' and <= '9'
            && TryParseBoundVersion(versionText, out version);
    }

    private static bool TryParseBoundVersion(string text, [NotNullWhen(true)] out SemanticVersion? version)
    {
        if (SemanticVersion.TryParse(text, out version) && version.BuildMetadata is null)
        {
            return true;
        }

        version = null;
        return false;
    }
}
