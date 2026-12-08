using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Launcher.Core.Catalog;
using Launcher.Core.Mods;
using Launcher.Infrastructure.Diagnostics;
using Launcher.Infrastructure.Logging;

namespace Launcher.Infrastructure.Tests;

/// <summary>
/// The local diagnostics bundle against a temporary data root that mirrors
/// %LOCALAPPDATA%\UniversalModLauncher. Nothing outside the temporary directory is read or written.
/// </summary>
public sealed class DiagnosticsExportTests : IDisposable
{
    private const string UserName = "Jane Q. Tester";
    private const string ProfileFolder = "jtester";
    private const string ProfilePath = @"C:\Users\jtester";
    private const string MachineName = "JANE-PC";

    private static readonly DiagnosticsIdentity Identity = new(UserName, ProfilePath, MachineName);
    private static readonly string[] PrivateNames = [UserName, ProfileFolder, MachineName, "Tester", @"D:\Games", "SecretProject"];

    private readonly TemporaryDirectory _temporary = new();
    private readonly string _dataRoot;
    private readonly string _logs;
    private readonly string _crashes;
    private readonly string _output;
    private readonly string _destination;

    public DiagnosticsExportTests()
    {
        _dataRoot = Directory.CreateDirectory(Path.Combine(_temporary.Path, "UniversalModLauncher")).FullName;
        _logs = Directory.CreateDirectory(Path.Combine(_dataRoot, "logs")).FullName;
        _crashes = Directory.CreateDirectory(Path.Combine(_dataRoot, "crashes")).FullName;
        _output = Directory.CreateDirectory(Path.Combine(_temporary.Path, "output")).FullName;
        _destination = Path.Combine(_output, "cryostation-diagnostics.zip");
    }

    public void Dispose() => _temporary.Dispose();

    [Fact]
    public async Task TheBundleHoldsOnlyTheAllowlistedLogsCrashReportsAndGeneratedDocuments()
    {
        WriteLog("launcher-20261126.jsonl", Line("Launcher started"), daysOld: 1);
        WriteLog("launcher-20261127.jsonl", Line("Navigation changed to settings"), daysOld: 0);
        WriteCrash("crash-0123456789abcdef0123456789abcdef.json", """{"schema":1,"category":"InvalidOperation"}""");
        // Everything below must stay out: other data folders, foreign names and nested folders.
        File.WriteAllText(Path.Combine(_dataRoot, "launcher.db"), "SENTINEL-LIBRARY-DATABASE");
        WriteSentinel("installations", "installations.db", "SENTINEL-OWNERSHIP-DATABASE");
        WriteSentinel(Path.Combine("downloads", "packages"), "abc.umod", "SENTINEL-PACKAGE");
        WriteSentinel("catalog", "catalog.json", "SENTINEL-CATALOG");
        File.WriteAllText(Path.Combine(_logs, "notes.txt"), "SENTINEL-FOREIGN-LOG-FILE");
        File.WriteAllText(Path.Combine(_logs, "launcher-20261127.jsonl.bak"), "SENTINEL-BACKUP");
        File.WriteAllText(Path.Combine(_logs, "launcher.db"), "SENTINEL-PLANTED-DATABASE");
        File.WriteAllText(Path.Combine(_logs, "xlauncher-20261127.jsonl"), "SENTINEL-PREFIXED");
        WriteSentinel(Path.Combine("logs", "nested"), "launcher-20261125.jsonl", "SENTINEL-NESTED-LOG");
        File.WriteAllText(Path.Combine(_crashes, "secret.json"), "SENTINEL-FOREIGN-CRASH-FILE");
        File.WriteAllText(Path.Combine(_crashes, "crash-0123.json"), "SENTINEL-SHORT-CRASH-NAME");
        File.WriteAllText(Path.Combine(_crashes, "crash-0123456789abcdef0123456789abcdef.tmp"), "SENTINEL-UNFINISHED-REPORT");
        var mods = new InstalledModsSnapshot(
            [
                new InstalledModInfo("skul", "skul-coop", SemanticVersion.Parse("0.4.1"), HasPreloaderPatcher: true),
                new InstalledModInfo("inscryption", "cryostation-sample", SemanticVersion.Parse("1.0.0"))
            ],
            IsDevelopmentPreview: false);

        var result = await CreateExporter(() => mods).ExportAsync(_destination, overwrite: false, TestContext.Current.CancellationToken);

        Assert.Equal(DiagnosticsExportOutcome.Exported, result.Outcome);
        Assert.Equal(3, result.IncludedFileCount);
        Assert.Equal(0, result.OmittedFileCount);
        Assert.False(result.Truncated);
        Assert.Equal(new FileInfo(_destination).Length, result.BundleBytes);
        var entries = ReadBundle();
        Assert.Equal(
            [
                "crashes-crash-0123456789abcdef0123456789abcdef.json",
                "environment.json",
                "installed-mods.json",
                "logs-launcher-20261126.jsonl",
                "logs-launcher-20261127.jsonl",
                "manifest.json"
            ],
            entries.Keys.Order(StringComparer.Ordinal));
        Assert.All(entries.Values, text => Assert.DoesNotContain("SENTINEL", text, StringComparison.Ordinal));
        Assert.Contains("Navigation changed to settings", entries["logs-launcher-20261127.jsonl"], StringComparison.Ordinal);
        Assert.Contains("InvalidOperation", entries["crashes-crash-0123456789abcdef0123456789abcdef.json"], StringComparison.Ordinal);

        using var environment = JsonDocument.Parse(entries["environment.json"]);
        Assert.Equal("Cryostation", environment.RootElement.GetProperty("application").GetString());
        Assert.Equal(
            typeof(DiagnosticsExporter).Assembly.GetName().Version!.ToString(),
            environment.RootElement.GetProperty("applicationVersion").GetString());
        Assert.Equal(
            System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            environment.RootElement.GetProperty("runtime").GetString());
        Assert.Equal(
            System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            environment.RootElement.GetProperty("operatingSystem").GetString());

        using var installed = JsonDocument.Parse(entries["installed-mods.json"]);
        Assert.True(installed.RootElement.GetProperty("available").GetBoolean());
        Assert.Equal(
            [("inscryption", "cryostation-sample", "1.0.0", false), ("skul", "skul-coop", "0.4.1", true)],
            installed.RootElement.GetProperty("mods").EnumerateArray().Select(mod => (
                mod.GetProperty("gameId").GetString()!,
                mod.GetProperty("modId").GetString()!,
                mod.GetProperty("version").GetString()!,
                // ADR 0015, section 9: one boolean per mod, nothing about its files.
                mod.GetProperty("hasPreloaderPatcher").GetBoolean())));

        using var manifest = JsonDocument.Parse(entries["manifest.json"]);
        Assert.Equal("cryostation-diagnostics", manifest.RootElement.GetProperty("format").GetString());
        Assert.False(manifest.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Equal(
            entries.Keys.Where(name => name != "manifest.json").Order(StringComparer.Ordinal),
            manifest.RootElement.GetProperty("entries").EnumerateArray()
                .Select(entry => entry.GetProperty("name").GetString()!).Order(StringComparer.Ordinal));
        Assert.Equal("read", manifest.RootElement.GetProperty("sources").GetProperty("logs").GetProperty("status").GetString());
        Assert.Empty(manifest.RootElement.GetProperty("omitted").EnumerateArray());

        // Only the bundle is left beside the destination, and the sources are untouched.
        Assert.Equal([_destination], Directory.GetFileSystemEntries(_output));
        Assert.Equal("SENTINEL-FOREIGN-LOG-FILE", File.ReadAllText(Path.Combine(_logs, "notes.txt")));
    }

    [Fact]
    public async Task UserNameProfilePathMachineNameAndDrivePathsAreRedactedInJsonLinesAndStackTraces()
    {
        var jsonLine = JsonSerializer.Serialize(new
        {
            Timestamp = "2026-11-27T10:00:00Z",
            Level = "Error",
            MessageTemplate = "Reading {Path} failed for {User} on {Machine}",
            Properties = new
            {
                Path = @"C:\Users\jtester\AppData\Local\UniversalModLauncher\launcher.db",
                User = UserName,
                Machine = "jane-pc",
                Quoted = "the folder \"C:\\Users\\jtester\\\" was not found",
                Game = @"D:\Games\Inscryption\BepInEx\plugins\SecretProject\mod.dll",
                Share = @"\\JANE-PC\share\SecretProject\notes.txt",
                Uri = "file:///C:/Users/jtester/Documents/SecretProject/readme.txt",
                Kept = "exit code 3 after 12 ms"
            },
            Exception = "System.IO.FileNotFoundException: Could not find file 'C:\\Users\\jtester\\Saved Games\\SecretProject\\save 1.dat'.\r\n"
                + "   at Launcher.App.Program.Main(String[] args) in C:\\Users\\jtester\\source\\SecretProject\\Program.cs:line 42\r\n"
                + "   at Launcher.App.Start() in D:\\Games\\build\\Start.cs:line 7"
        });
        WriteLog("launcher-20261127.jsonl", jsonLine + "\n" + Line("Second event for JANE-PC and jTester"), daysOld: 0);
        WriteCrash(
            "crash-00000000000000000000000000000001.json",
            "   at Launcher.App.Program.Main() in C:\\Users\\jtester\\source\\SecretProject\\Program.cs:line 42\n"
            + "user=JANE Q. TESTER machine=Jane-PC home=C:/Users/jtester");

        var result = await CreateExporter().ExportAsync(_destination, overwrite: false, TestContext.Current.CancellationToken);

        Assert.Equal(DiagnosticsExportOutcome.Exported, result.Outcome);
        var entries = ReadBundle();
        Assert.All(entries, entry => Assert.All(PrivateNames, name =>
            Assert.DoesNotContain(name, entry.Value, StringComparison.OrdinalIgnoreCase)));
        Assert.All(entries.Values, text => Assert.DoesNotContain(@"C:\", text, StringComparison.OrdinalIgnoreCase));
        Assert.All(entries.Values, text => Assert.DoesNotContain("C:/", text, StringComparison.OrdinalIgnoreCase));

        // Each redacted log line is still one JSON document with the same properties.
        var lines = entries["logs-launcher-20261127.jsonl"].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using var first = JsonDocument.Parse(lines[0]);
        var properties = first.RootElement.GetProperty("Properties");
        Assert.Equal("%USERPROFILE%/<path>", properties.GetProperty("Path").GetString());
        Assert.Equal("<user>", properties.GetProperty("User").GetString());
        Assert.Equal("<machine>", properties.GetProperty("Machine").GetString());
        Assert.Equal("the folder \"%USERPROFILE%\\\" was not found", properties.GetProperty("Quoted").GetString());
        Assert.Equal("<path>", properties.GetProperty("Game").GetString());
        Assert.Equal("<path>", properties.GetProperty("Share").GetString());
        Assert.Equal("file:///%USERPROFILE%/<path>", properties.GetProperty("Uri").GetString());
        Assert.Equal("exit code 3 after 12 ms", properties.GetProperty("Kept").GetString());
        var exception = first.RootElement.GetProperty("Exception").GetString()!;
        Assert.Contains("System.IO.FileNotFoundException", exception, StringComparison.Ordinal);
        Assert.Contains("Launcher.App.Program.Main(String[] args)", exception, StringComparison.Ordinal);
        Assert.Equal(
            "System.IO.FileNotFoundException: Could not find file '%USERPROFILE%/<path>'.\r\n"
            + "   at Launcher.App.Program.Main(String[] args) in %USERPROFILE%/<path>:line 42\r\n"
            + "   at Launcher.App.Start() in <path>:line 7",
            exception);
        using var second = JsonDocument.Parse(lines[1]);
        Assert.Equal("Second event for <machine> and <user>", second.RootElement.GetProperty("MessageTemplate").GetString());

        var crash = entries["crashes-crash-00000000000000000000000000000001.json"];
        Assert.Contains("in %USERPROFILE%/<path>:line 42", crash, StringComparison.Ordinal);
        Assert.Contains("user=<user> machine=<machine> home=%USERPROFILE%", crash, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"C:\Users\jtester", "%USERPROFILE%")]
    [InlineData(@"c:\users\JTESTER\Desktop\a b\c.txt next", "%USERPROFILE%/<path> next")]
    [InlineData(@"C:\\Users\\jtester\\AppData", "%USERPROFILE%/<path>")]
    [InlineData("C:/Users/jtester/AppData/Local", "%USERPROFILE%/<path>")]
    [InlineData(@"E:\CryostationTestGames\Skul\Skul.exe failed", "<path> failed")]
    [InlineData(@"at X() in D:\src\a\File.cs:line 12", "at X() in <path>:line 12")]
    [InlineData(@"\\fileserver\home\someone\file.txt", "<path>")]
    [InlineData(@"\\\\fileserver\\home\\someone", "<path>")]
    [InlineData(@"""C:\\Program Files\\Cryostation\\"",", @"""<path>"",")]
    [InlineData(@"""p"":""C:\\x\\y\"" and"",", @"""p"":""<path>\"" and"",")]
    [InlineData("owner JANE-PC\\Jane Q. Tester", "owner <machine>\\<user>")]
    [InlineData("jtester's files on jane-pc", "<user>'s files on <machine>")]
    [InlineData("ratio 3:1, see 12:30 and a/b", "ratio 3:1, see 12:30 and a/b")]
    [InlineData("Catalog source is Remote at catalog.example.test", "Catalog source is Remote at catalog.example.test")]
    // Device, volume and long-path prefixes, plain and JSON-escaped.
    [InlineData(@"\\?\UNC\fileserver\home\someone\file.txt", "<path>")]
    [InlineData(@"\\\\?\\UNC\\fileserver\\home\\someone", "<path>")]
    [InlineData(@"\\?\Volume{0a1b2c3d-1111-2222-3333-444455556666}\Users\someone\notes.txt", "<path>")]
    [InlineData(@"\\.\D:\Games\SecretProject\mod.dll loaded", "<path> loaded")]
    [InlineData(@"\\?\C:\Users\jtester\Desktop\a.txt", "%USERPROFILE%/<path>")]
    [InlineData(@"\\?\C:\Users\jtester", "%USERPROFILE%")]
    // Network paths written with slashes, with and without the file scheme.
    [InlineData("file://fileserver/home/someone/file.txt", "file:<path>")]
    [InlineData("FILE://fileserver/C:/Users/someone/file.txt", "FILE:<path>")]
    [InlineData("copied from //fileserver/home/someone/file.txt today", "copied from <path> today")]
    // An environment-variable path, and a folder that only starts like the profile.
    [InlineData(@"%LOCALAPPDATA%\UniversalModLauncher\logs\launcher-20261127.jsonl", "<path>")]
    [InlineData(@"C:\Users\jtesterson\Desktop\a.txt", "<path>")]
    [InlineData(@"C:\Users\jtester.bak\a.txt", "<path>")]
    // Inside quotes the last name runs to the closing quote, spaces and apostrophes included.
    [InlineData(@"see ""D:\My Games\Secret Project\save 1.dat"" now", @"see ""<path>"" now")]
    [InlineData(@"Could not find file 'D:\My Games\Secret Project\save 1.dat'.", "Could not find file '<path>'.")]
    [InlineData(@"open 'C:\Users\jtester\O'Brien files\a b.txt' failed", "open '%USERPROFILE%/<path>' failed")]
    [InlineData(@"moved 'D:\a b\c d.txt' to 'E:\e f\g h.txt'", "moved '<path>' to '<path>'")]
    [InlineData(@"""Path"":""D:\\My Games\\save 1.dat"",", @"""Path"":""<path>"",")]
    // The user information, the query and the fragment of a URL can hold a password or a token.
    [InlineData("https://jane:s3cret@example.test/api/items?token=abc123&x=1#state=xyz", "https://<redacted>@example.test/api/items?<redacted>#<redacted>")]
    [InlineData("GET https://example.test/api?access_token=abc123 failed", "GET https://example.test/api?<redacted> failed")]
    [InlineData("see https://example.test/plain/path for help", "see https://example.test/plain/path for help")]
    // A password may contain '@' or a backslash: the user information runs to the last '@' before the path.
    [InlineData("https://jane:p@ss@example.test/api", "https://<redacted>@example.test/api")]
    [InlineData(@"https://jane:p\ss@example.test/api", "https://<redacted>@example.test/api")]
    [InlineData("https://example.test/@jane/repo and a@b.test", "https://example.test/@jane/repo and a@b.test")]
    // A query or a fragment may contain backslashes. It ends at white space, which a URL cannot contain.
    [InlineData(@"https://example.test/dl?file=C:\Users\jtester\Secret Stuff\x", @"https://example.test/dl?<redacted> Stuff\x")]
    [InlineData(@"https://example.test/dl?file=C:\Users\jtester\Secret&x=1 failed", "https://example.test/dl?<redacted> failed")]
    [InlineData(@"https://example.test/a#at=\\JANE-PC\share\x", "https://example.test/a#<redacted>")]
    // In a line that is still JSON-escaped, the string boundaries stay where they were.
    [InlineData(@"""u"":""https://x.test/?p=C:\\Users\\jtester\\"",""n"":1", @"""u"":""https://x.test/?<redacted>"",""n"":1")]
    [InlineData(@"""m"":""see \""https://x.test/?a=1\"" now""", @"""m"":""see \""https://x.test/?<redacted>\"" now""")]
    // A list of paths: each one is found, and the ';' or ',' between them stays.
    [InlineData(@"PATH=C:\Games\A;D:\Private Stuff\x", "PATH=<path>;<path>")]
    [InlineData(@"C:\a;D:\b c\d", "<path>;<path>")]
    [InlineData(@"C:\a,D:\b", "<path>,<path>")]
    [InlineData(@"C:\\Games\\A;D:\\Private Stuff\\x", "<path>;<path>")]
    [InlineData(@"C:\Users\jtester\bin;C:/Users/jtester/My Tools/x", "%USERPROFILE%/<path>;%USERPROFILE%/<path>")]
    [InlineData(@"A=C:\x;B=D:\y z\w", "A=<path><path>")]
    // Even without anything between them, the second drive starts a path of its own.
    [InlineData(@"C:\Games\AD:\Private Stuff\x", "<path><path>")]
    [InlineData(@"in C:\\Games\\AD:\\Private Stuff\\x.cs:line 4", "in <path><path>:line 4")]
    public void RedactionReplacesPathsAndNamesAndLeavesOtherTextAlone(string text, string expected)
    {
        var redactor = new DiagnosticsRedactor(Identity);

        Assert.Equal(expected, redactor.Redact(text));
        // Redacting twice changes nothing more.
        Assert.Equal(expected, redactor.Redact(redactor.Redact(text)));
    }

    [Fact]
    public void AListOfPathsInAJsonValueIsRedactedPathByPathAndRedactingItAgainChangesNothing()
    {
        var redactor = new DiagnosticsRedactor(Identity);
        var line = JsonSerializer.Serialize(new
        {
            Path = @"C:\Users\jtester\bin;D:\Private Stuff\tools;C:\Users\jtester",
            Other = @"D:\a,E:\b c\d"
        });

        var redacted = redactor.RedactDocument(line);

        using var document = JsonDocument.Parse(redacted);
        Assert.Equal("%USERPROFILE%/<path>;<path>;%USERPROFILE%", document.RootElement.GetProperty("Path").GetString());
        Assert.Equal("<path>,<path>", document.RootElement.GetProperty("Other").GetString());
        // The redacted list is not mistaken for one path below the profile.
        Assert.Equal(redacted, redactor.RedactDocument(redacted));
    }

    [Fact]
    public void TextThatIsStillJsonEscapedIsRedactedDirectlyAfterAnEscape()
    {
        var redactor = new DiagnosticsRedactor(Identity);

        // An apostrophe written as \u0027 and a line break written as \n end in a digit or a letter.
        Assert.Equal(@"\u0027<user>\u0027 said", redactor.Redact(@"\u0027jtester\u0027 said"));
        Assert.Equal(@"by\n<user>\tand\u00e9<machine>", redactor.Redact(@"by\njtester\tand\u00e9JANE-PC"));
        // The escape that closes the quote reads as one more separator, so it goes with the path.
        Assert.Equal(@"open \u0027<path>", redactor.Redact(@"open \u0027C:\\x y\\z\u0027"));
        Assert.Equal(
            @"open \u0027%USERPROFILE%/<path>",
            redactor.Redact(@"open \u0027C:\\Users\\jtester\\My Files\\a b.txt\u0027"));
        Assert.Equal(@"failed\n<path>", redactor.Redact(@"failed\nD:\\Private Stuff\\a.txt"));
        Assert.Equal(@"from \u0022<path>", redactor.Redact(@"from \u0022\\\\fileserver\\home\\some one\\x\u0022"));
        Assert.Equal(@"at \u0027<path>", redactor.Redact(@"at \u0027\\\\?\\D:\\Private Stuff\\x\u0027"));
        Assert.Equal(@"see \u0027<path>", redactor.Redact(@"see \u0027//fileserver/home/some one/x\u0027"));

        // The unfinished last line of the active log does not parse, so it is redacted this way.
        const string unfinished = """{"MessageTemplate":"\u0027jtester\u0027 opened \u0027C:\\x y\\z\u0027 and""";
        Assert.Equal(
            """{"MessageTemplate":"\u0027<user>\u0027 opened \u0027<path> and""",
            redactor.RedactDocument(unfinished));
        // A word that only contains the name is still left alone after an escape.
        Assert.Equal(@"\u0027jtesters\u0027 \nC:x", redactor.Redact(@"\u0027jtesters\u0027 \nC:x"));
    }

    [Fact]
    public void HalfASurrogatePairBecomesTheReplacementCharacterAndTheLineIsStillRedactedAsJson()
    {
        var redactor = new DiagnosticsRedactor(Identity);
        // \\uD800 is an escaped backslash followed by ordinary text, and \uD83D\uDE00 is one whole character.
        const string line =
            """{"k\uDC00":"x \uD800 y \\uD800 \uD83D\uDE00 \u0027C:\\Users\\jtester\\My Files\\a b.txt\u0027 for \u0027jtester\u0027","list":["\udbff","\uD800\uD800\uDC00"]}""";

        var redacted = redactor.RedactDocument(line + "\n" + line);

        var lines = redacted.Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.Equal(lines[0], lines[1]);
        using var document = JsonDocument.Parse(lines[0]);
        var properties = document.RootElement.EnumerateObject().ToList();
        Assert.Equal(["k\uFFFD", "list"], properties.Select(property => property.Name));
        // Decoded, the quoted path with spaces is replaced as a whole; the text rules could not do that.
        Assert.Equal(
            "x \uFFFD y \\uD800 \U0001F600 '%USERPROFILE%/<path>' for '<user>'",
            properties[0].Value.GetString());
        Assert.Equal(["\uFFFD", "\uFFFD\U00010000"], properties[1].Value.EnumerateArray().Select(item => item.GetString()!));
        Assert.DoesNotContain("jtester", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("My Files", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("a b.txt", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void PrivateUseCharactersInTheInputHideNothingAndDoNotSurvive()
    {
        var redactor = new DiagnosticsRedactor(Identity);
        // The five characters the redactor uses internally for its placeholders, as ordinary input.
        const string marks = "\uE000\uE001\uE002\uE003\uE004";
        var text = string.Join(
            '\n',
            "\uE000C:\\Users\\jtester\\a.txt",
            "\uE001jtester\uE002 on \uE003JANE-PC\uE004",
            // Directly before a drive, the character that stands for the profile must not take the drive letter with it.
            "\uE000\\D:\\Games\\SecretProject\\x",
            "\uE000/D:/Games/SecretProject/y",
            "\uE001\\\\JANE-PC\\share\\SecretProject",
            "https://jane:s3cret\uE004@example.test/?token=abc\uE004123",
            "\uE002C:/Users/jtester");

        var redacted = redactor.Redact(text);

        Assert.Equal(
            string.Join(
                '\n',
                "%USERPROFILE%%USERPROFILE%/<path>",
                "<path><user><user> on <machine><machine><redacted>",
                "%USERPROFILE%/<path><path>",
                "%USERPROFILE%/<path><path>",
                "<path><path>",
                "https://<redacted>@example.test/?<redacted>",
                "<user>%USERPROFILE%"),
            redacted);
        Assert.DoesNotContain(redacted, character => marks.Contains(character, StringComparison.Ordinal));
        Assert.All(PrivateNames, name => Assert.DoesNotContain(name, redacted, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(redacted, redactor.Redact(redacted));

        // Inside JSON, raw and written as escapes: the result is valid JSON without them.
        const string json =
            "{\"k\uE000\\uE001\":\"\uE002 C:\\\\Users\\\\jtester\\\\x \\uE003jtester\\uE004\","
            + "\"p\":\"\uE000\\\\D:\\\\Games\\\\SecretProject\\\\x\",\"q\":\"\\uE000/D:/Games/SecretProject/y z\"}";

        var redactedJson = redactor.RedactDocument(json);

        using var document = JsonDocument.Parse(redactedJson);
        Assert.Equal(
            [
                ("k%USERPROFILE%<path>", "<user> %USERPROFILE%/<path> <machine><user><redacted>"),
                ("p", "%USERPROFILE%/<path><path>"),
                ("q", "%USERPROFILE%/<path><path> z")
            ],
            document.RootElement.EnumerateObject().Select(property => (property.Name, property.Value.GetString()!)));
        Assert.DoesNotContain(redactedJson, character => marks.Contains(character, StringComparison.Ordinal));
        Assert.All(PrivateNames, name => Assert.DoesNotContain(name, redactedJson, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(redactedJson, redactor.RedactDocument(redactedJson));
    }

    [Fact]
    public void ALargeHostileInputIsRedactedWellWithinTheMatchTimeout()
    {
        var redactor = new DiagnosticsRedactor(Identity);
        // Each piece is repeated to about 16 KiB: text built to make a pattern scan far, give up and start again.
        const int RunLength = 16 * 1024;
        string[] pieces =
        [
            "a b ", "y'z ", "y\\\" ", "\\", "\\\\\\\\a", "%a", "C:", "C:\\;", "C:\\a;D:", "://", "a://b@", "a@", "?\\\"",
            "jtester", "jtester ", "Jane Q. ", "\\uD800", "//a", "file://", "\\u0027C:", "/", "a\\", "\\x y", "\uE000/\uE001",
            "<path>", "%USERPROFILE%", "\"", "'", "'C:\\a b", "\\\\?\\", "x:y", "https://h/p?q=\\\\", "C:\\Users\\jtester\\", "JANE-PC;"
        ];
        string[] openings = ["C:\\", "'C:\\x", "\"C:\\\\x", "\\\\\\\\server\\\\", "https://", "https://h/?", "%A%\\", "//host/", "\uE000\\", string.Empty];
        var runs = new List<string>();
        for (var index = 0; index < pieces.Length; index++)
        {
            var run = new StringBuilder(openings[index % openings.Length]);
            while (run.Length < RunLength)
            {
                run.Append(pieces[index]);
            }

            runs.Add(run.ToString());
        }

        var oneLine = string.Join(' ', runs);
        var manyLines = string.Join("\r\n", runs);
        // The same text as JSON: one very long value, and one event per run as in a log.
        var oneValue = JsonSerializer.Serialize(new Dictionary<string, string> { [runs[0][..512]] = oneLine });
        var jsonLines = string.Join('\n', runs.Select(run => JsonSerializer.Serialize(new { MessageTemplate = run, Path = run })));
        // A cut-off copy does not parse, so every line of it is redacted as text with its escapes in place.
        var unfinished = jsonLines[..^1];
        Assert.True(oneLine.Length > 500 * 1024, "The input should be several hundred KiB.");

        foreach (var (name, input) in new[]
        {
            ("one line", oneLine), ("many lines", manyLines), ("one JSON value", oneValue),
            ("JSON lines", jsonLines), ("unfinished JSON lines", unfinished)
        })
        {
            // The faster of two attempts is judged: a busy machine (the parallel full suite, a CI
            // runner) only adds time, while runaway backtracking would be slow on every attempt.
            var fastest = TimeSpan.MaxValue;
            var redacted = string.Empty;
            for (var attempt = 0; attempt < 2 && fastest >= TimeSpan.FromSeconds(2.5); attempt++)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                redacted = redactor.RedactDocument(input);
                watch.Stop();
                fastest = watch.Elapsed < fastest ? watch.Elapsed : fastest;
            }

            // One match may take five seconds before it is abandoned; the whole text takes a fraction of that.
            Assert.True(
                fastest < TimeSpan.FromSeconds(2.5),
                $"Redacting {name} ({input.Length} characters) took {fastest.TotalMilliseconds:F0} ms at best.");
            // The user name is not asserted: written many times without a gap it is one long word, left alone by design.
            Assert.DoesNotContain("JANE-PC", redacted, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("<user>", redacted, StringComparison.Ordinal);
            Assert.Contains("<path>", redacted, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void JsonIsRedactedInItsDecodedFormAndStaysValidJson()
    {
        var redactor = new DiagnosticsRedactor(Identity);
        var line = JsonSerializer.Serialize(new
        {
            Count = 3,
            Ratio = 1.50,
            Ok = true,
            Nothing = (string?)null,
            Trace = "failed in C:\\Users\\jtester\\a\\b.cs:line 1\n   at Next.Frame() in D:\\x\\y.cs:line 2\ttab",
            Nested = new object[] { @"\\JANE-PC\c$\Users\jtester", new Dictionary<string, string> { [@"C:\Users\jtester\key"] = "jtester" } }
        });
        var unfinished = "{\"MessageTemplate\":\"cut off at C:\\\\Users\\\\jtester\\\\AppDa";
        var indented = "{\r\n  \"user\": \"Jane Q. Tester\",\r\n  \"code\": 5\r\n}\r\n";

        var redacted = redactor.RedactDocument(line + "\r\n" + line + "\n" + unfinished);

        var lines = redacted.Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.EndsWith("\r", lines[0], StringComparison.Ordinal);
        using var document = JsonDocument.Parse(lines[1]);
        var root = document.RootElement;
        Assert.Equal("3", root.GetProperty("Count").GetRawText());
        Assert.Equal("1.5", root.GetProperty("Ratio").GetRawText());
        Assert.True(root.GetProperty("Ok").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("Nothing").ValueKind);
        // The escaped line break and tab are not path separators, so the second frame survives.
        Assert.Equal(
            "failed in %USERPROFILE%/<path>:line 1\n   at Next.Frame() in <path>:line 2\ttab",
            root.GetProperty("Trace").GetString());
        Assert.Equal("<path>", root.GetProperty("Nested")[0].GetString());
        Assert.Equal("<user>", root.GetProperty("Nested")[1].GetProperty("%USERPROFILE%/<path>").GetString());
        // A line that is not complete JSON is still redacted as text.
        Assert.Equal("{\"MessageTemplate\":\"cut off at %USERPROFILE%/<path>", lines[2]);
        Assert.Equal("{\r\n  \"user\": \"<user>\",\r\n  \"code\": 5\r\n}\r\n", redactor.RedactDocument(indented));
        Assert.Equal("{\"a\":\"<machine>\"}\n", redactor.RedactDocument("{\"a\":\"jane-pc\"}\n"));
        Assert.Equal(string.Empty, redactor.RedactDocument(string.Empty));
    }

    [Fact]
    public void AJsonValueThatIsOnePathIsReplacedAsAWholeEvenWithSpacesInItsLastName()
    {
        var redactor = new DiagnosticsRedactor(Identity);
        var line = JsonSerializer.Serialize(new
        {
            Path = @"D:\My Games\Secret Project\save 1.dat",
            Home = @"C:\Users\jtester\Saved Games\Secret Project\save 1.dat",
            Share = @"\\?\UNC\fileserver\home\some one\my file.txt",
            Url = "https://jane:s3cret@example.test/items?token=abc123",
            Sentence = @"Reading D:\Games\a.txt failed"
        });

        using var redacted = JsonDocument.Parse(redactor.RedactDocument(line));

        Assert.Equal("<path>", redacted.RootElement.GetProperty("Path").GetString());
        Assert.Equal("%USERPROFILE%/<path>", redacted.RootElement.GetProperty("Home").GetString());
        Assert.Equal("<path>", redacted.RootElement.GetProperty("Share").GetString());
        Assert.Equal("https://<redacted>@example.test/items?<redacted>", redacted.RootElement.GetProperty("Url").GetString());
        Assert.Equal("Reading <path> failed", redacted.RootElement.GetProperty("Sentence").GetString());
    }

    /// <summary>
    /// Short and ordinary-looking names. Replacing them inside longer words would rewrite the
    /// launcher's own vocabulary ("<user>estamp", "<user>BundleBytes") and so give the name away.
    /// </summary>
    [Theory]
    [InlineData("Tim")]
    [InlineData("Per")]
    [InlineData("Max")]
    [InlineData("Ted")]
    [InlineData("Cat")]
    [InlineData("Main")]
    [InlineData("pat")]
    [InlineData("User")]
    [InlineData("profile")]
    public void ANameIsReplacedOnlyAsAWholeWordAndNeverInAPropertyName(string name)
    {
        var redactor = new DiagnosticsRedactor(new DiagnosticsIdentity(name, @"C:\Users\" + name, "DESKTOP-9XK2"));
        var line = SerilogStyleLine(name);

        var redacted = redactor.RedactDocument(line);

        AssertNoPlaceholderTouchesAWord(redacted);
        using var before = JsonDocument.Parse(line);
        using var after = JsonDocument.Parse(redacted);
        // Every property name is spelled as the launcher wrote it.
        Assert.Equal(PropertyNames(before.RootElement), PropertyNames(after.RootElement));
        var properties = after.RootElement.GetProperty("Properties");
        Assert.Equal("2026-11-27T10:00:00.0000000+01:00", after.RootElement.GetProperty("Timestamp").GetString());
        Assert.Equal("Launcher.App.ViewModels.MainWindowViewModel", properties.GetProperty("SourceContext").GetString());
        Assert.Equal("Catalog pattern permission", properties.GetProperty("Category").GetString());
        Assert.Equal("Tedium, Maximum, Performance, Userland, Timestamp", properties.GetProperty("Words").GetString());
        // The name itself is gone wherever it stood alone, in any case.
        Assert.Equal("<user>", properties.GetProperty("Account").GetString());
        Assert.Equal("owner <machine>\\<user>, also <user>'s", properties.GetProperty("Owner").GetString());
        Assert.Equal("%USERPROFILE%/<path>", properties.GetProperty("Home").GetString());
        Assert.Equal("%USERPROFILE%", properties.GetProperty("Folder").GetString());

        // Redacting again changes nothing: placeholders are never matched as names.
        Assert.Equal(redacted, redactor.RedactDocument(redacted));
        var text = $"{name} said: Timestamp MaxBundleBytes MainWindowViewModel Performed pattern {name.ToUpperInvariant()}.";
        var once = redactor.Redact(text);
        Assert.Equal("<user> said: Timestamp MaxBundleBytes MainWindowViewModel Performed pattern <user>.", once);
        Assert.Equal(once, redactor.Redact(once));
        Assert.Equal(
            "%USERPROFILE% <path> <user> <machine> <redacted> %USERPROFILE%/<path>",
            redactor.Redact("%USERPROFILE% <path> <user> <machine> <redacted> %USERPROFILE%/<path>"));
    }

    [Theory]
    [InlineData("Tim")]
    [InlineData("Per")]
    [InlineData("Max")]
    [InlineData("Ted")]
    [InlineData("Cat")]
    [InlineData("Main")]
    [InlineData("pat")]
    [InlineData("User")]
    [InlineData("profile")]
    public async Task AFullExportForAShortNameKeepsEveryGeneratedPropertyNameAndFixedWord(string name)
    {
        WriteLog("launcher-20261127.jsonl", SerilogStyleLine(name) + "\n" + SerilogStyleLine(name), daysOld: 0);
        WriteCrash("crash-0123456789abcdef0123456789abcdef.json", """{"schema":1,"category":"InvalidOperation","platform":"Win32NT"}""");
        var mods = new InstalledModsSnapshot(
            [new InstalledModInfo("inscryption", "cryostation-sample", SemanticVersion.Parse("1.0.0"))],
            IsDevelopmentPreview: false);
        var exporter = new DiagnosticsExporter(
            _logs,
            _crashes,
            () => mods,
            typeof(DiagnosticsExporter).Assembly,
            new DiagnosticsIdentity(name, @"C:\Users\" + name, "DESKTOP-9XK2"));

        var result = await exporter.ExportAsync(_destination, overwrite: false, TestContext.Current.CancellationToken);

        Assert.Equal(DiagnosticsExportOutcome.Exported, result.Outcome);
        Assert.Equal(2, result.IncludedFileCount);
        var entries = ReadBundle();
        Assert.All(entries.Values, AssertNoPlaceholderTouchesAWord);

        using var manifest = JsonDocument.Parse(entries["manifest.json"]);
        Assert.Equal(
            ["createdUtc", "entries", "format", "formatVersion", "limits", "note", "omitted", "redactionPlaceholders", "sources", "truncated"],
            manifest.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(
            ["maxBundleBytes", "maxCrashReports", "maxLogFiles", "maxSourceFileBytes"],
            manifest.RootElement.GetProperty("limits").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(
            ["%USERPROFILE%", "<path>", "<user>", "<machine>", "<redacted>"],
            manifest.RootElement.GetProperty("redactionPlaceholders").EnumerateArray().Select(item => item.GetString()!));
        // The fixed note is the launcher's own text; no word of it is replaced, whatever the user is called.
        Assert.Equal(
            "Local export. The paths, the user name and the machine name that were recognised were replaced with "
            + "placeholders; this is best effort. Review the contents before sharing; nothing was sent by Cryostation.",
            manifest.RootElement.GetProperty("note").GetString());
        Assert.All(
            manifest.RootElement.GetProperty("entries").EnumerateArray(),
            entry => Assert.Equal(["bytes", "name", "source"], entry.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)));

        using var environment = JsonDocument.Parse(entries["environment.json"]);
        Assert.Equal(
            ["application", "applicationVersion", "createdUtc", "informationalVersion", "operatingSystem",
                "operatingSystemArchitecture", "processArchitecture", "runtime"],
            environment.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal("Cryostation", environment.RootElement.GetProperty("application").GetString());

        using var installed = JsonDocument.Parse(entries["installed-mods.json"]);
        Assert.Equal(
            ["available", "count", "developmentPreview", "mods"],
            installed.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(
            ["gameId", "hasPreloaderPatcher", "modId", "version"],
            installed.RootElement.GetProperty("mods")[0].EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));

        var crash = entries["crashes-crash-0123456789abcdef0123456789abcdef.json"];
        Assert.Equal("""{"schema":1,"category":"InvalidOperation","platform":"Win32NT"}""", crash);
        var logLine = entries["logs-launcher-20261127.jsonl"].Split('\n')[0];
        using var log = JsonDocument.Parse(logLine);
        Assert.Equal("<user>", log.RootElement.GetProperty("Properties").GetProperty("Account").GetString());
        Assert.Equal(
            "Launcher.App.ViewModels.MainWindowViewModel",
            log.RootElement.GetProperty("Properties").GetProperty("SourceContext").GetString());
    }

    [Fact]
    public void AListedNameIsReplacedOnceAndTheUserWinsOverTheMachine()
    {
        // The account, the profile folder and the PC all carry the same name.
        var redactor = new DiagnosticsRedactor(new DiagnosticsIdentity("Max", @"C:\Users\max", "MAX"));

        Assert.Equal("<user> on <user>, not <user>imum", redactor.Redact("Max on MAX, not <user>imum"));
        Assert.Equal("Maximum MaxBundleBytes climax", redactor.Redact("Maximum MaxBundleBytes climax"));
    }

    [Fact]
    public void AShortUserNameIsReplacedOnlyWhereItStandsAlone()
    {
        var redactor = new DiagnosticsRedactor(new DiagnosticsIdentity("al", @"C:\Users\al", "PC"));

        Assert.Equal(
            "<user> installed a mod locally on <machine>; %USERPROFILE%",
            redactor.Redact(@"al installed a mod locally on PC; C:\Users\al"));
    }

    [Fact]
    public void ANonAsciiUserNameIsAlsoReplacedInItsJsonEscapedSpelling()
    {
        var redactor = new DiagnosticsRedactor(new DiagnosticsIdentity("Zoë Müller", @"C:\Users\Zoë", "ZOE-PC"));
        var json = JsonSerializer.Serialize(new { user = "Zoë Müller", home = @"C:\Users\Zoë\Desktop" });
        Assert.Contains(@"\u00EB", json, StringComparison.Ordinal);

        var redacted = redactor.Redact(json + " Zoë Müller");

        Assert.Equal("""{"user":"<user>","home":"<path>"} <user>""", redacted);
    }

    [Fact]
    public async Task TheSizeLimitKeepsTheNewestFilesAndRecordsTheOmittedOnesInTheManifest()
    {
        var limits = new DiagnosticsExportLimits { MaxBundleBytes = 200 * 1024 };
        for (var day = 0; day < 4; day++)
        {
            WriteLog($"launcher-2026112{7 - day}.jsonl", new string((char)('a' + day), 60 * 1024), daysOld: day);
        }

        WriteCrash("crash-000000000000000000000000000000aa.json", "{\"newest\":true}", daysOld: -1);

        var result = await CreateExporter(limits: limits).ExportAsync(_destination, overwrite: false, TestContext.Current.CancellationToken);

        Assert.Equal(DiagnosticsExportOutcome.Exported, result.Outcome);
        Assert.True(result.Truncated);
        Assert.Equal(3, result.IncludedFileCount);
        Assert.Equal(2, result.OmittedFileCount);
        var entries = ReadBundle();
        Assert.Contains("crashes-crash-000000000000000000000000000000aa.json", entries.Keys);
        Assert.Contains("logs-launcher-20261127.jsonl", entries.Keys);
        Assert.Contains("logs-launcher-20261126.jsonl", entries.Keys);
        Assert.DoesNotContain("logs-launcher-20261125.jsonl", entries.Keys);
        Assert.DoesNotContain("logs-launcher-20261124.jsonl", entries.Keys);
        Assert.True(entries.Values.Sum(text => (long)Encoding.UTF8.GetByteCount(text)) <= limits.MaxBundleBytes);

        using var manifest = JsonDocument.Parse(entries["manifest.json"]);
        Assert.True(manifest.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Equal(200 * 1024, manifest.RootElement.GetProperty("limits").GetProperty("maxBundleBytes").GetInt64());
        Assert.Equal(
            [("logs-launcher-20261124.jsonl", "size-limit"), ("logs-launcher-20261125.jsonl", "size-limit")],
            manifest.RootElement.GetProperty("omitted").EnumerateArray()
                .Select(entry => (entry.GetProperty("name").GetString()!, entry.GetProperty("reason").GetString()!))
                .Order());
    }

    [Fact]
    public async Task OnlyTheRetentionSetIsBundledAndAnOversizedSourceFileIsLeftOut()
    {
        var limits = new DiagnosticsExportLimits { MaxSourceFileBytes = 4096 };
        for (var day = 0; day < 9; day++)
        {
            WriteLog($"launcher-2026111{day}.jsonl", Line($"day {day}"), daysOld: 9 - day);
        }

        WriteLog("launcher-20261127.jsonl", new string('x', 5000), daysOld: 0);

        var result = await CreateExporter(limits: limits).ExportAsync(_destination, overwrite: false, TestContext.Current.CancellationToken);

        Assert.Equal(DiagnosticsExportOutcome.Exported, result.Outcome);
        Assert.True(result.Truncated);
        var entries = ReadBundle();
        // Seven newest by time: the oversized newest one is refused, the six after it are bundled.
        Assert.Equal(
            ["logs-launcher-20261113.jsonl", "logs-launcher-20261114.jsonl", "logs-launcher-20261115.jsonl",
                "logs-launcher-20261116.jsonl", "logs-launcher-20261117.jsonl", "logs-launcher-20261118.jsonl"],
            entries.Keys.Where(name => name.StartsWith("logs-", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        using var manifest = JsonDocument.Parse(entries["manifest.json"]);
        Assert.Equal(3, manifest.RootElement.GetProperty("sources").GetProperty("logs").GetProperty("beyondRetentionLimit").GetInt32());
        var omitted = Assert.Single(manifest.RootElement.GetProperty("omitted").EnumerateArray());
        Assert.Equal("logs-launcher-20261127.jsonl", omitted.GetProperty("name").GetString());
        Assert.Equal("too-large", omitted.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData(@"..\..\Windows\win.ini", "____Windows_win.ini")]
    [InlineData("../../etc/passwd", "____etc_passwd")]
    [InlineData(@"C:\Users\jtester\secret.txt", "C__Users_jtester_secret.txt")]
    [InlineData(@"\\server\share\file", "__server_share_file")]
    [InlineData("..", "_")]
    [InlineData(".hidden", "hidden")]
    [InlineData("name with spaces & ünïcode.json", "name_with_spaces____n_code.json")]
    [InlineData("stream.txt:alternate", "stream.txt_alternate")]
    [InlineData("trailing.dot.", "trailing.dot")]
    [InlineData("", "file")]
    public void EntryNamesAreFlatAndSanitised(string name, string expected)
    {
        var sanitized = DiagnosticsExporter.SanitizeEntryName(name);

        Assert.Equal(expected, sanitized);
        Assert.Matches("^[A-Za-z0-9_-][A-Za-z0-9._-]*$", sanitized);
        Assert.DoesNotContain("..", sanitized, StringComparison.Ordinal);
        Assert.True(sanitized.Length <= 96);
        Assert.Equal(96, DiagnosticsExporter.SanitizeEntryName(new string('a', 500)).Length);
    }

    [Fact]
    public async Task EveryEntryInTheArchiveHasAFlatNameWithoutSeparatorsOrParentReferences()
    {
        WriteLog("launcher-20261127.jsonl", Line("event"), daysOld: 0);
        WriteLog("launcher-20261127_001.jsonl", Line("rolled event"), daysOld: 0);
        WriteCrash("crash-0123456789abcdef0123456789abcdef.json", "{}");

        await CreateExporter().ExportAsync(_destination, overwrite: false, TestContext.Current.CancellationToken);

        using var archive = ZipFile.OpenRead(_destination);
        Assert.Equal(6, archive.Entries.Count);
        Assert.All(archive.Entries, entry =>
        {
            Assert.Equal(entry.Name, entry.FullName);
            Assert.Matches("^[A-Za-z0-9_-][A-Za-z0-9._-]*$", entry.FullName);
            Assert.DoesNotContain("..", entry.FullName, StringComparison.Ordinal);
        });
        Assert.Equal(archive.Entries.Count, archive.Entries.Select(entry => entry.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task ALogDirectoryThatIsAJunctionIsRefusedAndItsTargetIsNeverRead()
    {
        var privateFolder = Directory.CreateDirectory(Path.Combine(_temporary.Path, "private")).FullName;
        File.WriteAllText(Path.Combine(privateFolder, "launcher-20261127.jsonl"), "SENTINEL-PRIVATE-TARGET");
        Directory.Delete(_logs);
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(_logs, privateFolder), "A junction could not be created here.");
        WriteCrash("crash-0123456789abcdef0123456789abcdef.json", "{\"kept\":true}");

        var result = await CreateExporter().ExportAsync(_destination, overwrite: false, TestContext.Current.CancellationToken);

        Assert.Equal(DiagnosticsExportOutcome.Exported, result.Outcome);
        var entries = ReadBundle();
        Assert.DoesNotContain(entries.Keys, name => name.StartsWith("logs-", StringComparison.Ordinal));
        Assert.All(entries.Values, text => Assert.DoesNotContain("SENTINEL", text, StringComparison.Ordinal));
        Assert.Contains("crashes-crash-0123456789abcdef0123456789abcdef.json", entries.Keys);
        using var manifest = JsonDocument.Parse(entries["manifest.json"]);
        Assert.Equal(
            "refused-reparse-point",
            manifest.RootElement.GetProperty("sources").GetProperty("logs").GetProperty("status").GetString());
        Assert.Equal("SENTINEL-PRIVATE-TARGET", File.ReadAllText(Path.Combine(privateFolder, "launcher-20261127.jsonl")));
    }

    [Fact]
    public async Task ADataRootThatIsAJunctionRefusesBothSources()
    {
        var realRoot = Path.Combine(_temporary.Path, "real-root");
        Directory.Move(_dataRoot, realRoot);
        File.WriteAllText(Path.Combine(realRoot, "logs", "launcher-20261127.jsonl"), "SENTINEL-BEHIND-A-LINKED-ANCESTOR");
        File.WriteAllText(Path.Combine(realRoot, "crashes", "crash-0123456789abcdef0123456789abcdef.json"), "SENTINEL-CRASH");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(_dataRoot, realRoot), "A junction could not be created here.");

        var result = await CreateExporter().ExportAsync(_destination, overwrite: false, TestContext.Current.CancellationToken);

        Assert.Equal(DiagnosticsExportOutcome.Exported, result.Outcome);
        Assert.Equal(0, result.IncludedFileCount);
        var entries = ReadBundle();
        Assert.Equal(["environment.json", "installed-mods.json", "manifest.json"], entries.Keys.Order(StringComparer.Ordinal));
        Assert.All(entries.Values, text => Assert.DoesNotContain("SENTINEL", text, StringComparison.Ordinal));
        using var manifest = JsonDocument.Parse(entries["manifest.json"]);
        Assert.All(["logs", "crashes"], source => Assert.Equal(
            "refused-reparse-point",
            manifest.RootElement.GetProperty("sources").GetProperty(source).GetProperty("status").GetString()));
    }

    [Fact]
    public async Task LinkedAndHardLinkedSourceFilesAreRefusedAndTheirTargetsAreNeverRead()
    {
        var outside = Path.Combine(_temporary.Path, "outside-secret.txt");
        File.WriteAllText(outside, "SENTINEL-OUTSIDE-THE-SOURCES");
        WriteLog("launcher-20261127.jsonl", Line("a real event"), daysOld: 0);
        var hardLink = Path.Combine(_logs, "launcher-20261126.jsonl");
        Assert.True(FileSystemLinks.TryCreateHardLink(hardLink, outside), "A hard link could not be created here.");
        // File symbolic links need Developer Mode or elevation; the hard-link case always runs.
        var symbolicLink = Path.Combine(_logs, "launcher-20261125.jsonl");
        var hasSymbolicLink = FileSystemLinks.TryCreateFileLink(symbolicLink, outside);

        var result = await CreateExporter().ExportAsync(_destination, overwrite: false, TestContext.Current.CancellationToken);

        Assert.Equal(DiagnosticsExportOutcome.Exported, result.Outcome);
        var entries = ReadBundle();
        Assert.Equal(
            ["logs-launcher-20261127.jsonl"],
            entries.Keys.Where(name => name.StartsWith("logs-", StringComparison.Ordinal)));
        Assert.All(entries.Values, text => Assert.DoesNotContain("SENTINEL", text, StringComparison.Ordinal));
        using var manifest = JsonDocument.Parse(entries["manifest.json"]);
        var omitted = manifest.RootElement.GetProperty("omitted").EnumerateArray()
            .ToDictionary(entry => entry.GetProperty("name").GetString()!, entry => entry.GetProperty("reason").GetString()!);
        Assert.Equal("hard-linked", omitted["logs-launcher-20261126.jsonl"]);
        if (hasSymbolicLink)
        {
            // Directory listing skips links, so a linked file is not even a candidate.
            Assert.DoesNotContain("logs-launcher-20261125.jsonl", omitted.Keys);
            Assert.Single(omitted);
        }

        Assert.Equal("SENTINEL-OUTSIDE-THE-SOURCES", File.ReadAllText(outside));
    }

    [Fact]
    public void ASourceReaderRefusesALinkByNameEvenWhenItIsAskedForItDirectly()
    {
        var outside = Path.Combine(_temporary.Path, "outside-secret.txt");
        File.WriteAllText(outside, "SENTINEL-OUTSIDE-THE-SOURCES");
        var link = Path.Combine(_logs, "launcher-20261125.jsonl");
        Assert.SkipUnless(FileSystemLinks.TryCreateFileLink(link, outside), "File symbolic links need Developer Mode or elevation.");
        using var directory = DiagnosticsSourceDirectory.TryOpen(_logs, out var directoryProblem);
        Assert.NotNull(directory);
        Assert.Equal(DiagnosticsSourceProblem.None, directoryProblem);

        var bytes = directory.TryRead("launcher-20261125.jsonl", 4096, out var problem);

        Assert.Null(bytes);
        Assert.Equal(DiagnosticsSourceProblem.ReparsePoint, problem);
        Assert.Null(directory.TryRead(@"..\outside-secret.txt", 4096, out problem));
        Assert.Equal(DiagnosticsSourceProblem.NotARegularFile, problem);
    }

    [Fact]
    public async Task TheActiveLogIsReadWhileTheLauncherStillWritesIt()
    {
        using var log = new LauncherLog(_logs);
        log.Logger.Information("Navigation changed to {PageId}", "settings");
        var active = Assert.Single(Directory.GetFiles(_logs, "launcher-*.jsonl"));
        // The log is open for writing right now: an exclusive open fails, a shared one must work.
        Assert.Throws<IOException>(() => new FileStream(active, FileMode.Open, FileAccess.Read, FileShare.None).Dispose());

        var result = await CreateExporter().ExportAsync(_destination, overwrite: false, TestContext.Current.CancellationToken);

        Assert.Equal(DiagnosticsExportOutcome.Exported, result.Outcome);
        Assert.Equal(1, result.IncludedFileCount);
        var entry = Assert.Single(ReadBundle(), pair => pair.Key.StartsWith("logs-", StringComparison.Ordinal));
        using var line = JsonDocument.Parse(entry.Value.Trim());
        Assert.Equal("settings", line.RootElement.GetProperty("Properties").GetProperty("PageId").GetString());

        // The launcher can keep writing afterwards.
        log.Logger.Information("Still writing");
        Assert.False(log.IsUnavailable);
        Assert.Contains("Still writing", ReadShared(active), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExclusivelyLockedLogIsReportedAsLockedAndTheRestIsBundled()
    {
        WriteLog("launcher-20261126.jsonl", Line("readable"), daysOld: 1);
        WriteLog("launcher-20261127.jsonl", Line("locked"), daysOld: 0);
        using var exclusive = new FileStream(
            Path.Combine(_logs, "launcher-20261127.jsonl"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = await CreateExporter().ExportAsync(_destination, overwrite: false, TestContext.Current.CancellationToken);

        Assert.Equal(DiagnosticsExportOutcome.Exported, result.Outcome);
        Assert.Equal(1, result.IncludedFileCount);
        Assert.Equal(1, result.OmittedFileCount);
        var entries = ReadBundle();
        Assert.Contains("logs-launcher-20261126.jsonl", entries.Keys);
        using var manifest = JsonDocument.Parse(entries["manifest.json"]);
        var omitted = Assert.Single(manifest.RootElement.GetProperty("omitted").EnumerateArray());
        Assert.Equal(("logs-launcher-20261127.jsonl", "locked"), (omitted.GetProperty("name").GetString(), omitted.GetProperty("reason").GetString()));
    }

    [Fact]
    public async Task AnExistingFileIsReplacedOnlyWithConsent()
    {
        WriteLog("launcher-20261127.jsonl", Line("event"), daysOld: 0);
        File.WriteAllText(_destination, "the user's earlier file");

        var refused = await CreateExporter().ExportAsync(_destination, overwrite: false, TestContext.Current.CancellationToken);

        Assert.Equal(DiagnosticsExportOutcome.DestinationExists, refused.Outcome);
        Assert.Equal("the user's earlier file", File.ReadAllText(_destination));
        Assert.Equal([_destination], Directory.GetFileSystemEntries(_output));

        var replaced = await CreateExporter().ExportAsync(_destination, overwrite: true, TestContext.Current.CancellationToken);

        Assert.Equal(DiagnosticsExportOutcome.Exported, replaced.Outcome);
        Assert.Contains("logs-launcher-20261127.jsonl", ReadBundle().Keys);
        Assert.Equal([_destination], Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public async Task ACancelledOrFailedExportLeavesNoPartialFile()
    {
        WriteLog("launcher-20261127.jsonl", Line("event"), daysOld: 0);
        using var cancellation = new CancellationTokenSource();
        var temporaryFileSeen = false;
        // The mod list is read after the temporary file exists; cancelling there interrupts a started export.
        var exporter = CreateExporter(() =>
        {
            temporaryFileSeen = Directory.GetFiles(_output).Length == 1;
            cancellation.Cancel();
            return InstalledModsSnapshot.Empty;
        });

        var cancelled = await exporter.ExportAsync(_destination, overwrite: false, cancellation.Token);

        Assert.Equal(DiagnosticsExportOutcome.Cancelled, cancelled.Outcome);
        Assert.True(temporaryFileSeen, "The export should have been interrupted after it started writing.");
        Assert.Empty(Directory.GetFileSystemEntries(_output));

        // A destination that cannot be replaced: the move fails after the bundle was written.
        File.WriteAllText(_destination, "kept");
        using (new FileStream(_destination, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failed = await CreateExporter().ExportAsync(_destination, overwrite: true, TestContext.Current.CancellationToken);

            Assert.Equal(DiagnosticsExportOutcome.Failed, failed.Outcome);
        }

        Assert.Equal("kept", File.ReadAllText(_destination));
        Assert.Equal([_destination], Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public async Task AFileWithHalfASurrogatePairIsStillRedactedAsJsonAndTheOthersAreStillBundled()
    {
        // A lone surrogate escape parses as JSON but cannot be decoded as a string.
        const string malformed =
            "{\"MessageTemplate\":\"x \\uD800 y in C:\\\\Users\\\\jtester\\\\AppData for jtester\","
            + "\"Exception\":\"Could not find \\u0027C:\\\\Users\\\\jtester\\\\My Files\\\\a b.txt\\u0027.\\n   at X() in D:\\\\Games\\\\a.cs:line 3\"}";
        WriteLog("launcher-20261127.jsonl", malformed + "\n" + Line("a good line for jtester"), daysOld: 0);
        WriteLog("launcher-20261126.jsonl", Line("yesterday"), daysOld: 1);
        WriteCrash("crash-0123456789abcdef0123456789abcdef.json", "{\"category\":\"x \\uDC00\"}");

        var result = await CreateExporter().ExportAsync(_destination, overwrite: false, TestContext.Current.CancellationToken);

        Assert.Equal(DiagnosticsExportOutcome.Exported, result.Outcome);
        Assert.Equal(3, result.IncludedFileCount);
        Assert.Equal(0, result.OmittedFileCount);
        var entries = ReadBundle();
        var lines = entries["logs-launcher-20261127.jsonl"].Split('\n');
        // The half pair became U+FFFD, and the line went through the JSON rules: every string was
        // redacted in its decoded form, so the quoted path and the frame after the line break are exact.
        using var repaired = JsonDocument.Parse(lines[0]);
        Assert.Equal(
            "x \uFFFD y in %USERPROFILE%/<path> for <user>",
            repaired.RootElement.GetProperty("MessageTemplate").GetString());
        Assert.Equal(
            "Could not find '%USERPROFILE%/<path>'.\n   at X() in <path>:line 3",
            repaired.RootElement.GetProperty("Exception").GetString());
        using var good = JsonDocument.Parse(lines[1]);
        Assert.Equal("a good line for <user>", good.RootElement.GetProperty("MessageTemplate").GetString());
        Assert.Contains("yesterday", entries["logs-launcher-20261126.jsonl"], StringComparison.Ordinal);
        Assert.Equal("{\"category\":\"x \uFFFD\"}", entries["crashes-crash-0123456789abcdef0123456789abcdef.json"]);
        Assert.All(entries.Values, text => Assert.DoesNotContain("jtester", text, StringComparison.OrdinalIgnoreCase));
        Assert.All(entries.Values, text => Assert.DoesNotContain("uD800", text, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AnUnexpectedExceptionIsAFailedExportWithoutAPartialFile()
    {
        WriteLog("launcher-20261127.jsonl", Line("event"), daysOld: 0);
        var exporter = new DiagnosticsExporter(
            _logs,
            _crashes,
            () => InstalledModsSnapshot.Empty,
            typeof(DiagnosticsExporter).Assembly,
            Identity,
            time: new ThrowingTimeProvider());

        var result = await exporter.ExportAsync(_destination, overwrite: false, TestContext.Current.CancellationToken);

        Assert.Equal(DiagnosticsExportOutcome.Failed, result.Outcome);
        Assert.Empty(Directory.GetFileSystemEntries(_output));
    }

    [Fact]
    public async Task ADestinationThatLeadsIntoTheSourceFoldersThroughAJunctionIsRefused()
    {
        WriteLog("launcher-20261127.jsonl", Line("event"), daysOld: 0);
        var exporter = CreateExporter();
        var token = TestContext.Current.CancellationToken;
        var logsBefore = Directory.GetFileSystemEntries(_logs);
        var crashesBefore = Directory.GetFileSystemEntries(_crashes);
        var logsAlias = Path.Combine(_output, "alias-to-logs");
        var crashesAlias = Path.Combine(_output, "alias-to-crashes");
        var rootAlias = Path.Combine(_output, "alias-to-data-root");
        var elsewhere = Directory.CreateDirectory(Path.Combine(_temporary.Path, "elsewhere")).FullName;
        var elsewhereAlias = Path.Combine(_output, "alias-to-elsewhere");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(logsAlias, _logs), "A junction could not be created here.");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(crashesAlias, _crashes), "A junction could not be created here.");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(rootAlias, _dataRoot), "A junction could not be created here.");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(elsewhereAlias, elsewhere), "A junction could not be created here.");

        foreach (var destination in new[]
        {
            Path.Combine(logsAlias, "bundle.zip"),
            Path.Combine(crashesAlias, "bundle.zip"),
            // The alias leads to the data root; below it the real log folder is reached.
            Path.Combine(rootAlias, "logs", "bundle.zip"),
            Path.Combine(rootAlias, "crashes", "bundle.zip")
        })
        {
            var result = await exporter.ExportAsync(destination, overwrite: true, token);
            Assert.Equal(DiagnosticsExportOutcome.DestinationUnavailable, result.Outcome);
        }

        Assert.Equal(logsBefore, Directory.GetFileSystemEntries(_logs));
        Assert.Equal(crashesBefore, Directory.GetFileSystemEntries(_crashes));

        // A junction that leads somewhere else is an ordinary destination.
        var allowed = await exporter.ExportAsync(Path.Combine(elsewhereAlias, "bundle.zip"), overwrite: false, token);
        Assert.Equal(DiagnosticsExportOutcome.Exported, allowed.Outcome);
        Assert.Equal(new FileInfo(Path.Combine(elsewhere, "bundle.zip")).Length, allowed.BundleBytes);
        Assert.Equal([Path.Combine(elsewhere, "bundle.zip")], Directory.GetFileSystemEntries(elsewhere));
    }

    [Fact]
    public async Task TheWholeApplicationDataFolderIsRefusedAsADestination()
    {
        WriteLog("launcher-20261127.jsonl", Line("event"), daysOld: 0);
        var downloads = Directory.CreateDirectory(Path.Combine(_dataRoot, "downloads", "packages")).FullName;
        var rootAlias = Path.Combine(_output, "alias-to-data-root");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(rootAlias, _dataRoot), "A junction could not be created here.");
        var exporter = new DiagnosticsExporter(
            _logs,
            _crashes,
            () => InstalledModsSnapshot.Empty,
            typeof(DiagnosticsExporter).Assembly,
            Identity,
            applicationDataDirectory: _dataRoot);
        var token = TestContext.Current.CancellationToken;
        var before = Directory.GetFileSystemEntries(_dataRoot, "*", SearchOption.AllDirectories);

        foreach (var destination in new[]
        {
            Path.Combine(_dataRoot, "bundle.zip"),
            Path.Combine(_dataRoot.ToUpperInvariant(), "bundle.zip"),
            Path.Combine(downloads, "bundle.zip"),
            Path.Combine(rootAlias, "bundle.zip"),
            Path.Combine(rootAlias, "downloads", "bundle.zip")
        })
        {
            var result = await exporter.ExportAsync(destination, overwrite: true, token);
            Assert.Equal(DiagnosticsExportOutcome.DestinationUnavailable, result.Outcome);
        }

        Assert.Equal(before, Directory.GetFileSystemEntries(_dataRoot, "*", SearchOption.AllDirectories));

        // Beside the data folder is fine.
        var allowed = await exporter.ExportAsync(_destination, overwrite: false, token);
        Assert.Equal(DiagnosticsExportOutcome.Exported, allowed.Outcome);
        Assert.Equal(new FileInfo(_destination).Length, allowed.BundleBytes);
    }

    [Theory]
    [InlineData(@"\\?\C:\Data\UniversalModLauncher\logs", @"C:\Data\UniversalModLauncher\logs", true)]
    [InlineData(@"\\?\C:\DATA\universalmodlauncher\LOGS", @"c:\data\UniversalModLauncher\logs", true)]
    [InlineData(@"\\?\C:\Data\UniversalModLauncher\logs", @"C:\Data\UniversalModLauncher\logs\", true)]
    // The handle led somewhere else: a junction, a substituted drive or a short name.
    [InlineData(@"\\?\D:\Private\logs", @"C:\Data\UniversalModLauncher\logs", false)]
    [InlineData(@"\\?\C:\Data\UniversalModLauncher\logs-old", @"C:\Data\UniversalModLauncher\logs", false)]
    [InlineData(@"\\?\C:\Data\UniversalModLauncher", @"C:\Data\UniversalModLauncher\logs", false)]
    [InlineData(@"\\?\C:\Users\Jane Tester\logs", @"C:\Users\JANETE~1\logs", false)]
    [InlineData(@"\\?\UNC\fileserver\share\logs", @"\\fileserver\share\logs", false)]
    [InlineData(@"C:\Data\UniversalModLauncher\logs", @"C:\Data\UniversalModLauncher\logs", false)]
    [InlineData("", @"C:\Data\UniversalModLauncher\logs", false)]
    public void AnOpenedSourceFolderMustBeExactlyTheFolderThatWasAskedFor(string finalPath, string requested, bool expected)
    {
        Assert.Equal(expected, DiagnosticsSourceDirectory.IsRequestedDirectory(finalPath, requested));
    }

    [Fact]
    public void ASourceFolderBelowAJunctionIsRefusedAsAReparsePointAndARealOneIsOpened()
    {
        var realRoot = Path.Combine(_temporary.Path, "real-root");
        Directory.Move(_dataRoot, realRoot);
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(_dataRoot, realRoot), "A junction could not be created here.");

        Assert.Null(DiagnosticsSourceDirectory.TryOpen(_logs, out var linkedProblem));
        Assert.Equal(DiagnosticsSourceProblem.ReparsePoint, linkedProblem);

        using var real = DiagnosticsSourceDirectory.TryOpen(Path.Combine(realRoot, "logs"), out var realProblem);
        Assert.NotNull(real);
        Assert.Equal(DiagnosticsSourceProblem.None, realProblem);
        // The final path of the real folder is the folder itself, in any case of its spelling.
        Assert.Equal(
            Path.Combine(realRoot, "logs"),
            DiagnosticsSourceDirectory.TryGetFinalDirectoryPath(Path.Combine(realRoot, "LOGS")),
            ignoreCase: true);
        Assert.Equal(
            Path.Combine(realRoot, "logs"),
            DiagnosticsSourceDirectory.TryGetFinalDirectoryPath(_logs),
            ignoreCase: true);
        Assert.Null(DiagnosticsSourceDirectory.TryGetFinalDirectoryPath(Path.Combine(realRoot, "missing")));
    }

    [Theory]
    // The final path of a folder behind a network name of this PC stays a network path.
    [InlineData(@"UNC\localhost\C$\Users\jane\AppData\Local\UniversalModLauncher\logs", true)]
    [InlineData(@"UNC\LOCALHOST\share", true)]
    [InlineData(@"unc\localhost.\share", true)]
    [InlineData(@"UNC\JANE-PC\share\folder", true)]
    [InlineData(@"UNC\jane-pc\share", true)]
    [InlineData(@"UNC\jane-pc.corp.example.test\share", true)]
    [InlineData(@"UNC\127.0.0.1\C$\Users", true)]
    [InlineData(@"UNC\127.8.9.10\share", true)]
    [InlineData(@"UNC\[::1]\C$", true)]
    [InlineData(@"UNC\[0:0:0:0:0:0:0:1]\C$", true)]
    [InlineData(@"UNC\[::1%4]\C$", true)]
    [InlineData(@"UNC\[::ffff:127.0.0.1]\C$", true)]
    [InlineData(@"UNC\--1.ipv6-literal.net\C$", true)]
    [InlineData(@"UNC\0-0-0-0-0-0-0-1.ipv6-literal.net\C$", true)]
    [InlineData(@"UNC\--1s4.ipv6-literal.net\C$", true)]
    [InlineData(@"UNC\--ffff-7f00-1.IPV6-LITERAL.NET\C$", true)]
    [InlineData(@"UNC\wsl.localhost\Ubuntu\mnt\c\Users", true)]
    [InlineData(@"UNC\wsl$\Ubuntu\mnt\c", true)]
    [InlineData(@"UNC\localhost@SSL\DavWWWRoot\folder", true)]
    [InlineData(@"UNC\127.0.0.1@8080\DavWWWRoot", true)]
    // A host that cannot be read is not trusted.
    [InlineData(@"UNC\\share", true)]
    [InlineData(@"UNC\", true)]
    // Other computers, and local paths, are not this rule's business.
    [InlineData(@"UNC\fileserver\share\folder", false)]
    [InlineData(@"UNC\JANE-PC2\share", false)]
    [InlineData(@"UNC\NOTJANE-PC\share", false)]
    [InlineData(@"UNC\localhost.example.test\share", false)]
    [InlineData(@"UNC\mylocalhost\share", false)]
    [InlineData(@"UNC\192.168.1.20\share", false)]
    [InlineData(@"UNC\128.0.0.1\share", false)]
    [InlineData(@"UNC\127.0.0.1.example.test\share", false)]
    [InlineData(@"UNC\1127.0.0.1\share", false)]
    [InlineData(@"UNC\[2001:db8::1]\share", false)]
    [InlineData(@"UNC\[::]\share", false)]
    [InlineData(@"UNC\[::2]\share", false)]
    [InlineData(@"UNC\[1::1]\share", false)]
    [InlineData(@"UNC\2001-db8--1.ipv6-literal.net\share", false)]
    [InlineData(@"UNC\[::1::1]\share", false)]
    [InlineData(@"C:\Users\jane\Desktop", false)]
    [InlineData(@"C:\UNC\localhost\share", false)]
    [InlineData("", false)]
    public void ANetworkPathThatLeadsBackToThisComputerIsRecognisedByItsHost(string finalPath, bool expected)
    {
        Assert.Equal(expected, DiagnosticsLocalShare.IsShareOfThisComputer(finalPath, MachineName));
        // Without a machine name the fixed local names and addresses still count.
        Assert.Equal(
            expected && !finalPath.Contains("jane-pc", StringComparison.OrdinalIgnoreCase),
            DiagnosticsLocalShare.IsShareOfThisComputer(finalPath, null));
    }

    [Fact]
    public void AFolderKeepsItsIdentityWhateverPathLeadsToIt()
    {
        var alias = Path.Combine(_output, "alias-to-data-root");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(alias, _dataRoot), "A junction could not be created here.");

        var root = DiagnosticsSourceDirectory.TryLocateDirectory(_dataRoot);
        var logs = DiagnosticsSourceDirectory.TryLocateDirectory(_logs);

        Assert.NotNull(root?.Identity);
        Assert.NotNull(logs?.Identity);
        Assert.Equal(root.Identity, DiagnosticsSourceDirectory.TryLocateDirectory(alias)?.Identity);
        Assert.Equal(root.Identity, DiagnosticsSourceDirectory.TryLocateDirectory(_dataRoot.ToUpperInvariant() + @"\")?.Identity);
        Assert.Equal(logs.Identity, DiagnosticsSourceDirectory.TryLocateDirectory(Path.Combine(alias, "logs"))?.Identity);
        Assert.NotEqual(root.Identity, logs.Identity);
        Assert.NotEqual(root.Identity, DiagnosticsSourceDirectory.TryLocateDirectory(_output)?.Identity);
        Assert.Null(DiagnosticsSourceDirectory.TryLocateDirectory(Path.Combine(_dataRoot, "missing")));

        // Every folder on the way counts: below the alias, the data folder is one of them.
        var below = DiagnosticsExporter.IdentitiesAtAndAbove(Path.Combine(alias, "logs"));
        Assert.Contains(logs.Identity.Value, below);
        Assert.Contains(root.Identity.Value, below);
        var outside = DiagnosticsExporter.IdentitiesAtAndAbove(_output);
        Assert.DoesNotContain(root.Identity.Value, outside);
        Assert.DoesNotContain(logs.Identity.Value, outside);
        Assert.Contains(DiagnosticsSourceDirectory.TryLocateDirectory(_temporary.Path)!.Identity!.Value, outside);
    }

    [Fact]
    public async Task AShareOfThisComputerIsRefusedAsADestinationUnderEveryLocalName()
    {
        // The administrative share of the drive (C$) reaches the temporary folder through the network stack.
        var localhost = LoopbackPath("localhost", _temporary.Path);
        Assert.SkipUnless(
            localhost is not null && Directory.Exists(localhost),
            "The administrative share of the temporary drive is not reachable through localhost here.");
        WriteLog("launcher-20261127.jsonl", Line("event"), daysOld: 0);
        var downloads = Directory.CreateDirectory(Path.Combine(_dataRoot, "downloads")).FullName;
        var exporter = new DiagnosticsExporter(
            _logs,
            _crashes,
            () => InstalledModsSnapshot.Empty,
            typeof(DiagnosticsExporter).Assembly,
            Identity,
            applicationDataDirectory: _dataRoot);
        var token = TestContext.Current.CancellationToken;
        var before = Directory.GetFileSystemEntries(_temporary.Path, "*", SearchOption.AllDirectories);

        // The folder behind the share is the same folder, and its final path is a network path
        // that no text comparison can match with the data folder.
        var root = DiagnosticsSourceDirectory.TryLocateDirectory(_dataRoot)!;
        var shared = DiagnosticsSourceDirectory.TryLocateDirectory(Path.Combine(localhost, "UniversalModLauncher"));
        Assert.NotNull(shared);
        Assert.StartsWith(@"UNC\localhost\", shared.FinalPath, StringComparison.OrdinalIgnoreCase);
        Assert.False(DiagnosticsExporter.IsInside(shared.FinalPath, root.FinalPath));
        Assert.NotNull(root.Identity);
        Assert.Equal(root.Identity, shared.Identity);
        Assert.Contains(
            root.Identity.Value,
            DiagnosticsExporter.IdentitiesAtAndAbove(Path.Combine(localhost, "UniversalModLauncher", "downloads")));
        Assert.DoesNotContain(root.Identity.Value, DiagnosticsExporter.IdentitiesAtAndAbove(Path.Combine(localhost, "output")));

        foreach (var host in new[] { "localhost", "LOCALHOST", "127.0.0.1", Environment.MachineName, "[::1]" })
        {
            var share = LoopbackPath(host, _temporary.Path)!;
            foreach (var destination in new[]
            {
                Path.Combine(share, "UniversalModLauncher", "bundle.zip"),
                Path.Combine(share, "UniversalModLauncher", "logs", "bundle.zip"),
                Path.Combine(share, "UniversalModLauncher", "crashes", "bundle.zip"),
                Path.Combine(share, "UniversalModLauncher", "downloads", "bundle.zip"),
                // Outside the data folder as well: from the final path of a local share nobody can tell where it is.
                Path.Combine(share, "output", "bundle.zip")
            })
            {
                var result = await exporter.ExportAsync(destination, overwrite: true, token);
                Assert.Equal(DiagnosticsExportOutcome.DestinationUnavailable, result.Outcome);
            }
        }

        Assert.Equal(before, Directory.GetFileSystemEntries(_temporary.Path, "*", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFileSystemEntries(downloads));

        // The same folder under its local name is an ordinary destination.
        var allowed = await exporter.ExportAsync(_destination, overwrite: false, token);
        Assert.Equal(DiagnosticsExportOutcome.Exported, allowed.Outcome);
    }

    [Fact]
    public void AFailureWhileListingASourceFolderDoesNotLeaveTheFolderLocked()
    {
        File.WriteAllText(Path.Combine(_logs, new string('a', 60) + "!"), "not a log");
        // The allowlist pattern is the part of listing that a test can make fail: on this name
        // it backtracks without end and gives up after a millisecond.
        var failing = new Regex("^(a+)+$", RegexOptions.None, TimeSpan.FromMilliseconds(1));
        var sources = new Dictionary<string, object?>(StringComparer.Ordinal);
        var candidates = new List<DiagnosticsExporter.Candidate>();

        Assert.Throws<RegexMatchTimeoutException>(
            () => DiagnosticsExporter.OpenSource("logs", _logs, failing, 7, "logs-", sources, candidates));

        Assert.Empty(candidates);
        Assert.Empty(sources);
        // An open source handle denies renaming and deleting the folder; none is left behind.
        var renamed = _logs + "-renamed";
        Directory.Move(_logs, renamed);
        Assert.True(Directory.Exists(renamed));

        // The control: while a source is held, the same rename is refused, and it works again afterwards.
        var allowed = new Regex("^launcher-", RegexOptions.None, TimeSpan.FromSeconds(5));
        using (var held = DiagnosticsExporter.OpenSource("logs", renamed, allowed, 7, "logs-", sources, candidates))
        {
            Assert.NotNull(held);
            var refused = Record.Exception(() => Directory.Move(renamed, _logs));
            Assert.True(refused is IOException or UnauthorizedAccessException, $"Expected the rename to be refused, got {refused?.GetType().Name ?? "no exception"}.");
        }

        Directory.Move(renamed, _logs);
        Directory.Delete(_logs, recursive: true);
        Assert.False(Directory.Exists(_logs));
    }

    [Fact]
    public async Task UnusableDestinationsAreRefusedBeforeAnythingIsWritten()
    {
        WriteLog("launcher-20261127.jsonl", Line("event"), daysOld: 0);
        var exporter = CreateExporter();
        var token = TestContext.Current.CancellationToken;
        var logsBefore = Directory.GetFileSystemEntries(_logs);
        var crashesBefore = Directory.GetFileSystemEntries(_crashes);

        foreach (var destination in new[]
        {
            "relative.zip",
            string.Empty,
            Path.Combine(_output, "missing-folder", "bundle.zip"),
            _output,
            Path.Combine(_logs, "bundle.zip"),
            Path.Combine(_crashes, "bundle.zip"),
            Path.Combine(_logs.ToUpperInvariant(), "nested", "bundle.zip"),
            @"\\?\" + _destination,
            @"\\.\" + _destination
        })
        {
            var result = await exporter.ExportAsync(destination, overwrite: true, token);
            Assert.Equal(DiagnosticsExportOutcome.DestinationUnavailable, result.Outcome);
        }

        Assert.Empty(Directory.GetFileSystemEntries(_output));
        Assert.Equal(logsBefore, Directory.GetFileSystemEntries(_logs));
        Assert.Equal(crashesBefore, Directory.GetFileSystemEntries(_crashes));
    }

    [Fact]
    public async Task MissingSourcesAndAnUnreadableModListStillProduceAnHonestBundle()
    {
        Directory.Delete(_logs);
        Directory.Delete(_crashes);
        var exporter = new DiagnosticsExporter(
            _logs,
            null,
            () => throw new InvalidOperationException("records unavailable"),
            typeof(DiagnosticsExporter).Assembly,
            Identity);

        var result = await exporter.ExportAsync(_destination, overwrite: false, TestContext.Current.CancellationToken);

        Assert.Equal(DiagnosticsExportOutcome.Exported, result.Outcome);
        Assert.Equal(0, result.IncludedFileCount);
        var entries = ReadBundle();
        using var installed = JsonDocument.Parse(entries["installed-mods.json"]);
        Assert.False(installed.RootElement.GetProperty("available").GetBoolean());
        Assert.Empty(installed.RootElement.GetProperty("mods").EnumerateArray());
        using var manifest = JsonDocument.Parse(entries["manifest.json"]);
        Assert.All(["logs", "crashes"], source => Assert.Equal(
            "missing",
            manifest.RootElement.GetProperty("sources").GetProperty(source).GetProperty("status").GetString()));
        Assert.False(Directory.Exists(_logs));
    }

    private DiagnosticsExporter CreateExporter(
        Func<InstalledModsSnapshot>? installedMods = null,
        DiagnosticsExportLimits? limits = null) =>
        new(
            _logs,
            _crashes,
            installedMods ?? (() => InstalledModsSnapshot.Empty),
            typeof(DiagnosticsExporter).Assembly,
            Identity,
            limits);

    private Dictionary<string, string> ReadBundle()
    {
        using var archive = ZipFile.OpenRead(_destination);
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            entries.Add(entry.FullName, reader.ReadToEnd());
        }

        return entries;
    }

    /// <summary>One event as the launcher's Serilog JSON formatter writes it, for a user called <paramref name="name"/>.</summary>
    private static string SerilogStyleLine(string name) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["Timestamp"] = "2026-11-27T10:00:00.0000000+01:00",
            ["Level"] = "Information",
            ["MessageTemplate"] = "Performed {Action} for {Account}: Timestamp MaxBundleBytes Category Pattern",
            ["Properties"] = new Dictionary<string, object?>
            {
                ["Action"] = "export",
                ["Account"] = name,
                ["User"] = "local",
                ["Profile"] = "default",
                ["Main"] = true,
                ["MaxBundleBytes"] = 10485760,
                ["Timestamp"] = 638000000000000000,
                ["Category"] = "Catalog pattern permission",
                ["Words"] = "Tedium, Maximum, Performance, Userland, Timestamp",
                ["Owner"] = $"owner DESKTOP-9XK2\\{name.ToLowerInvariant()}, also {name.ToUpperInvariant()}'s",
                ["Home"] = $@"C:\Users\{name}\AppData\Local\UniversalModLauncher",
                ["Folder"] = $@"c:\users\{name.ToUpperInvariant()}",
                ["SourceContext"] = "Launcher.App.ViewModels.MainWindowViewModel"
            }
        });

    /// <summary>
    /// A placeholder that touches a letter or digit is a word that was cut apart, such as
    /// "&lt;user&gt;estamp"; a placeholder inside another one is a placeholder that was rewritten.
    /// </summary>
    private static void AssertNoPlaceholderTouchesAWord(string text)
    {
        Assert.DoesNotMatch(@"[A-Za-z0-9]<(?:user|machine)>|<(?:user|machine)>[A-Za-z0-9]", text);
        Assert.DoesNotContain("<<", text, StringComparison.Ordinal);
        Assert.DoesNotContain(">>", text, StringComparison.Ordinal);
        Assert.DoesNotContain("%<", text, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"%[A-Za-z]*<(?:user|machine|path)>[A-Za-z]*%", text);
    }

    private static List<string> PropertyNames(JsonElement element)
    {
        var names = new List<string>();
        void Visit(JsonElement current)
        {
            if (current.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in current.EnumerateObject())
                {
                    names.Add(property.Name);
                    Visit(property.Value);
                }
            }
            else if (current.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in current.EnumerateArray())
                {
                    Visit(item);
                }
            }
        }

        Visit(element);
        return names;
    }

    private sealed class ThrowingTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("the clock failed");
    }

    private static string Line(string message) =>
        JsonSerializer.Serialize(new { Timestamp = "2026-11-27T10:00:00Z", Level = "Information", MessageTemplate = message });

    private void WriteLog(string name, string content, int daysOld)
    {
        var path = Path.Combine(_logs, name);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc).AddDays(-daysOld));
    }

    private void WriteCrash(string name, string content, int daysOld = 2)
    {
        var path = Path.Combine(_crashes, name);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc).AddDays(-daysOld));
    }

    private void WriteSentinel(string folder, string name, string content)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_dataRoot, folder)).FullName;
        File.WriteAllText(Path.Combine(directory, name), content);
    }

    /// <summary>
    /// The path of a local folder through the administrative share of its drive on
    /// <paramref name="host"/>: for C:\Temp, the folder Temp on the share C$ of that host.
    /// </summary>
    private static string? LoopbackPath(string host, string localPath)
    {
        var root = Path.GetPathRoot(localPath);
        return root is { Length: 3 } && root[1] == ':'
            ? $@"\\{host}\{root[0]}$\{localPath[3..]}"
            : null;
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
