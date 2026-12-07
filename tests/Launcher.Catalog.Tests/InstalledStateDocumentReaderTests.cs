using System.Text;
using Launcher.Core.Catalog;
using Launcher.Core.Mods;

namespace Launcher.Catalog.Tests;

/// <summary>
/// The development-only installed-state preview document is untrusted input like any other file:
/// strict shape, exact locations, no extra properties, and only validation errors on corruption.
/// </summary>
public sealed class InstalledStateDocumentReaderTests
{
    private const string ModOne = "{\"gameId\":\"game-one\",\"modId\":\"mod-one\",\"version\":\"1.0.0\"}";

    [Fact]
    public void Reads_every_value_in_order()
    {
        var json =
            "{\"schemaVersion\":1,\"installedMods\":[" +
            "{\"gameId\":\"game-one\",\"modId\":\"mod-two\",\"version\":\"2.0.0-beta.1\"}," +
            ModOne + "]}";

        var mods = InstalledStateDocumentReader.Read(Utf8(json));

        Assert.Equal(
            [
                new InstalledModInfo("game-one", "mod-two", SemanticVersion.Parse("2.0.0-beta.1")),
                new InstalledModInfo("game-one", "mod-one", SemanticVersion.Parse("1.0.0"))
            ],
            mods);
    }

    [Fact]
    public void Accepts_an_empty_list()
    {
        Assert.Empty(InstalledStateDocumentReader.Read(Utf8("{\"schemaVersion\":1,\"installedMods\":[]}")));
    }

    [Fact]
    public void Accepts_the_same_mod_id_for_different_games()
    {
        var json =
            "{\"schemaVersion\":1,\"installedMods\":[" +
            "{\"gameId\":\"game-one\",\"modId\":\"shared\",\"version\":\"1.0.0\"}," +
            "{\"gameId\":\"game-two\",\"modId\":\"shared\",\"version\":\"1.0.0\"}]}";

        Assert.Equal(2, InstalledStateDocumentReader.Read(Utf8(json)).Count);
    }

    [Fact]
    public void Accepts_the_maximum_number_of_mods()
    {
        var mods = InstalledStateDocumentReader.Read(Utf8(WithMods(InstalledStateLimits.MaxMods)));

        Assert.Equal(InstalledStateLimits.MaxMods, mods.Count);
    }

    [Fact]
    public void Rejects_more_than_the_maximum_number_of_mods()
    {
        var error = Assert.Throws<DocumentValidationException>(
            () => InstalledStateDocumentReader.Read(Utf8(WithMods(InstalledStateLimits.MaxMods + 1))));

        Assert.Equal("$.installedMods", error.Location);
        Assert.Equal(Reasons.Items(0, InstalledStateLimits.MaxMods), error.Reason);
    }

    [Fact]
    public void Accepts_one_leading_byte_order_mark()
    {
        byte[] document = [0xEF, 0xBB, 0xBF, .. Utf8("{\"schemaVersion\":1,\"installedMods\":[" + ModOne + "]}")];

        Assert.Single(InstalledStateDocumentReader.Read(document));
    }

    [Theory]
    [InlineData("[]", "$", Reasons.MustBeObject)]
    [InlineData("\"text\"", "$", Reasons.MustBeObject)]
    [InlineData("{}", "$", "is missing required property 'schemaVersion'")]
    [InlineData("{\"installedMods\":[]}", "$", "is missing required property 'schemaVersion'")]
    [InlineData("{\"schemaVersion\":1}", "$", "is missing required property 'installedMods'")]
    [InlineData("{\"schemaVersion\":\"1\",\"installedMods\":[]}", "$.schemaVersion", Reasons.MustBeInteger)]
    [InlineData("{\"schemaVersion\":1.5,\"installedMods\":[]}", "$.schemaVersion", Reasons.MustBeInteger)]
    [InlineData("{\"schemaVersion\":0,\"installedMods\":[]}", "$.schemaVersion", "must be between 1 and 1")]
    [InlineData("{\"schemaVersion\":2,\"installedMods\":[]}", "$.schemaVersion", "must be between 1 and 1")]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[],\"extra\":true}", "$", "contains unsupported property 'extra'")]
    [InlineData("{\"schemaVersion\":1,\"schemaVersion\":1,\"installedMods\":[]}", "$.schemaVersion", Reasons.Duplicated)]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[],\"installedMods\":[]}", "$.installedMods", Reasons.Duplicated)]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":{}}", "$.installedMods", Reasons.MustBeArray)]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":null}", "$.installedMods", Reasons.MustBeArray)]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[\"text\"]}", "$.installedMods[0]", Reasons.MustBeObject)]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{}]}", "$.installedMods[0]", "is missing required property 'gameId'")]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"g\"}]}", "$.installedMods[0]", "is missing required property 'modId'")]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"g\",\"modId\":\"m\"}]}", "$.installedMods[0]", "is missing required property 'version'")]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"g\",\"modId\":\"m\",\"version\":\"1.0.0\",\"path\":\"C:\\\\x\"}]}", "$.installedMods[0]", "contains unsupported property 'path'")]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"a\",\"gameId\":\"b\",\"modId\":\"m\",\"version\":\"1.0.0\"}]}", "$.installedMods[0].gameId", Reasons.Duplicated)]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":5,\"modId\":\"m\",\"version\":\"1.0.0\"}]}", "$.installedMods[0].gameId", Reasons.MustBeString)]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"\",\"modId\":\"m\",\"version\":\"1.0.0\"}]}", "$.installedMods[0].gameId", Reasons.StableIdFormat)]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"Game\",\"modId\":\"m\",\"version\":\"1.0.0\"}]}", "$.installedMods[0].gameId", Reasons.StableIdFormat)]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"a b\",\"modId\":\"m\",\"version\":\"1.0.0\"}]}", "$.installedMods[0].gameId", Reasons.StableIdFormat)]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"..\\\\x\",\"modId\":\"m\",\"version\":\"1.0.0\"}]}", "$.installedMods[0].gameId", Reasons.StableIdFormat)]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"g\",\"modId\":\"Mod\",\"version\":\"1.0.0\"}]}", "$.installedMods[0].modId", Reasons.StableIdFormat)]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"g\",\"modId\":null,\"version\":\"1.0.0\"}]}", "$.installedMods[0].modId", Reasons.MustBeString)]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"g\",\"modId\":\"m\",\"version\":\"1.0\"}]}", "$.installedMods[0].version", Reasons.VersionFormat)]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"g\",\"modId\":\"m\",\"version\":\"v1.0.0\"}]}", "$.installedMods[0].version", Reasons.VersionFormat)]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"g\",\"modId\":\"m\",\"version\":\"01.0.0\"}]}", "$.installedMods[0].version", Reasons.VersionFormat)]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[{\"gameId\":\"g\",\"modId\":\"m\",\"version\":1}]}", "$.installedMods[0].version", Reasons.MustBeString)]
    public void Rejects_each_invalid_document_with_its_exact_location_and_reason(string json, string location, string reason)
    {
        var error = Assert.Throws<DocumentValidationException>(() => InstalledStateDocumentReader.Read(Utf8(json)));

        Assert.Equal(location, error.Location);
        Assert.Equal(reason, error.Reason);
        Assert.Equal($"{location} {reason}.", error.Message);
    }

    [Fact]
    public void Rejects_a_second_entry_for_the_same_game_and_mod_even_with_another_version()
    {
        var json =
            "{\"schemaVersion\":1,\"installedMods\":[" +
            ModOne + "," +
            "{\"gameId\":\"game-one\",\"modId\":\"mod-one\",\"version\":\"1.1.0\"}]}";

        var error = Assert.Throws<DocumentValidationException>(() => InstalledStateDocumentReader.Read(Utf8(json)));

        Assert.Equal("$.installedMods[1]", error.Location);
        Assert.Equal("duplicates another entry for the same game and mod", error.Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[],}")]
    [InlineData("{\"schemaVersion\":1,/* comment */\"installedMods\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"installedMods\":[]} {}")]
    public void Reports_malformed_json_as_a_validation_error(string json)
    {
        var error = Assert.Throws<DocumentValidationException>(() => InstalledStateDocumentReader.Read(Utf8(json)));

        Assert.Equal("$", error.Location);
        Assert.StartsWith("is not valid JSON (line ", error.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Rejects_nesting_beyond_the_maximum_depth_as_invalid_json()
    {
        var depth = InstalledStateLimits.MaxDepth;
        var json = "{\"schemaVersion\":1,\"installedMods\":" + new string('[', depth) + new string(']', depth) + "}";

        var error = Assert.Throws<DocumentValidationException>(() => InstalledStateDocumentReader.Read(Utf8(json)));

        Assert.Equal("$", error.Location);
        Assert.StartsWith("is not valid JSON (line ", error.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Accepts_a_document_of_exactly_the_maximum_size()
    {
        var document = CatalogDocumentReaderTests.Padded(
            "{\"schemaVersion\":1,\"installedMods\":[]}",
            InstalledStateLimits.MaxDocumentBytes);

        Assert.Empty(InstalledStateDocumentReader.Read(document));
    }

    [Fact]
    public void Rejects_an_oversized_document_before_parsing_it()
    {
        var document = CatalogDocumentReaderTests.Padded("not JSON", InstalledStateLimits.MaxDocumentBytes + 1);

        var error = Assert.Throws<DocumentValidationException>(() => InstalledStateDocumentReader.Read(document));

        Assert.Equal("$", error.Location);
        Assert.Equal($"exceeds the {InstalledStateLimits.MaxDocumentBytes}-byte document limit", error.Reason);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void Throws_only_validation_errors_for_corrupted_documents()
    {
        var random = new Random(20261104);
        var original = Utf8("{\"schemaVersion\":1,\"installedMods\":[" + ModOne + ",{\"gameId\":\"game-two\",\"modId\":\"mod-two\",\"version\":\"2.0.0+build.5\"}]}");
        for (var iteration = 0; iteration < 3000; iteration++)
        {
            var document = original.ToArray();
            for (var change = random.Next(1, 4); change > 0; change--)
            {
                document[random.Next(document.Length)] = (byte)random.Next(256);
            }

            try
            {
                InstalledStateDocumentReader.Read(document);
            }
            catch (DocumentValidationException)
            {
                // Expected for most corruptions; any other exception type fails the test.
            }
        }
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static string WithMods(int count)
    {
        var entries = Enumerable.Range(0, count)
            .Select(index => $"{{\"gameId\":\"game-one\",\"modId\":\"mod-{index}\",\"version\":\"1.0.0\"}}");
        return "{\"schemaVersion\":1,\"installedMods\":[" + string.Join(',', entries) + "]}";
    }
}
