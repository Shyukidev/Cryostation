using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace Launcher.Catalog.Tests;

/// <summary>A validation error: the instance location (reader style, such as <c>$.games[0].id</c>) and a reason.</summary>
internal sealed record SchemaError(string Path, string Message)
{
    public override string ToString() => $"{Path}: {Message}";
}

/// <summary>An exact JSON number, <c>Mantissa × 10^Exponent</c>, normalized so that equal values are equal records.</summary>
internal readonly record struct JsonNumber(BigInteger Mantissa, BigInteger Exponent)
{
    public bool IsInteger => Exponent >= 0;

    public static JsonNumber FromInteger(long value) => Parse(value.ToString(CultureInfo.InvariantCulture));

    public static JsonNumber Parse(JsonElement element) => Parse(element.GetRawText());

    /// <summary>Parses a number token that already satisfies the JSON grammar.</summary>
    public static JsonNumber Parse(string text)
    {
        var negative = text.StartsWith('-');
        var body = negative ? text[1..] : text;
        var exponent = BigInteger.Zero;
        var marker = body.IndexOfAny(['e', 'E']);
        if (marker >= 0)
        {
            exponent = BigInteger.Parse(body[(marker + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            body = body[..marker];
        }

        var point = body.IndexOf('.', StringComparison.Ordinal);
        if (point >= 0)
        {
            exponent -= body.Length - point - 1;
            body = body.Remove(point, 1);
        }

        var mantissa = BigInteger.Parse(body, NumberStyles.None, CultureInfo.InvariantCulture);
        if (mantissa.IsZero)
        {
            return new(BigInteger.Zero, BigInteger.Zero);
        }

        while (true)
        {
            var quotient = BigInteger.DivRem(mantissa, 10, out var remainder);
            if (!remainder.IsZero)
            {
                break;
            }

            mantissa = quotient;
            exponent++;
        }

        return new(negative ? -mantissa : mantissa, exponent);
    }

    public static int Compare(JsonNumber left, JsonNumber right)
    {
        var sign = left.Mantissa.Sign.CompareTo(right.Mantissa.Sign);
        if (sign != 0 || left.Mantissa.IsZero)
        {
            return sign;
        }

        // Both values have the same sign. Compare orders of magnitude, then the aligned digits.
        var magnitude = (Digits(left.Mantissa) + left.Exponent).CompareTo(Digits(right.Mantissa) + right.Exponent);
        if (magnitude == 0)
        {
            var leftDigits = BigInteger.Abs(left.Mantissa);
            var rightDigits = BigInteger.Abs(right.Mantissa);
            var shift = (int)(left.Exponent - right.Exponent);
            if (shift > 0)
            {
                leftDigits *= BigInteger.Pow(10, shift);
            }
            else
            {
                rightDigits *= BigInteger.Pow(10, -shift);
            }

            magnitude = leftDigits.CompareTo(rightDigits);
        }

        return left.Mantissa.Sign * magnitude;
    }

    private static int Digits(BigInteger value) => BigInteger.Abs(value).ToString(CultureInfo.InvariantCulture).Length;
}

/// <summary>
/// A small, strict JSON Schema 2020-12 validator for exactly the keywords that the published
/// schemas use, so tests can check the schemas against the readers without a third-party
/// validator. Unknown keywords, non-local references and unsupported pattern syntax throw when a
/// schema is loaded, so a schema change that needs other semantics fails loudly instead of being
/// skipped. Numbers are compared exactly, lengths count code points, and patterns use
/// <see cref="EcmaRegex"/>.
/// </summary>
internal sealed class MiniJsonSchema
{
    private const string Dialect = "https://json-schema.org/draft/2020-12/schema";

    private static readonly HashSet<string> TypeNames = new(StringComparer.Ordinal)
    {
        "null", "boolean", "object", "array", "number", "string", "integer"
    };

    private readonly JsonElement root;
    private readonly ConcurrentDictionary<string, JsonElement> references = new(StringComparer.Ordinal);

    private MiniJsonSchema(JsonElement root)
    {
        this.root = root;
        RejectDuplicateProperties(root, "#");
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("$schema", out var dialect) &&
            !string.Equals(dialect.GetString(), Dialect, StringComparison.Ordinal))
        {
            throw new NotSupportedException($"Only the {Dialect} dialect is supported.");
        }

        CheckSchema(root, "#");
    }

    public static MiniJsonSchema Load(string path) => Parse(File.ReadAllText(path));

    public static MiniJsonSchema Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return new MiniJsonSchema(document.RootElement.Clone());
    }

    /// <summary>Validates UTF-8 JSON against the schema at <paramref name="schemaPointer"/> and returns every error found.</summary>
    public IReadOnlyList<SchemaError> Validate(byte[] json, string schemaPointer = "#")
    {
        using var document = JsonDocument.Parse(json);
        return Validate(document.RootElement, schemaPointer);
    }

    public IReadOnlyList<SchemaError> Validate(JsonElement instance, string schemaPointer = "#")
    {
        // JSON Schema does not define which duplicate wins, and the readers reject duplicates first.
        RejectDuplicateProperties(instance, "$");
        var errors = new List<SchemaError>();
        var valid = Evaluate(instance, Resolve(schemaPointer), "$", errors);
        if (valid == errors.Count > 0)
        {
            throw new InvalidOperationException("The validator's result and its error list disagree.");
        }

        return errors;
    }

    private static void RejectDuplicateProperties(JsonElement element, string location)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    throw new NotSupportedException($"Duplicate property '{property.Name}' at {location}.");
                }

                RejectDuplicateProperties(property.Value, $"{location}.{property.Name}");
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in element.EnumerateArray())
            {
                RejectDuplicateProperties(item, Item(location, index++));
            }
        }
    }

    private static string Item(string location, int index) =>
        string.Create(CultureInfo.InvariantCulture, $"{location}[{index}]");

    /// <summary>Checks the shape of every keyword at load time, so evaluation can trust the schema.</summary>
    private void CheckSchema(JsonElement schema, string pointer)
    {
        if (schema.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return;
        }

        Require(schema.ValueKind == JsonValueKind.Object, pointer, "must be a schema object or boolean");
        foreach (var keyword in schema.EnumerateObject())
        {
            var value = keyword.Value;
            var at = $"{pointer}/{EscapeToken(keyword.Name)}";
            switch (keyword.Name)
            {
                case "$schema":
                    Require(pointer == "#", at, "is only supported at the root");
                    break;
                case "title" or "description":
                    Require(value.ValueKind == JsonValueKind.String, at, "must be a string");
                    break;
                case "$defs" or "properties":
                    Require(value.ValueKind == JsonValueKind.Object, at, "must be an object");
                    foreach (var child in value.EnumerateObject())
                    {
                        CheckSchema(child.Value, $"{at}/{EscapeToken(child.Name)}");
                    }

                    break;
                case "additionalProperties" or "items" or "not":
                    CheckSchema(value, at);
                    break;
                case "allOf" or "oneOf":
                    Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0, at, "must be a non-empty array");
                    var index = 0;
                    foreach (var child in value.EnumerateArray())
                    {
                        CheckSchema(child, $"{at}/{index++}");
                    }

                    break;
                case "$ref":
                    Require(value.ValueKind == JsonValueKind.String, at, "must be a string");
                    _ = Resolve(value.GetString()!);
                    break;
                case "type":
                    List<JsonElement> names = value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray()] : [value];
                    Require(
                        names.Count > 0 && names.All(name => name.ValueKind == JsonValueKind.String && TypeNames.Contains(name.GetString()!)),
                        at,
                        "must name JSON Schema types");
                    break;
                case "required":
                    Require(
                        value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(name => name.ValueKind == JsonValueKind.String),
                        at,
                        "must be an array of strings");
                    break;
                case "minItems" or "maxItems" or "minLength" or "maxLength":
                    Require(
                        value.ValueKind == JsonValueKind.Number && JsonNumber.Parse(value) is { IsInteger: true, Mantissa.Sign: >= 0 },
                        at,
                        "must be a non-negative integer");
                    break;
                case "minimum" or "maximum":
                    Require(value.ValueKind == JsonValueKind.Number, at, "must be a number");
                    break;
                case "uniqueItems":
                    Require(value.ValueKind is JsonValueKind.True or JsonValueKind.False, at, "must be a boolean");
                    break;
                case "pattern":
                    Require(value.ValueKind == JsonValueKind.String, at, "must be a string");
                    _ = EcmaRegex.Translate(value.GetString()!);
                    break;
                case "enum":
                    Require(value.ValueKind == JsonValueKind.Array, at, "must be an array");
                    break;
                case "const":
                    break;
                default:
                    throw new NotSupportedException($"The keyword at {at} is not supported by this validator.");
            }
        }
    }

    private static void Require(bool condition, string pointer, string message)
    {
        if (!condition)
        {
            throw new NotSupportedException($"The schema value at {pointer} {message}.");
        }
    }

    private static string EscapeToken(string name) =>
        name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private JsonElement Resolve(string reference) => references.GetOrAdd(reference, ResolvePointer);

    private JsonElement ResolvePointer(string reference)
    {
        if (reference != "#" && !reference.StartsWith("#/", StringComparison.Ordinal))
        {
            throw new NotSupportedException($"Only local JSON Pointer references are supported, not '{reference}'.");
        }

        var current = root;
        foreach (var token in reference.Length == 1 ? [] : reference[2..].Split('/'))
        {
            if (token.Contains('%', StringComparison.Ordinal))
            {
                throw new NotSupportedException($"Percent-encoded references such as '{reference}' are not supported.");
            }

            var name = token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(name, out var child))
            {
                current = child;
            }
            else if (current.ValueKind == JsonValueKind.Array &&
                     int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
                     index < current.GetArrayLength())
            {
                current = current[index];
            }
            else
            {
                throw new ArgumentException($"The reference '{reference}' does not resolve.", nameof(reference));
            }
        }

        return current;
    }

    /// <summary>
    /// Applies every keyword of <paramref name="schema"/> without short-circuiting, so that all
    /// errors are reported. <paramref name="errors"/> is null inside <c>not</c> and <c>oneOf</c>,
    /// whose subschema failures are expected and are not errors of the instance.
    /// </summary>
    private bool Evaluate(JsonElement instance, JsonElement schema, string path, List<SchemaError>? errors)
    {
        if (schema.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return schema.ValueKind == JsonValueKind.True || Fail(errors, path, "is not allowed by a false schema");
        }

        if (schema.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("The pointer does not identify a schema.", nameof(schema));
        }

        var valid = true;
        foreach (var keyword in schema.EnumerateObject())
        {
            var value = keyword.Value;
            valid &= keyword.Name switch
            {
                "$ref" => Evaluate(instance, Resolve(value.GetString()!), path, errors),
                "allOf" => value.EnumerateArray().Aggregate(true, (all, item) => Evaluate(instance, item, path, errors) & all),
                "oneOf" => CheckOneOf(instance, value, path, errors),
                "not" => !Evaluate(instance, value, path, null) || Fail(errors, path, "matches a schema that it must not match"),
                "type" => CheckType(instance, value, path, errors),
                "enum" => value.EnumerateArray().Any(option => JsonEquals(instance, option)) ||
                          Fail(errors, path, $"is not one of {value.GetRawText()}"),
                "const" => JsonEquals(instance, value) || Fail(errors, path, $"must equal {value.GetRawText()}"),
                "properties" => CheckProperties(instance, value, path, errors),
                "additionalProperties" => CheckAdditionalProperties(instance, schema, value, path, errors),
                "required" => CheckRequired(instance, value, path, errors),
                "items" => CheckItems(instance, value, path, errors),
                "minItems" => instance.ValueKind != JsonValueKind.Array ||
                              CompareCount(instance.GetArrayLength(), value) >= 0 ||
                              Fail(errors, path, $"has fewer than {value.GetRawText()} items"),
                "maxItems" => instance.ValueKind != JsonValueKind.Array ||
                              CompareCount(instance.GetArrayLength(), value) <= 0 ||
                              Fail(errors, path, $"has more than {value.GetRawText()} items"),
                "uniqueItems" => CheckUniqueItems(instance, value, path, errors),
                "minLength" => instance.ValueKind != JsonValueKind.String ||
                               CompareCount(CodePoints(instance), value) >= 0 ||
                               Fail(errors, path, $"is shorter than {value.GetRawText()} code points"),
                "maxLength" => instance.ValueKind != JsonValueKind.String ||
                               CompareCount(CodePoints(instance), value) <= 0 ||
                               Fail(errors, path, $"is longer than {value.GetRawText()} code points"),
                "pattern" => instance.ValueKind != JsonValueKind.String ||
                             EcmaRegex.IsMatch(value.GetString()!, instance.GetString()!) ||
                             Fail(errors, path, $"does not match {value.GetRawText()}"),
                "minimum" => instance.ValueKind != JsonValueKind.Number ||
                             JsonNumber.Compare(JsonNumber.Parse(instance), JsonNumber.Parse(value)) >= 0 ||
                             Fail(errors, path, $"is less than {value.GetRawText()}"),
                "maximum" => instance.ValueKind != JsonValueKind.Number ||
                             JsonNumber.Compare(JsonNumber.Parse(instance), JsonNumber.Parse(value)) <= 0 ||
                             Fail(errors, path, $"is greater than {value.GetRawText()}"),
                _ => true
            };
        }

        return valid;
    }

    private bool CheckOneOf(JsonElement instance, JsonElement alternatives, string path, List<SchemaError>? errors)
    {
        var matches = alternatives.EnumerateArray().Count(alternative => Evaluate(instance, alternative, path, null));
        return matches == 1 || Fail(errors, path, $"matches {matches} oneOf alternatives instead of exactly one");
    }

    private bool CheckProperties(JsonElement instance, JsonElement properties, string path, List<SchemaError>? errors)
    {
        var valid = true;
        if (instance.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in properties.EnumerateObject())
            {
                if (instance.TryGetProperty(property.Name, out var value))
                {
                    valid &= Evaluate(value, property.Value, $"{path}.{property.Name}", errors);
                }
            }
        }

        return valid;
    }

    private bool CheckAdditionalProperties(
        JsonElement instance,
        JsonElement schema,
        JsonElement additional,
        string path,
        List<SchemaError>? errors)
    {
        var valid = true;
        if (instance.ValueKind == JsonValueKind.Object)
        {
            var declared = schema.TryGetProperty("properties", out var properties) ? properties : default;
            foreach (var property in instance.EnumerateObject())
            {
                if (declared.ValueKind != JsonValueKind.Object || !declared.TryGetProperty(property.Name, out _))
                {
                    var location = $"{path}.{property.Name}";
                    valid &= additional.ValueKind == JsonValueKind.False
                        ? Fail(errors, location, "is not a permitted property")
                        : Evaluate(property.Value, additional, location, errors);
                }
            }
        }

        return valid;
    }

    private bool CheckItems(JsonElement instance, JsonElement items, string path, List<SchemaError>? errors)
    {
        var valid = true;
        if (instance.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in instance.EnumerateArray())
            {
                valid &= Evaluate(item, items, Item(path, index++), errors);
            }
        }

        return valid;
    }

    private static bool CheckType(JsonElement instance, JsonElement type, string path, List<SchemaError>? errors)
    {
        List<string> names = type.ValueKind == JsonValueKind.Array
            ? [.. type.EnumerateArray().Select(name => name.GetString()!)]
            : [type.GetString()!];
        return names.Any(name => HasType(instance, name)) ||
               Fail(errors, path, $"must be {string.Join(" or ", names)}, not {KindName(instance)}");
    }

    private static bool HasType(JsonElement instance, string name) => name switch
    {
        "null" => instance.ValueKind == JsonValueKind.Null,
        "boolean" => instance.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "object" => instance.ValueKind == JsonValueKind.Object,
        "array" => instance.ValueKind == JsonValueKind.Array,
        "string" => instance.ValueKind == JsonValueKind.String,
        "number" => instance.ValueKind == JsonValueKind.Number,
        "integer" => instance.ValueKind == JsonValueKind.Number && JsonNumber.Parse(instance).IsInteger,
        _ => throw new NotSupportedException($"Unknown type '{name}'.")
    };

    private static string KindName(JsonElement instance) => instance.ValueKind switch
    {
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        _ => "null"
    };

    private static bool CheckRequired(JsonElement instance, JsonElement required, string path, List<SchemaError>? errors)
    {
        var valid = true;
        if (instance.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in required.EnumerateArray())
            {
                if (!instance.TryGetProperty(name.GetString()!, out _))
                {
                    valid &= Fail(errors, path, $"is missing the required property '{name.GetString()}'");
                }
            }
        }

        return valid;
    }

    private static bool CheckUniqueItems(JsonElement instance, JsonElement unique, string path, List<SchemaError>? errors)
    {
        if (instance.ValueKind != JsonValueKind.Array || unique.ValueKind != JsonValueKind.True)
        {
            return true;
        }

        var items = instance.EnumerateArray().ToList();
        for (var i = 0; i < items.Count; i++)
        {
            for (var j = i + 1; j < items.Count; j++)
            {
                if (JsonEquals(items[i], items[j]))
                {
                    return Fail(errors, path, string.Create(CultureInfo.InvariantCulture, $"has equal items at {i} and {j}"));
                }
            }
        }

        return true;
    }

    private static int CodePoints(JsonElement text) => text.GetString()!.EnumerateRunes().Count();

    private static int CompareCount(int count, JsonElement limit) =>
        JsonNumber.Compare(JsonNumber.FromInteger(count), JsonNumber.Parse(limit));

    /// <summary>JSON Schema equality: numbers by mathematical value, strings ordinally, objects regardless of order.</summary>
    private static bool JsonEquals(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }

        return left.ValueKind switch
        {
            JsonValueKind.Number => JsonNumber.Parse(left) == JsonNumber.Parse(right),
            JsonValueKind.String => string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal),
            JsonValueKind.Array => left.GetArrayLength() == right.GetArrayLength() &&
                                   left.EnumerateArray().Zip(right.EnumerateArray()).All(pair => JsonEquals(pair.First, pair.Second)),
            JsonValueKind.Object => left.EnumerateObject().Count() == right.EnumerateObject().Count() &&
                                    left.EnumerateObject().All(property =>
                                        right.TryGetProperty(property.Name, out var other) && JsonEquals(property.Value, other)),
            _ => true
        };
    }

    private static bool Fail(List<SchemaError>? errors, string path, string message)
    {
        errors?.Add(new SchemaError(path, message));
        return false;
    }
}
