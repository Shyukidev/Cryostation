using System.Globalization;
using System.Text;

namespace Launcher.Catalog.Tests;

/// <summary>
/// Checks the test-only <see cref="EcmaRegex"/> translator and <see cref="MiniJsonSchema"/>
/// validator against ECMA-262 and JSON Schema 2020-12, so that the schema consistency tests
/// cannot pass because of a validator bug.
/// </summary>
public sealed class MiniJsonSchemaTests
{
    [Fact]
    public void WhitespaceEscapeIsTheEcmaScriptSet()
    {
        var mismatches = new List<string>();
        for (var c = 0; c <= 0xFFFF; c++)
        {
            if (char.IsSurrogate((char)c))
            {
                continue;
            }

            var expected = c is 0x09 or 0x0A or 0x0B or 0x0C or 0x0D or 0x2028 or 0x2029 or 0xFEFF ||
                           CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;
            if (EcmaRegex.IsMatch(@"^\s$", char.ToString((char)c)) != expected)
            {
                mismatches.Add(c.ToString("X4", CultureInfo.InvariantCulture));
            }
        }

        Assert.Empty(mismatches);
    }

    [Fact]
    public void DotExcludesOnlyTheLineTerminators()
    {
        var excluded = new List<int>();
        for (var c = 0; c <= 0xFFFF; c++)
        {
            if (!char.IsSurrogate((char)c) && !EcmaRegex.IsMatch("^.$", char.ToString((char)c)))
            {
                excluded.Add(c);
            }
        }

        Assert.Equal([0x0A, 0x0D, 0x2028, 0x2029], excluded);
    }

    [Theory]
    [InlineData("^a$", "a", true)]
    [InlineData("^a$", "a\n", false)]
    [InlineData("a", "bab", true)]
    [InlineData("^(?:a|b)$", "ab", false)]
    [InlineData(@"^\d$", "\u0663", false)]
    [InlineData(@"^\w$", "\u00E9", false)]
    [InlineData(@"^\w+$", "aZ0_", true)]
    [InlineData(@"^\s$", "\u0085", false)]
    [InlineData("^.$", "\U0001F600", true)]
    [InlineData("^..$", "\U0001F600", false)]
    [InlineData("^[^a]$", "\U0001F600", true)]
    [InlineData("[^\\u{1F600}]", "\U0001F600", false)]
    [InlineData("^[\\u{1F600}-\\u{1F64F}]$", "\U0001F610", true)]
    [InlineData("^[\\u{1F600}-\\u{1F64F}]$", "\U0001F650", false)]
    [InlineData("^[\\u{10000}-\\u{10FFFF}]$", "\U0010FFFF", true)]
    [InlineData(@"^\uD83D\uDE00$", "\U0001F600", true)]
    [InlineData(@"^\x41\u0042\u{43}\0$", "ABC\0", true)]
    [InlineData("^[a-]+$", "a-a", true)]
    [InlineData(@"^[\]-{]+$", "^_`{", true)]
    [InlineData(@"^[\]-{]+$", "|", false)]
    [InlineData(@"^[\b\-]+$", "\b-", true)]
    [InlineData(@"^[\s\S]$", "\n", true)]
    [InlineData("^[]$", "a", false)]
    [InlineData("^[^]$", "\n", true)]
    [InlineData(@"^\.\/\*$", "./*", true)]
    [InlineData("^a{2,3}$", "aaaa", false)]
    [InlineData("^a{2,}$", "aaaa", true)]
    [InlineData("^a{2}?$", "aa", true)]
    [InlineData("^(?:ab)+$", "abab", true)]
    public void PatternsUseEcmaScriptUnicodeSemantics(string pattern, string input, bool expected) =>
        Assert.Equal(expected, EcmaRegex.IsMatch(pattern, input));

    [Fact]
    public void PatternsTreatLoneSurrogatesAsCodePoints()
    {
        Assert.True(EcmaRegex.IsMatch("^.$", "\uD800"));
        Assert.True(EcmaRegex.IsMatch("^.$", "\uDC00"));
        Assert.True(EcmaRegex.IsMatch("^..$", "\uD83D\uDE00\uDE00"));
        Assert.False(EcmaRegex.IsMatch("^[^a]{2}$", "\uD83D\uDE00"));
        Assert.True(EcmaRegex.IsMatch("^[^a]{2}$", "\uDE00\uD83D"));
    }

    [Theory]
    [InlineData("(?=a)")]
    [InlineData("(?<n>a)")]
    [InlineData(@"\bword")]
    [InlineData(@"(a)\1")]
    [InlineData(@"\p{L}")]
    [InlineData(@"\cA")]
    [InlineData(@"\uD800")]
    public void UnsupportedPatternSyntaxThrows(string pattern) =>
        Assert.Throws<NotSupportedException>(() => EcmaRegex.Translate(pattern));

    [Fact]
    public void LoneSurrogatesInPatternTextThrow() =>
        Assert.Throws<NotSupportedException>(() => EcmaRegex.Translate("a\uD800"));

    [Theory]
    [InlineData("a**")]
    [InlineData("a*??")]
    [InlineData("*a")]
    [InlineData("^*")]
    [InlineData("[z-a]")]
    [InlineData(@"[\d-z]")]
    [InlineData("a{2,1}")]
    [InlineData("a{,2}")]
    [InlineData("{1}")]
    [InlineData("]")]
    [InlineData("}")]
    [InlineData("(a")]
    [InlineData("a)")]
    [InlineData("[a")]
    [InlineData(@"\q")]
    [InlineData(@"\u{110000}")]
    [InlineData("a\\")]
    public void InvalidPatternSyntaxThrows(string pattern) =>
        Assert.Throws<ArgumentException>(() => EcmaRegex.Translate(pattern));

    [Theory]
    [InlineData("1", true)]
    [InlineData("1.0", true)]
    [InlineData("1e0", true)]
    [InlineData("10E-1", true)]
    [InlineData("-0", true)]
    [InlineData("1.5", false)]
    [InlineData("1e-1", false)]
    [InlineData("\"1\"", false)]
    public void IntegerTypeUsesTheMathematicalValue(string json, bool expected) =>
        AssertVerdict("""{"type":"integer"}""", json, expected);

    [Theory]
    [InlineData("""{"maximum":9007199254740992}""", "9007199254740992", true)]
    [InlineData("""{"maximum":9007199254740992}""", "9007199254740993", false)]
    [InlineData("""{"minimum":1}""", "0.99999999999999999999", false)]
    [InlineData("""{"minimum":1}""", "1.0", true)]
    [InlineData("""{"minimum":-1}""", "-1.5", false)]
    [InlineData("""{"maximum":-1}""", "-0.5", false)]
    [InlineData("""{"maximum":1e2}""", "100.0", true)]
    [InlineData("""{"maximum":1e2}""", "1e400", false)]
    [InlineData("""{"minimum":0}""", "\"text\"", true)]
    public void NumericBoundsAreExact(string schema, string json, bool expected) =>
        AssertVerdict(schema, json, expected);

    [Theory]
    [InlineData("""{"const":1}""", "1.0", true)]
    [InlineData("""{"const":{"a":1,"b":[1,2]}}""", """{"b":[1,2.0],"a":1}""", true)]
    [InlineData("""{"const":[1,2]}""", "[2,1]", false)]
    [InlineData("""{"const":"a"}""", "\"A\"", false)]
    [InlineData("""{"enum":["x",null]}""", "null", true)]
    [InlineData("""{"enum":["x",null]}""", "false", false)]
    [InlineData("""{"uniqueItems":true}""", "[1,1.0]", false)]
    [InlineData("""{"uniqueItems":true}""", """[{"a":1,"b":2},{"b":2,"a":1}]""", false)]
    [InlineData("""{"uniqueItems":true}""", "[1,\"1\",true]", true)]
    [InlineData("""{"uniqueItems":false}""", "[1,1]", true)]
    public void EqualityIsJsonSchemaEquality(string schema, string json, bool expected) =>
        AssertVerdict(schema, json, expected);

    [Theory]
    [InlineData("""{"maxLength":2}""", "\"\U0001F600\U0001F600\"", true)]
    [InlineData("""{"maxLength":1}""", "\"\U0001F600\U0001F600\"", false)]
    [InlineData("""{"maxLength":1}""", "\"\\uD83D\\uDE00\"", true)]
    [InlineData("""{"minLength":2}""", "\"\U0001F600\"", false)]
    [InlineData("""{"minLength":2}""", "7", true)]
    public void LengthsCountCodePoints(string schema, string json, bool expected) =>
        AssertVerdict(schema, json, expected);

    [Theory]
    [InlineData("""{"oneOf":[{"type":"integer"},{"type":"number"}]}""", "1.5", true)]
    [InlineData("""{"oneOf":[{"type":"integer"},{"type":"number"}]}""", "1", false)]
    [InlineData("""{"oneOf":[{"type":"integer"},{"type":"number"}]}""", "\"a\"", false)]
    [InlineData("""{"not":{"pattern":"^a"}}""", "\"abc\"", false)]
    [InlineData("""{"not":{"pattern":"^a"}}""", "\"bc\"", true)]
    [InlineData("""{"allOf":[{"minLength":2},{"maxLength":3}]}""", "\"abcd\"", false)]
    [InlineData("""{"allOf":[{"minLength":2},{"maxLength":3}]}""", "\"abc\"", true)]
    [InlineData("""{"$defs":{"short":{"maxLength":3}},"$ref":"#/$defs/short","minLength":2}""", "\"a\"", false)]
    [InlineData("""{"$defs":{"short":{"maxLength":3}},"$ref":"#/$defs/short","minLength":2}""", "\"abcd\"", false)]
    [InlineData("""{"$defs":{"short":{"maxLength":3}},"$ref":"#/$defs/short","minLength":2}""", "\"ab\"", true)]
    [InlineData("""{"additionalProperties":{"type":"string"}}""", """{"a":"x","b":1}""", false)]
    [InlineData("""{"properties":{"a":{"type":"string"}}}""", "[1]", true)]
    [InlineData("""{"type":["string","null"]}""", "null", true)]
    [InlineData("false", "1", false)]
    [InlineData("true", "1", true)]
    public void CombinatorsAndReferencesFollowTheSpecification(string schema, string json, bool expected) =>
        AssertVerdict(schema, json, expected);

    [Fact]
    public void EveryErrorIsReportedAtItsInstanceLocation()
    {
        const string schema = """
            {
              "type": "object",
              "required": ["id", "items"],
              "properties": {
                "items": { "type": "array", "items": { "type": "integer" }, "minItems": 1, "maxItems": 2 }
              },
              "additionalProperties": false
            }
            """;

        var errors = Validate(schema, """{"items":[1,"x",3],"extra":true}""");

        Assert.Equal(
            [
                "$.extra: is not a permitted property",
                "$.items: has more than 2 items",
                "$.items[1]: must be integer, not string",
                "$: is missing the required property 'id'"
            ],
            errors.Select(error => error.ToString()).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("""{"format":"email"}""")]
    [InlineData("""{"$defs":{"unused":{"exclusiveMinimum":0}}}""")]
    [InlineData("""{"properties":{"a":{"items":{"contains":{}}}}}""")]
    [InlineData("""{"$ref":"other.json#/x"}""")]
    [InlineData("""{"pattern":"\\p{L}"}""")]
    [InlineData("""{"$schema":"http://json-schema.org/draft-07/schema#"}""")]
    [InlineData("""{"type":"date"}""")]
    [InlineData("""{"maxLength":1.5}""")]
    [InlineData("""{"title":"a","title":"b"}""")]
    public void UnsupportedSchemasThrowWhenLoaded(string schema) =>
        Assert.Throws<NotSupportedException>(() => MiniJsonSchema.Parse(schema));

    [Fact]
    public void UnresolvableReferencesThrowWhenLoaded() =>
        Assert.Throws<ArgumentException>(() => MiniJsonSchema.Parse("""{"$ref":"#/$defs/missing"}"""));

    [Fact]
    public void DuplicateInstancePropertiesThrow()
    {
        var schema = MiniJsonSchema.Parse("{}");
        Assert.Throws<NotSupportedException>(() => schema.Validate(Encoding.UTF8.GetBytes("""{"a":{"b":1,"b":2}}""")));
    }

    private static void AssertVerdict(string schema, string json, bool expected)
    {
        var errors = Validate(schema, json);
        Assert.True(expected == (errors.Count == 0), $"Expected {(expected ? "valid" : "invalid")}; errors: {string.Join("; ", errors)}");
    }

    private static IReadOnlyList<SchemaError> Validate(string schema, string json) =>
        MiniJsonSchema.Parse(schema).Validate(Encoding.UTF8.GetBytes(json));
}
