using System.Text.Json;
using System.Text.Json.Nodes;
using Launcher.Core.Catalog;
using static Launcher.Catalog.Tests.JsonEdits;

namespace Launcher.Catalog.Tests;

public sealed class UmodManifestReaderTests
{
    [Theory]
    [MemberData(nameof(ManifestCases.RejectNames), MemberType = typeof(ManifestCases))]
    public void Rejects_each_invalid_manifest_with_its_exact_location_and_reason(string name)
    {
        var expected = ManifestCases.All.Rejects[name];

        var error = Assert.Throws<DocumentValidationException>(() => UmodManifestReader.Read(expected.Build()));

        Assert.Equal(expected.Location, error.Location);
        Assert.Equal(expected.Reason, error.Reason);
        Assert.Equal($"{expected.Location} {expected.Reason}.", error.Message);
    }

    [Theory]
    [MemberData(nameof(ManifestCases.AcceptNames), MemberType = typeof(ManifestCases))]
    public void Accepts_each_valid_manifest(string name)
    {
        var manifest = UmodManifestReader.Read(ManifestCases.All.Accepts[name]());

        Assert.Equal(1, manifest.SchemaVersion);
    }

    [Fact]
    public void Reads_every_value_of_the_base_manifest()
    {
        var manifest = UmodManifestReader.Read(TestDocuments.Utf8(TestDocuments.Manifest));

        Assert.Equal(1, manifest.SchemaVersion);
        Assert.Equal("mod-one", manifest.ModId);
        Assert.Equal("1.0.0", manifest.Version.ToString());
        Assert.Equal(new UmodInstaller(UmodInstallerType.BepInExPlugin, null), manifest.Installer);
        Assert.Equal([("game-one", "*")], manifest.Games.Select(game => (game.GameId, game.VersionConstraint.Text)));
        Assert.True(manifest.Games[0].VersionConstraint.IsAny);
        Assert.Equal(
            [("mod-two", ">=1.0.0", DependencyDistribution.Separate)],
            manifest.Dependencies.Select(dependency => (dependency.ModId, dependency.VersionConstraint.Text, dependency.Distribution)));
        Assert.Equal(
            [("bepinex", ">=5.4.0 <6.0.0")],
            manifest.Requirements.Select(requirement => (requirement.Id, requirement.VersionConstraint.Text)));
        Assert.Equal(
            [
                new UmodFile("payload/ModOne.dll", "ModOne/ModOne.dll", 3, TestDocuments.HashA),
                new UmodFile("payload/readme.txt", "ModOne/readme.txt", 0, TestDocuments.EmptySha256)
            ],
            manifest.Files);
    }

    [Theory]
    [InlineData("game-root", FileOverlayRoot.GameRoot)]
    [InlineData("managed-profile", FileOverlayRoot.ManagedProfile)]
    public void Reads_the_file_overlay_root(string root, FileOverlayRoot expected)
    {
        var document = TestDocuments.Build(
            TestDocuments.Manifest, Set("installer", new JsonObject { ["type"] = "file-overlay", ["root"] = root }));

        Assert.Equal(new UmodInstaller(UmodInstallerType.FileOverlay, expected), UmodManifestReader.Read(document).Installer);
    }

    [Fact]
    public void Reads_omitted_requirements_as_empty()
    {
        var document = TestDocuments.Build(TestDocuments.Manifest, Remove("requirements"));

        Assert.Empty(UmodManifestReader.Read(document).Requirements);
    }

    [Fact]
    public void Reads_omitted_required_games_as_empty()
    {
        Assert.Empty(UmodManifestReader.Read(TestDocuments.Utf8(TestDocuments.Manifest)).RequiredGameIds);
    }

    [Fact]
    public void Reads_required_games_in_order()
    {
        var document = TestDocuments.Build(
            TestDocuments.Manifest, Set("requiredGameIds", new JsonArray("game-one", "cloverpit")));

        Assert.Equal(["game-one", "cloverpit"], UmodManifestReader.Read(document).RequiredGameIds);
    }

    [Fact]
    public void Keeps_build_metadata_in_the_version_text()
    {
        var document = TestDocuments.Build(TestDocuments.Manifest, Set("version", "1.0.0+build.5"));

        Assert.Equal("1.0.0+build.5", UmodManifestReader.Read(document).Version.ToString());
    }

    [Fact]
    public void Applies_the_caller_file_count_limit()
    {
        var document = TestDocuments.Build(TestDocuments.Manifest, Set("files.2", ManifestCases.File(2)));

        var error = Assert.Throws<DocumentValidationException>(
            () => UmodManifestReader.Read(document, maxFiles: 2, ManifestCases.MaxFileBytes, ManifestCases.MaxTotalBytes));

        Assert.Equal("$.files", error.Location);
        Assert.Equal(Reasons.Items(1, 2), error.Reason);
    }

    [Fact]
    public void Applies_the_caller_file_size_limit()
    {
        var document = TestDocuments.Utf8(TestDocuments.Manifest);

        var error = Assert.Throws<DocumentValidationException>(
            () => UmodManifestReader.Read(document, maxFiles: 2047, maxFileBytes: 2, ManifestCases.MaxTotalBytes));

        Assert.Equal("$.files[0].sizeBytes", error.Location);
        Assert.Equal(Reasons.Between(0, 2), error.Reason);
    }

    [Fact]
    public void Applies_the_caller_total_size_limit()
    {
        var document = TestDocuments.Utf8(TestDocuments.Manifest);

        var error = Assert.Throws<DocumentValidationException>(
            () => UmodManifestReader.Read(document, maxFiles: 2047, ManifestCases.MaxFileBytes, maxTotalBytes: 2));

        Assert.Equal("$.files[0].sizeBytes", error.Location);
        Assert.Equal("makes the declared files exceed 2 bytes in total", error.Reason);
    }

    [Fact]
    public void Accepts_a_manifest_of_exactly_the_maximum_size()
    {
        var document = CatalogDocumentReaderTests.Padded(TestDocuments.Manifest, PackageLimits.MaxManifestBytes);

        Assert.Equal("mod-one", UmodManifestReader.Read(document).ModId);
    }

    [Fact]
    public void Rejects_an_oversized_manifest_before_parsing_it()
    {
        var document = CatalogDocumentReaderTests.Padded("not JSON", PackageLimits.MaxManifestBytes + 1);

        var error = Assert.Throws<DocumentValidationException>(() => UmodManifestReader.Read(document));

        Assert.Equal("$", error.Location);
        Assert.Equal($"exceeds the {PackageLimits.MaxManifestBytes}-byte document limit", error.Reason);
    }

    [Fact]
    public void Accepts_one_leading_byte_order_mark()
    {
        byte[] document = [0xEF, 0xBB, 0xBF, .. TestDocuments.Utf8(TestDocuments.Manifest)];

        Assert.Equal("mod-one", UmodManifestReader.Read(document).ModId);
    }

    [Theory]
    [InlineData("{\"schemaVersion\": 1,}", "is not valid JSON (line 1, byte 21)")]
    [InlineData("{\"schemaVersion\": 1 /* comment */}", "is not valid JSON (line 1, byte 21)")]
    [InlineData("{\"schemaVersion\": 1", "is not valid JSON (line 1, byte 20)")]
    public void Reports_invalid_json_with_its_one_based_position(string json, string reason)
    {
        var error = Assert.Throws<DocumentValidationException>(() => UmodManifestReader.Read(TestDocuments.Utf8(json)));

        Assert.Equal("$", error.Location);
        Assert.Equal(reason, error.Reason);
        Assert.IsType<JsonException>(error.InnerException, exactMatch: false);
    }

    [Fact]
    public void Rejects_nesting_beyond_the_maximum_depth_as_invalid_json()
    {
        var depth = PackageLimits.MaxDepth;
        var accepted = "{\"schemaVersion\":1,\"x\":" + new string('[', depth - 1) + new string(']', depth - 1) + "}";
        var rejected = "{\"schemaVersion\":1,\"x\":" + new string('[', depth) + new string(']', depth) + "}";

        var unsupported = Assert.Throws<DocumentValidationException>(() => UmodManifestReader.Read(TestDocuments.Utf8(accepted)));
        var invalid = Assert.Throws<DocumentValidationException>(() => UmodManifestReader.Read(TestDocuments.Utf8(rejected)));

        Assert.Equal(Reasons.Unsupported("x"), unsupported.Reason);
        Assert.StartsWith("is not valid JSON (line 1, byte ", invalid.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Throws_only_validation_errors_for_corrupted_manifests()
    {
        var random = new Random(20260502);
        var original = TestDocuments.Utf8(TestDocuments.Manifest);
        for (var iteration = 0; iteration < 5000; iteration++)
        {
            var document = original.ToArray();
            for (var change = random.Next(1, 4); change > 0; change--)
            {
                document[random.Next(document.Length)] = (byte)random.Next(256);
            }

            try
            {
                UmodManifestReader.Read(document);
            }
            catch (DocumentValidationException)
            {
                // Expected for most corruptions; any other exception type fails the test.
            }
        }
    }
}
