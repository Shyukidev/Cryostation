namespace Launcher.Catalog.Tests;

/// <summary>The exact <see cref="PackagePath.Validate"/> reasons.</summary>
internal static class PathReasons
{
    public const string Empty = "must not be empty";
    public const string TooLong = "must not exceed 240 characters";
    public const string NotPrintable = "must contain printable ASCII characters only";
    public const string ForbiddenCharacter = "must not contain backslashes, colons, or Windows wildcard characters";
    public const string TooDeep = "must not be nested more than 16 levels deep";
    public const string EmptyComponent = "must be relative and must not contain empty components";
    public const string DotComponent = "must not contain '.' or '..' components";
    public const string LongComponent = "must not contain components longer than 128 characters";
    public const string ComponentEdge = "must not contain components with a leading space or a trailing dot or space";
    public const string DeviceName = "must not use a reserved Windows device name";
    public const string ShortName = "must not contain '~' followed by a digit, which can alias a Windows short name";
}

/// <summary>Package paths with their expected verdicts, shared by the reader and schema tests.</summary>
public static class PackagePathCorpus
{
    internal static IReadOnlyList<string> Valid { get; } =
    [
        "a",
        "ModOne.dll",
        "BepInEx/plugins/ModOne/ModOne.dll",
        "bin/Game Two.exe",
        "file.tar.gz",
        ".hidden",
        "..hidden",
        "a/.config/b",
        "a~b",
        "~a",
        "a~",
        "a~.txt",
        "CONSOLE.txt",
        "my-CON.txt",
        "a/CONx",
        "COM10.txt",
        "LPT.txt",
        "CON_1",
        "special !#$%&'()+,-;=@[]^_`{}~.txt",
        new string('c', 128),
        new string('a', 128) + "/" + new string('b', 111),
        string.Join('/', Enumerable.Repeat("a", 16)),
        string.Join('/', Enumerable.Repeat(new string('d', 14), 16))
    ];

    internal static IReadOnlyList<(string Path, string Reason)> Invalid { get; } =
    [
        ("", PathReasons.Empty),
        (new string('a', 241), PathReasons.TooLong),
        (new string('a', 240) + "\\", PathReasons.TooLong),
        (string.Join('/', Enumerable.Repeat(new string('d', 14), 17)), PathReasons.TooLong),
        ("a\u0000b", PathReasons.NotPrintable),
        ("a\tb", PathReasons.NotPrintable),
        ("a\nb", PathReasons.NotPrintable),
        ("a\u007Fb", PathReasons.NotPrintable),
        ("caf\u00E9.txt", PathReasons.NotPrintable),
        ("a\u2215b", PathReasons.NotPrintable),
        ("\uFF0E\uFF0E/a", PathReasons.NotPrintable),
        ("\u0001*", PathReasons.NotPrintable),
        ("a\\b", PathReasons.ForbiddenCharacter),
        ("C:/a", PathReasons.ForbiddenCharacter),
        ("a:stream", PathReasons.ForbiddenCharacter),
        ("a<b", PathReasons.ForbiddenCharacter),
        ("a>b", PathReasons.ForbiddenCharacter),
        ("a\"b", PathReasons.ForbiddenCharacter),
        ("a|b", PathReasons.ForbiddenCharacter),
        ("a?b", PathReasons.ForbiddenCharacter),
        ("a*b", PathReasons.ForbiddenCharacter),
        ("a*\u0001", PathReasons.ForbiddenCharacter),
        ("\\\\server/share", PathReasons.ForbiddenCharacter),
        ("../a\\b", PathReasons.ForbiddenCharacter),
        (string.Join('/', Enumerable.Repeat("a", 17)), PathReasons.TooDeep),
        ("/" + string.Join('/', Enumerable.Repeat("a", 16)), PathReasons.TooDeep),
        ("/a", PathReasons.EmptyComponent),
        ("a/", PathReasons.EmptyComponent),
        ("a//b", PathReasons.EmptyComponent),
        ("/", PathReasons.EmptyComponent),
        (".", PathReasons.DotComponent),
        ("..", PathReasons.DotComponent),
        ("./a", PathReasons.DotComponent),
        ("a/.", PathReasons.DotComponent),
        ("a/../b", PathReasons.DotComponent),
        ("../../evil.dll", PathReasons.DotComponent),
        ("a/../CON", PathReasons.DotComponent),
        (new string('a', 129), PathReasons.LongComponent),
        ("x/" + new string('a', 129), PathReasons.LongComponent),
        (" a", PathReasons.ComponentEdge),
        ("a ", PathReasons.ComponentEdge),
        ("a.", PathReasons.ComponentEdge),
        ("...", PathReasons.ComponentEdge),
        ("a/b.", PathReasons.ComponentEdge),
        ("dir./a", PathReasons.ComponentEdge),
        ("a/ b", PathReasons.ComponentEdge),
        ("CON ", PathReasons.ComponentEdge),
        ("CON.", PathReasons.ComponentEdge),
        ("CON", PathReasons.DeviceName),
        ("con", PathReasons.DeviceName),
        ("CON.txt", PathReasons.DeviceName),
        ("CON .txt", PathReasons.DeviceName),
        ("Con  .tar.gz", PathReasons.DeviceName),
        ("a/NUL.tar.gz", PathReasons.DeviceName),
        ("aux", PathReasons.DeviceName),
        ("PRN", PathReasons.DeviceName),
        ("COM0", PathReasons.DeviceName),
        ("com9.log", PathReasons.DeviceName),
        ("LPT0", PathReasons.DeviceName),
        ("lpt9.log", PathReasons.DeviceName),
        ("CONIN$", PathReasons.DeviceName),
        ("conout$.txt", PathReasons.DeviceName),
        ("CLOCK$", PathReasons.DeviceName),
        ("CON/a", PathReasons.DeviceName),
        ("CON/..", PathReasons.DeviceName),
        ("PROGRA~1", PathReasons.ShortName),
        ("a/b~9.txt", PathReasons.ShortName),
        ("MODONE~1/readme.txt", PathReasons.ShortName)
    ];

    public static TheoryData<string> ValidPaths => TestData.Names(Valid);

    public static TheoryData<string, string> InvalidPaths
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var (path, reason) in Invalid)
            {
                data.Add(path, reason);
            }

            return data;
        }
    }

    /// <summary>
    /// Deterministic paths built from components that sit on rule boundaries, for comparing
    /// the reader with the published schema beyond the hand-written corpus.
    /// </summary>
    internal static IEnumerable<string> Generated(int count, int seed)
    {
        string[] components =
        [
            "a", "B", "file.txt", ".", "..", "...", ".a", "a.", " a", "a ", "a b", "", "~", "~1", "a~1", "x~y",
            "CON", "con.txt", "CON .x", "CONIN$", "conout$", "CLOCK$", "COM0", "com1.a", "COM10", "LPT9", "lpt",
            "NUL", "aux.tar", "PRN ", "a:b", "a\\b", "a*", "?", "<>", "|", "\"", "\t", "\u00E9", "\u007F",
            new string('m', 127), new string('n', 128), new string('o', 129)
        ];

        var random = new Random(seed);
        for (var i = 0; i < count; i++)
        {
            var depth = random.Next(1, 19);
            var parts = new string[depth];
            for (var j = 0; j < depth; j++)
            {
                parts[j] = components[random.Next(components.Length)];
            }

            yield return string.Join('/', parts);
        }
    }
}
