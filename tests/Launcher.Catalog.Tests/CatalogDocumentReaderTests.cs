using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Launcher.Core.Catalog;

namespace Launcher.Catalog.Tests;

public sealed class CatalogDocumentReaderTests
{
    [Theory]
    [MemberData(nameof(CatalogCases.RejectNames), MemberType = typeof(CatalogCases))]
    public void Rejects_each_invalid_document_with_its_exact_location_and_reason(string name)
    {
        var expected = CatalogCases.All.Rejects[name];
        var document = expected.Build();

        var error = Assert.Throws<DocumentValidationException>(() => CatalogDocumentReader.Read(document));

        Assert.Equal(expected.Location, error.Location);
        Assert.Equal(expected.Reason, error.Reason);
        Assert.Equal($"{expected.Location} {expected.Reason}.", error.Message);
        Assert.False(CatalogDocumentReader.TryRead(document, out var snapshot, out var tryError));
        Assert.Null(snapshot);
        Assert.NotNull(tryError);
        Assert.Equal(error.Message, tryError.Message);
    }

    [Theory]
    [MemberData(nameof(CatalogCases.AcceptNames), MemberType = typeof(CatalogCases))]
    public void Accepts_each_valid_document(string name)
    {
        var document = CatalogCases.All.Accepts[name]();

        Assert.True(CatalogDocumentReader.TryRead(document, out var snapshot, out var error), error?.Message);
        Assert.NotNull(snapshot);
        Assert.Null(error);
    }

    [Fact]
    public void Reads_every_value_of_the_base_document()
    {
        var catalog = CatalogDocumentReader.Read(TestDocuments.Utf8(TestDocuments.Catalog));

        Assert.Equal(1, catalog.SchemaVersion);
        Assert.Equal(7, catalog.Revision);
        Assert.Equal(new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero), catalog.PublishedAt);
        Assert.Equal(["game-one", "game-two"], catalog.Games.Select(game => game.Id));

        var gameOne = catalog.Games[0];
        Assert.Equal("Game One", gameOne.DisplayName);
        Assert.Equal([CatalogPlatform.Windows], gameOne.SupportedPlatforms);
        Assert.Equal(
            [new GameDetectionMethod(GameDetectionKind.Steam, 100), new GameDetectionMethod(GameDetectionKind.Manual, null)],
            gameOne.DetectionMethods);
        Assert.NotNull(gameOne.Launch);
        Assert.Equal(GameLaunchMode.Steam, gameOne.Launch.Mode);
        Assert.Equal(100u, gameOne.Launch.SteamAppId);
        Assert.Null(gameOne.Launch.Executable);
        Assert.Equal(["-windowed"], gameOne.Launch.Arguments);

        var gameTwo = catalog.Games[1];
        Assert.Equal([CatalogPlatform.Windows, CatalogPlatform.Linux], gameTwo.SupportedPlatforms);
        Assert.Equal([new GameDetectionMethod(GameDetectionKind.Manual, null)], gameTwo.DetectionMethods);
        Assert.NotNull(gameTwo.Launch);
        Assert.Equal(GameLaunchMode.Direct, gameTwo.Launch.Mode);
        Assert.Equal("bin/Game Two.exe", gameTwo.Launch.Executable);
        Assert.Null(gameTwo.Launch.SteamAppId);
        Assert.Empty(gameTwo.Launch.Arguments);

        Assert.Equal(["mod-one", "mod-two"], catalog.Mods.Select(mod => mod.Id));
        var modOne = catalog.Mods[0];
        Assert.Equal("Mod One", modOne.DisplayName);
        Assert.Equal("First line.\nSecond line.", modOne.Description);
        Assert.Equal("Owner", modOne.Publisher);
        Assert.Equal(["game-one", "game-two"], modOne.SupportedGameIds);
        Assert.Equal("1.0.0", modOne.LatestVersion?.ToString());
        Assert.Equal(["1.0.0", "0.9.0-beta.1"], modOne.Releases.Select(release => release.Version.ToString()));
        Assert.Same(modOne.Releases[0], modOne.LatestRelease);

        var release = modOne.Releases[0];
        Assert.Equal(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero), release.PublishedAt);
        Assert.Equal("https://example.com/packages/mod-one-1.0.0.umod?channel=stable", release.PackageUri.AbsoluteUri);
        Assert.Equal(TestDocuments.HashA, release.PackageSha256);
        Assert.Equal(1234, release.PackageSizeBytes);
        Assert.Equal("", release.Changelog);
        Assert.Equal(
            [("game-one", CompatibilityStatus.Verified, ">=1.0.0 <2.0.0")],
            release.Compatibility.Select(entry => (entry.GameId, entry.Status, entry.GameVersionConstraint.Text)));
        Assert.Equal(CompatibilityStatus.Verified, release.CompatibilityFor("game-one"));
        Assert.Equal(CompatibilityStatus.Unknown, release.CompatibilityFor("game-two"));
        Assert.Equal(
            [("mod-two", "*", DependencyDistribution.Separate), ("bundled-library", "1.2.3", DependencyDistribution.Bundled)],
            release.Dependencies.Select(dependency => (dependency.ModId, dependency.VersionConstraint.Text, dependency.Distribution)));

        var beta = modOne.Releases[1];
        Assert.Equal("- Beta.", beta.Changelog);
        Assert.Equal(1, beta.PackageSizeBytes);
        Assert.Empty(beta.Compatibility);
        Assert.Empty(beta.Dependencies);

        var modTwo = catalog.Mods[1];
        Assert.Null(modTwo.LatestVersion);
        Assert.Null(modTwo.LatestRelease);
        Assert.Empty(modTwo.Releases);
    }

    [Fact]
    public void Reads_omitted_required_games_as_empty()
    {
        var catalog = CatalogDocumentReader.Read(TestDocuments.Utf8(TestDocuments.Catalog));

        Assert.All(catalog.Mods.SelectMany(mod => mod.Releases), release => Assert.Empty(release.RequiredGameIds));
    }

    [Fact]
    public void Reads_required_games_per_release_in_order()
    {
        var document = TestDocuments.Build(
            TestDocuments.Catalog,
            root =>
            {
                JsonEdits.Set("mods.0.releases.0.requiredGameIds", new JsonArray("game-one", "cloverpit"))(root);
                JsonEdits.Set("mods.0.releases.1.requiredGameIds", new JsonArray())(root);
            });

        var releases = CatalogDocumentReader.Read(document).Mods[0].Releases;

        Assert.Equal(["game-one", "cloverpit"], releases[0].RequiredGameIds);
        Assert.Empty(releases[1].RequiredGameIds);
    }

    [Fact]
    public void Accepts_one_leading_byte_order_mark()
    {
        byte[] document = [0xEF, 0xBB, 0xBF, .. TestDocuments.Utf8(TestDocuments.Catalog)];

        Assert.Equal(7, CatalogDocumentReader.Read(document).Revision);
    }

    [Fact]
    public void Rejects_a_second_byte_order_mark_as_invalid_json()
    {
        byte[] document = [0xEF, 0xBB, 0xBF, 0xEF, 0xBB, 0xBF, .. TestDocuments.Utf8(TestDocuments.Catalog)];

        AssertInvalidJson(document, "is not valid JSON (line 1, byte 1)");
    }

    [Theory]
    [InlineData("", "is not valid JSON (line 1, byte 1)")]
    [InlineData("{\n  \"schemaVersion\": 1,\n}", "is not valid JSON (line 3, byte 1)")]
    [InlineData("{\n  \"schemaVersion\": 1,\n  // comment\n  \"revision\": 7\n}", "is not valid JSON (line 3, byte 3)")]
    [InlineData("{\"schemaVersion\": 1} {}", "is not valid JSON (line 1, byte 22)")]
    public void Reports_invalid_json_with_its_one_based_position(string json, string reason) =>
        AssertInvalidJson(TestDocuments.Utf8(json), reason);

    [Fact]
    public void Accepts_the_maximum_nesting_depth()
    {
        var document = Nested(CatalogLimits.MaxDepth - 1);

        var error = Assert.Throws<DocumentValidationException>(() => CatalogDocumentReader.Read(document));

        // The document parses; the nested value then fails as an unsupported property.
        Assert.Equal("$", error.Location);
        Assert.Equal(Reasons.Unsupported("x"), error.Reason);
    }

    [Fact]
    public void Rejects_nesting_beyond_the_maximum_depth_as_invalid_json()
    {
        var error = Assert.Throws<DocumentValidationException>(() => CatalogDocumentReader.Read(Nested(CatalogLimits.MaxDepth)));

        Assert.Equal("$", error.Location);
        Assert.StartsWith("is not valid JSON (line 1, byte ", error.Reason, StringComparison.Ordinal);
        Assert.IsType<JsonException>(error.InnerException, exactMatch: false);
    }

    [Fact]
    public void Accepts_a_document_of_exactly_the_maximum_size()
    {
        var document = Padded(TestDocuments.Catalog, CatalogLimits.MaxDocumentBytes);

        Assert.Equal(7, CatalogDocumentReader.Read(document).Revision);
    }

    [Fact]
    public void Rejects_an_oversized_document_before_parsing_it()
    {
        var document = Padded("not JSON", CatalogLimits.MaxDocumentBytes + 1);

        var error = Assert.Throws<DocumentValidationException>(() => CatalogDocumentReader.Read(document));

        Assert.Equal("$", error.Location);
        Assert.Equal($"exceeds the {CatalogLimits.MaxDocumentBytes}-byte document limit", error.Reason);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public void Throws_only_validation_errors_for_corrupted_documents()
    {
        var random = new Random(20260501);
        var original = TestDocuments.Utf8(TestDocuments.Catalog);
        for (var iteration = 0; iteration < 5000; iteration++)
        {
            var document = original.ToArray();
            for (var change = random.Next(1, 4); change > 0; change--)
            {
                document[random.Next(document.Length)] = (byte)random.Next(256);
            }

            try
            {
                CatalogDocumentReader.Read(document);
            }
            catch (DocumentValidationException)
            {
                // Expected for most corruptions; any other exception type fails the test.
            }
        }
    }

    internal static void AssertInvalidJson(byte[] document, string reason)
    {
        var error = Assert.Throws<DocumentValidationException>(() => CatalogDocumentReader.Read(document));

        Assert.Equal("$", error.Location);
        Assert.Equal(reason, error.Reason);
        Assert.IsType<JsonException>(error.InnerException, exactMatch: false);
    }

    internal static byte[] Padded(string json, int length)
    {
        var bytes = new byte[length];
        var used = Encoding.UTF8.GetBytes(json, bytes);
        bytes.AsSpan(used).Fill((byte)' ');
        return bytes;
    }

    private static byte[] Nested(int arrays) =>
        TestDocuments.Utf8("{\"schemaVersion\":1,\"x\":" + new string('[', arrays) + new string(']', arrays) + "}");
}
