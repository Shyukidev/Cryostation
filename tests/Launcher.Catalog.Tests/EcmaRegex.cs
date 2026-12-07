using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Launcher.Catalog.Tests;

/// <summary>
/// Translates the ECMA-262 regular expressions in the published JSON Schemas into equivalent
/// .NET expressions with the Unicode ("u" flag) semantics that JSON Schema 2020-12 specifies:
/// <c>^</c> and <c>$</c> match only at the ends of the input, <c>.</c> excludes the four line
/// terminators, <c>\s</c> is the ECMA-262 whitespace set, <c>\d</c> and <c>\w</c> are ASCII, and
/// <c>.</c> and character classes match whole code points. Only the syntax that the schemas need
/// is supported; anything else throws, so a schema change cannot be checked with silently
/// different semantics.
/// </summary>
internal static class EcmaRegex
{
    private const int MaxCodePoint = 0x10FFFF;

    private static readonly ConcurrentDictionary<string, Regex> Cache = new(StringComparer.Ordinal);

    // WhiteSpace (TAB, VT, FF, ZWNBSP, and the Space_Separator category) and LineTerminator (LF, CR, LS, PS).
    private static readonly CodePointRange[] Whitespace =
    [
        new(0x09, 0x0D), new(0x20, 0x20), new(0xA0, 0xA0), new(0x1680, 0x1680), new(0x2000, 0x200A),
        new(0x2028, 0x2029), new(0x202F, 0x202F), new(0x205F, 0x205F), new(0x3000, 0x3000), new(0xFEFF, 0xFEFF)
    ];

    private static readonly CodePointRange[] Digits = [new('0', '9')];

    private static readonly CodePointRange[] WordCharacters = [new('0', '9'), new('A', 'Z'), new('_', '_'), new('a', 'z')];

    private static readonly CodePointRange[] LineTerminators = [new(0x0A, 0x0A), new(0x0D, 0x0D), new(0x2028, 0x2029)];

    /// <summary>Searches <paramref name="input"/> for a match, as the JSON Schema pattern keyword does.</summary>
    public static bool IsMatch(string pattern, string input) => Cache.GetOrAdd(pattern, Compile).IsMatch(input);

    /// <summary>Returns the equivalent .NET pattern, or throws for syntax outside the supported subset.</summary>
    public static string Translate(string pattern) => new Translator(pattern).Run();

    private static Regex Compile(string pattern) =>
        new(Translate(pattern), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(10));

    private static List<CodePointRange> Normalize(IEnumerable<CodePointRange> ranges)
    {
        var result = new List<CodePointRange>();
        foreach (var range in ranges.OrderBy(range => range.Low))
        {
            if (result.Count > 0 && range.Low <= result[^1].High + 1)
            {
                result[^1] = result[^1] with { High = Math.Max(result[^1].High, range.High) };
            }
            else
            {
                result.Add(range);
            }
        }

        return result;
    }

    private static List<CodePointRange> Complement(IEnumerable<CodePointRange> ranges)
    {
        var result = new List<CodePointRange>();
        var next = 0;
        foreach (var range in Normalize(ranges))
        {
            if (range.Low > next)
            {
                result.Add(new(next, range.Low - 1));
            }

            next = range.High + 1;
        }

        if (next <= MaxCodePoint)
        {
            result.Add(new(next, MaxCodePoint));
        }

        return result;
    }

    private static List<CodePointRange> Intersect(IEnumerable<CodePointRange> ranges, int low, int high) =>
        ranges
            .Where(range => range.Low <= high && range.High >= low)
            .Select(range => new CodePointRange(Math.Max(range.Low, low), Math.Min(range.High, high)))
            .ToList();

    /// <summary>
    /// Matches one code point of <paramref name="set"/>: a BMP character, a surrogate pair, or a
    /// lone surrogate, which the lookarounds keep from matching half of a pair.
    /// </summary>
    private static string SetPattern(IReadOnlyCollection<CodePointRange> set)
    {
        var alternatives = new List<string>();
        var bmp = Intersect(set, 0, 0xD7FF).Concat(Intersect(set, 0xE000, 0xFFFF)).ToList();
        if (bmp.Count > 0)
        {
            alternatives.Add(ClassPattern(bmp));
        }

        foreach (var range in Intersect(set, 0x10000, MaxCodePoint))
        {
            AddSurrogatePairs(alternatives, range);
        }

        var high = Intersect(set, 0xD800, 0xDBFF);
        if (high.Count > 0)
        {
            alternatives.Add(ClassPattern(high) + @"(?![\uDC00-\uDFFF])");
        }

        var low = Intersect(set, 0xDC00, 0xDFFF);
        if (low.Count > 0)
        {
            alternatives.Add(@"(?<![\uD800-\uDBFF])" + ClassPattern(low));
        }

        return alternatives.Count switch
        {
            0 => "(?!)",
            1 when bmp.Count > 0 => alternatives[0],
            _ => "(?:" + string.Join('|', alternatives) + ")"
        };
    }

    private static void AddSurrogatePairs(List<string> alternatives, CodePointRange range)
    {
        var (firstHigh, firstLow) = Split(range.Low);
        var (lastHigh, lastLow) = Split(range.High);
        if (firstHigh == lastHigh)
        {
            alternatives.Add(Hex(firstHigh) + ClassPattern([new(firstLow, lastLow)]));
            return;
        }

        if (firstLow != 0xDC00)
        {
            alternatives.Add(Hex(firstHigh) + ClassPattern([new(firstLow, 0xDFFF)]));
            firstHigh++;
        }

        if (lastLow != 0xDFFF)
        {
            alternatives.Add(Hex(lastHigh) + ClassPattern([new(0xDC00, lastLow)]));
            lastHigh--;
        }

        if (firstHigh <= lastHigh)
        {
            alternatives.Add(ClassPattern([new(firstHigh, lastHigh)]) + ClassPattern([new(0xDC00, 0xDFFF)]));
        }
    }

    private static (int High, int Low) Split(int codePoint)
    {
        var offset = codePoint - 0x10000;
        return (0xD800 + (offset >> 10), 0xDC00 + (offset & 0x3FF));
    }

    private static string ClassPattern(IEnumerable<CodePointRange> ranges)
    {
        var builder = new StringBuilder("[");
        foreach (var range in ranges)
        {
            builder.Append(Hex(range.Low));
            if (range.High != range.Low)
            {
                builder.Append('-').Append(Hex(range.High));
            }
        }

        return builder.Append(']').ToString();
    }

    private static string CodePointPattern(int codePoint)
    {
        if (codePoint >= 0x10000)
        {
            var (high, low) = Split(codePoint);
            return "(?:" + Hex(high) + Hex(low) + ")";
        }

        return char.IsAsciiLetterOrDigit((char)codePoint) ? char.ToString((char)codePoint) : Hex(codePoint);
    }

    private static string Hex(int unit) => "\\u" + unit.ToString("X4", CultureInfo.InvariantCulture);

    private readonly record struct CodePointRange(int Low, int High);

    /// <summary>A parsed escape: either one code point or a character class escape such as <c>\s</c>.</summary>
    private readonly record struct EscapeResult(int CodePoint, IReadOnlyCollection<CodePointRange>? Set);

    /// <summary>A recursive-descent parser for the supported subset of the ECMA-262 pattern grammar.</summary>
    private sealed class Translator(string pattern)
    {
        private readonly StringBuilder output = new();
        private int position;

        public string Run()
        {
            Disjunction();
            if (position < pattern.Length)
            {
                throw Invalid("unmatched ')'");
            }

            return output.ToString();
        }

        private void Disjunction()
        {
            Alternative();
            while (TryRead('|'))
            {
                output.Append('|');
                Alternative();
            }
        }

        private void Alternative()
        {
            while (position < pattern.Length && pattern[position] is not ('|' or ')'))
            {
                Term();
            }
        }

        private void Term()
        {
            if (TryRead('^'))
            {
                output.Append(@"\A");
                RejectQuantifier();
            }
            else if (TryRead('$'))
            {
                output.Append(@"\z");
                RejectQuantifier();
            }
            else
            {
                Atom();
                Quantifier();
            }
        }

        private void Atom()
        {
            var c = pattern[position];
            if (TryRead('('))
            {
                if (TryRead('?') && !TryRead(':'))
                {
                    throw Unsupported("lookaround assertions and named groups");
                }

                output.Append("(?:");
                Disjunction();
                if (!TryRead(')'))
                {
                    throw Invalid("missing ')'");
                }

                output.Append(')');
            }
            else if (TryRead('.'))
            {
                output.Append(SetPattern(Complement(LineTerminators)));
            }
            else if (TryRead('['))
            {
                output.Append(SetPattern(CharacterClass()));
            }
            else if (TryRead('\\'))
            {
                var escape = ReadEscape(inClass: false);
                output.Append(escape.Set is { } set ? SetPattern(set) : CodePointPattern(escape.CodePoint));
            }
            else if (c is '*' or '+' or '?' or '{' or '}' or ']')
            {
                throw Invalid($"unexpected '{c}'");
            }
            else
            {
                output.Append(CodePointPattern(SourceCodePoint()));
            }
        }

        private void Quantifier()
        {
            if (position >= pattern.Length)
            {
                return;
            }

            string text;
            var c = pattern[position];
            if (c is '*' or '+' or '?')
            {
                position++;
                text = char.ToString(c);
            }
            else if (TryRead('{'))
            {
                var min = Decimal();
                int? max = min;
                if (TryRead(','))
                {
                    max = position < pattern.Length && pattern[position] == '}' ? null : Decimal();
                }

                if (!TryRead('}'))
                {
                    throw Invalid("incomplete quantifier");
                }

                if (max < min)
                {
                    throw Invalid("numbers out of order in quantifier");
                }

                text = max is null
                    ? string.Create(CultureInfo.InvariantCulture, $"{{{min},}}")
                    : string.Create(CultureInfo.InvariantCulture, $"{{{min},{max}}}");
            }
            else
            {
                return;
            }

            if (TryRead('?'))
            {
                text += "?";
            }

            output.Append(text);
            RejectQuantifier();
        }

        private void RejectQuantifier()
        {
            if (position < pattern.Length && pattern[position] is '*' or '+' or '?' or '{')
            {
                throw Invalid("nothing to repeat");
            }
        }

        private int Decimal()
        {
            var start = position;
            while (position < pattern.Length && char.IsAsciiDigit(pattern[position]))
            {
                position++;
            }

            if (start == position)
            {
                throw Invalid("incomplete quantifier");
            }

            return int.TryParse(pattern.AsSpan(start, position - start), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                ? value
                : throw Unsupported("quantifier bounds above Int32.MaxValue");
        }

        private List<CodePointRange> CharacterClass()
        {
            var negated = TryRead('^');
            var ranges = new List<CodePointRange>();
            while (!TryRead(']'))
            {
                if (position >= pattern.Length)
                {
                    throw Invalid("unterminated character class");
                }

                var first = ClassAtom();
                if (position + 1 < pattern.Length && pattern[position] == '-' && pattern[position + 1] != ']')
                {
                    position++;
                    var last = ClassAtom();
                    if (first.Set is not null || last.Set is not null)
                    {
                        throw Invalid("a character class escape cannot bound a range");
                    }

                    if (first.CodePoint > last.CodePoint)
                    {
                        throw Invalid("range out of order in character class");
                    }

                    ranges.Add(new(first.CodePoint, last.CodePoint));
                }
                else if (first.Set is { } set)
                {
                    ranges.AddRange(set);
                }
                else
                {
                    ranges.Add(new(first.CodePoint, first.CodePoint));
                }
            }

            return negated ? Complement(ranges) : Normalize(ranges);
        }

        private EscapeResult ClassAtom() =>
            TryRead('\\') ? ReadEscape(inClass: true) : new EscapeResult(SourceCodePoint(), null);

        private EscapeResult ReadEscape(bool inClass)
        {
            if (position >= pattern.Length)
            {
                throw Invalid("'\\' at end of pattern");
            }

            var c = pattern[position++];
            return c switch
            {
                'd' => new(-1, Digits),
                'D' => new(-1, Complement(Digits)),
                's' => new(-1, Whitespace),
                'S' => new(-1, Complement(Whitespace)),
                'w' => new(-1, WordCharacters),
                'W' => new(-1, Complement(WordCharacters)),
                't' => new(0x09, null),
                'n' => new(0x0A, null),
                'v' => new(0x0B, null),
                'f' => new(0x0C, null),
                'r' => new(0x0D, null),
                '0' when position >= pattern.Length || !char.IsAsciiDigit(pattern[position]) => new(0, null),
                'x' => new(HexDigits(2), null),
                'u' => new(UnicodeEscape(), null),
                'b' when inClass => new(0x08, null),
                '-' when inClass => new('-', null),
                'b' or 'B' => throw Unsupported("word boundary assertions"),
                (>= '0' and <= '9') or 'k' => throw Unsupported("backreferences"),
                'p' or 'P' => throw Unsupported("Unicode property escapes"),
                'c' => throw Unsupported("control-letter escapes"),
                _ when "^$\\.*+?()[]{}|/".Contains(c, StringComparison.Ordinal) => new(c, null),
                _ => throw Invalid($"invalid escape '\\{c}'")
            };
        }

        private int UnicodeEscape()
        {
            int value;
            if (TryRead('{'))
            {
                var start = position;
                while (position < pattern.Length && char.IsAsciiHexDigit(pattern[position]))
                {
                    position++;
                }

                var digits = pattern.AsSpan(start, position - start);
                if (digits.IsEmpty || !TryRead('}'))
                {
                    throw Invalid("invalid \\u{...} escape");
                }

                if (!int.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value) ||
                    value is < 0 or > MaxCodePoint)
                {
                    throw Invalid("code point out of range");
                }
            }
            else
            {
                value = HexDigits(4);
                if (char.IsHighSurrogate((char)value) &&
                    position + 6 <= pattern.Length &&
                    pattern[position] == '\\' &&
                    pattern[position + 1] == 'u' &&
                    int.TryParse(pattern.AsSpan(position + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var low) &&
                    low is >= 0xDC00 and <= 0xDFFF)
                {
                    position += 6;
                    return char.ConvertToUtf32((char)value, (char)low);
                }
            }

            return value is >= 0xD800 and <= 0xDFFF ? throw Unsupported("lone surrogate escapes") : value;
        }

        private int HexDigits(int count)
        {
            if (position + count > pattern.Length ||
                !int.TryParse(pattern.AsSpan(position, count), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
            {
                throw Invalid("invalid hexadecimal escape");
            }

            position += count;
            return value;
        }

        private int SourceCodePoint()
        {
            var c = pattern[position++];
            if (!char.IsSurrogate(c))
            {
                return c;
            }

            if (char.IsHighSurrogate(c) && position < pattern.Length && char.IsLowSurrogate(pattern[position]))
            {
                return char.ConvertToUtf32(c, pattern[position++]);
            }

            throw Unsupported("lone surrogates in a pattern");
        }

        private bool TryRead(char c)
        {
            if (position < pattern.Length && pattern[position] == c)
            {
                position++;
                return true;
            }

            return false;
        }

        private ArgumentException Invalid(string message) =>
            new($"Invalid ECMA-262 pattern '{pattern}' at index {position}: {message}.");

        private NotSupportedException Unsupported(string feature) =>
            new($"The pattern '{pattern}' uses {feature}, which this translator does not support.");
    }
}
