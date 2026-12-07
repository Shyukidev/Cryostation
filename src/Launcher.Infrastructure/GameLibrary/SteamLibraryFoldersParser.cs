namespace Launcher.Infrastructure.GameLibrary;

public sealed record SteamLibraryFoldersParseResult(bool Succeeded, IReadOnlyList<string> LibraryPaths);

public static class SteamLibraryFoldersParser
{
    public static SteamLibraryFoldersParseResult Parse(string content)
    {
        ArgumentNullException.ThrowIfNull(content);

        try
        {
            var root = SteamKeyValuesParser.Parse(content);
            var libraries = root.TryGetValue("libraryfolders", out var value)
                && value is Dictionary<string, object> libraryObject
                    ? libraryObject
                    : root;
            var paths = new List<string>();

            foreach (var (key, entry) in libraries)
            {
                if (!int.TryParse(key, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out _))
                {
                    continue;
                }

                if (entry is string legacyPath)
                {
                    paths.Add(legacyPath);
                }
                else if (entry is Dictionary<string, object> entryObject
                    && entryObject.TryGetValue("path", out var pathValue)
                    && pathValue is string path)
                {
                    paths.Add(path);
                }
            }

            return new SteamLibraryFoldersParseResult(true, paths.AsReadOnly());
        }
        catch (FormatException)
        {
            return new SteamLibraryFoldersParseResult(false, []);
        }
    }
}

internal static class SteamKeyValuesParser
{
    private const int MaximumContentLength = 2 * 1024 * 1024;
    private const int MaximumTokenCount = 100_000;
    private const int MaximumDepth = 16;

    public static Dictionary<string, object> Parse(string content)
    {
        if (content.Length > MaximumContentLength)
        {
            throw new FormatException("The KeyValues document exceeds the supported size.");
        }

        var tokens = Tokenize(content);
        var index = 0;
        var root = ParseObject(tokens, ref index, depth: 0, expectsClose: false);
        if (index != tokens.Count)
        {
            throw new FormatException("Unexpected trailing KeyValues data.");
        }

        return root;
    }

    private static Dictionary<string, object> ParseObject(
        IReadOnlyList<Token> tokens,
        ref int index,
        int depth,
        bool expectsClose)
    {
        if (depth > MaximumDepth)
        {
            throw new FormatException("The KeyValues document is nested too deeply.");
        }

        var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        while (index < tokens.Count)
        {
            if (tokens[index].Kind == TokenKind.CloseBrace)
            {
                if (!expectsClose)
                {
                    throw new FormatException("Unexpected closing brace.");
                }

                index++;
                return values;
            }

            var key = tokens[index++];
            if (key.Kind != TokenKind.Value || index >= tokens.Count)
            {
                throw new FormatException("Expected a KeyValues key and value.");
            }

            object value;
            if (tokens[index].Kind == TokenKind.OpenBrace)
            {
                index++;
                value = ParseObject(tokens, ref index, depth + 1, expectsClose: true);
            }
            else if (tokens[index].Kind == TokenKind.Value)
            {
                value = tokens[index++].Value;
            }
            else
            {
                throw new FormatException("Expected a KeyValues value.");
            }

            if (!values.TryAdd(key.Value, value))
            {
                throw new FormatException("Duplicate KeyValues key.");
            }
        }

        if (expectsClose)
        {
            throw new FormatException("Unclosed KeyValues object.");
        }

        return values;
    }

    private static List<Token> Tokenize(string content)
    {
        var tokens = new List<Token>();
        var index = 0;
        while (index < content.Length)
        {
            var character = content[index];
            if (char.IsWhiteSpace(character))
            {
                index++;
                continue;
            }

            if (character == '/' && index + 1 < content.Length && content[index + 1] == '/')
            {
                index += 2;
                while (index < content.Length && content[index] is not '\r' and not '\n')
                {
                    index++;
                }

                continue;
            }

            if (character == '{')
            {
                tokens.Add(new Token(TokenKind.OpenBrace, string.Empty));
                index++;
            }
            else if (character == '}')
            {
                tokens.Add(new Token(TokenKind.CloseBrace, string.Empty));
                index++;
            }
            else if (character == '"')
            {
                tokens.Add(new Token(TokenKind.Value, ReadQuoted(content, ref index)));
            }
            else
            {
                var start = index;
                while (index < content.Length
                    && !char.IsWhiteSpace(content[index])
                    && content[index] is not '{' and not '}')
                {
                    if (content[index] == '/' && index + 1 < content.Length && content[index + 1] == '/')
                    {
                        break;
                    }

                    index++;
                }

                if (start == index)
                {
                    throw new FormatException("Invalid KeyValues token.");
                }

                tokens.Add(new Token(TokenKind.Value, content[start..index]));
            }

            if (tokens.Count > MaximumTokenCount)
            {
                throw new FormatException("The KeyValues document contains too many tokens.");
            }
        }

        return tokens;
    }

    private static string ReadQuoted(string content, ref int index)
    {
        index++;
        var value = new System.Text.StringBuilder();
        while (index < content.Length)
        {
            var character = content[index++];
            if (character == '"')
            {
                return value.ToString();
            }

            if (character != '\\')
            {
                value.Append(character);
                continue;
            }

            if (index >= content.Length)
            {
                throw new FormatException("Incomplete KeyValues escape sequence.");
            }

            value.Append(content[index++] switch
            {
                '"' => '"',
                '\\' => '\\',
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                var escaped => escaped
            });
        }

        throw new FormatException("Unclosed quoted KeyValues value.");
    }

    private readonly record struct Token(TokenKind Kind, string Value);

    private enum TokenKind
    {
        Value,
        OpenBrace,
        CloseBrace
    }
}
