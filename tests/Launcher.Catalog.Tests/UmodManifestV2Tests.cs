using System.Text.Json;
using System.Text.Json.Nodes;
using static Launcher.Catalog.Tests.JsonEdits;

namespace Launcher.Catalog.Tests;

/// <summary>
/// UMOD v2 (ADR 0015, phase 1): the reader, the inspector and <c>catalog/umod.v2.schema.json</c>
/// agree on the per-file <c>root</c>, and v1 is read exactly as before.
/// </summary>
public sealed class UmodManifestV2Tests
{
    private static readonly MiniJsonSchema V2Schema = MiniJsonSchema.Load(TestFiles.Schema("umod.v2.schema.json"));

    [Theory]
    [MemberData(nameof(ManifestV2Cases.RejectNames), MemberType = typeof(ManifestV2Cases))]
    public void Rejects_each_invalid_v2_manifest_with_its_exact_location_and_reason(string name)
    {
        var expected = ManifestV2Cases.All.Rejects[name];

        var error = Assert.Throws<DocumentValidationException>(() => UmodManifestReader.Read(expected.Build()));

        Assert.Equal(expected.Location, error.Location);
        Assert.Equal(expected.Reason, error.Reason);
    }

    [Theory]
    [MemberData(nameof(ManifestV2Cases.AcceptNames), MemberType = typeof(ManifestV2Cases))]
    public void Accepts_each_valid_v2_manifest(string name)
    {
        var manifest = UmodManifestReader.Read(ManifestV2Cases.All.Accepts[name]());

        Assert.Equal(2, manifest.SchemaVersion);
    }

    [Theory]
    [MemberData(nameof(ManifestV2Cases.AcceptNames), MemberType = typeof(ManifestV2Cases))]
    public void V2_schema_accepts_what_the_reader_accepts(string name) =>
        SchemaConsistencyTests.AssertValid(V2Schema, ManifestV2Cases.All.Accepts[name]());

    [Theory]
    [MemberData(nameof(ManifestV2Cases.ReaderOnlyNames), MemberType = typeof(ManifestV2Cases))]
    public void V2_schema_accepts_reader_only_rejections(string name) =>
        SchemaConsistencyTests.AssertValid(V2Schema, ManifestV2Cases.All.Rejects[name].Build());

    [Theory]
    [MemberData(nameof(ManifestV2Cases.SchemaRejectNames), MemberType = typeof(ManifestV2Cases))]
    public void V2_schema_rejects_at_the_reader_location(string name) =>
        SchemaConsistencyTests.AssertRejectedAt(V2Schema, ManifestV2Cases.All.Rejects[name]);

    [Theory]
    [MemberData(nameof(ManifestV2Cases.SchemaRejectWithOtherDefectsNames), MemberType = typeof(ManifestV2Cases))]
    public void V2_schema_reports_the_reader_defect_and_the_others(string name) =>
        SchemaConsistencyTests.AssertRejectedAmongOthers(V2Schema, ManifestV2Cases.All.Rejects[name]);

    [Fact]
    public void Reads_the_root_of_every_file()
    {
        var manifest = UmodManifestReader.Read(TestDocuments.Utf8(ManifestV2Cases.Base));

        Assert.Equal(2, manifest.SchemaVersion);
        Assert.Equal(
            [
                new UmodFile("payload/ModOne.dll", "ModOne/ModOne.dll", 3, TestDocuments.HashA, UmodFileRoot.Plugins),
                new UmodFile("payload/readme.txt", "ModOne/readme.txt", 0, TestDocuments.EmptySha256, UmodFileRoot.Plugins),
                new UmodFile("patchers/ModOne.Preloader.dll", "mod-one/ModOne.Preloader.dll", 3, TestDocuments.HashB, UmodFileRoot.Patchers)
            ],
            manifest.Files);
    }

    [Fact]
    public void A_v1_manifest_still_rejects_root_and_reads_every_file_as_plugins()
    {
        var v1 = UmodManifestReader.Read(TestDocuments.Utf8(TestDocuments.Manifest));
        Assert.Equal(1, v1.SchemaVersion);
        Assert.All(v1.Files, file => Assert.Equal(UmodFileRoot.Plugins, file.Root));

        foreach (var root in new[] { "plugins", "patchers" })
        {
            var error = Assert.Throws<DocumentValidationException>(
                () => UmodManifestReader.Read(TestDocuments.Build(TestDocuments.Manifest, Set("files.0.root", root))));
            Assert.Equal("$.files[0]", error.Location);
            Assert.Equal(Reasons.Unsupported("root"), error.Reason);
        }
    }

    [Fact]
    public void The_v1_schema_still_rejects_version_2_and_root()
    {
        var v1Schema = MiniJsonSchema.Load(TestFiles.Schema("umod.schema.json"));

        Assert.Contains(v1Schema.Validate(TestDocuments.Utf8(ManifestV2Cases.Base)), error => error.Path == "$.schemaVersion");
        Assert.Contains(
            v1Schema.Validate(TestDocuments.Build(TestDocuments.Manifest, Set("files.0.root", "plugins"))),
            error => error.Path == "$.files[0].root");
    }

    /// <summary>
    /// The v2 schema is the v1 schema plus <c>root</c>: every other definition and root property is
    /// identical (descriptions aside), so the two files cannot drift apart unnoticed.
    /// </summary>
    [Fact]
    public void The_v2_schema_differs_from_v1_only_by_the_version_and_the_file_root()
    {
        using var v1 = JsonDocument.Parse(File.ReadAllBytes(TestFiles.Schema("umod.schema.json")));
        using var v2 = JsonDocument.Parse(File.ReadAllBytes(TestFiles.Schema("umod.v2.schema.json")));
        var v1Node = WithoutDescriptions(JsonNode.Parse(v1.RootElement.GetRawText())!).AsObject();
        var v2Node = WithoutDescriptions(JsonNode.Parse(v2.RootElement.GetRawText())!).AsObject();

        Assert.Equal(1, v1Node["properties"]!["schemaVersion"]!["const"]!.GetValue<int>());
        Assert.Equal(2, v2Node["properties"]!["schemaVersion"]!["const"]!.GetValue<int>());
        var v2File = v2Node["$defs"]!["file"]!.AsObject();
        Assert.Equal(["plugins", "patchers"], v2File["properties"]!["root"]!["enum"]!.AsArray().Select(item => item!.GetValue<string>()));
        Assert.Equal(2, v2File["oneOf"]!.AsArray().Count);

        foreach (var node in new[] { v1Node, v2Node })
        {
            node.Remove("title");
            node["properties"]!.AsObject().Remove("schemaVersion");
            var file = node["$defs"]!["file"]!.AsObject();
            file["properties"]!.AsObject().Remove("root");
            file.Remove("oneOf");
        }

        Assert.True(JsonNode.DeepEquals(v1Node, v2Node), "The v2 schema differs from v1 beyond the version and the file root.");
    }

    [Fact]
    public void The_inspector_returns_the_roots_of_a_v2_package()
    {
        var plugin = new ZipItem("payload/Sample.dll", TestPackages.Content(64));
        var patcher = new ZipItem("patchers/Sample.Preloader.dll", TestPackages.Content(32, seed: 2));
        var package = TestPackages.Build(
            [plugin, patcher],
            manifest =>
            {
                manifest["schemaVersion"] = 2;
                var files = manifest["files"]!.AsArray();
                files[1]!["root"] = "patchers";
                files[1]!["destination"] = TestPackages.ModId + "/Sample.Preloader.dll";
            });

        using var stream = new MemoryStream(package);
        var manifest = new UmodPackageInspector().Inspect(stream, TestPackages.ModId, TestPackages.Version, TestContext.Current.CancellationToken);

        Assert.Equal(2, manifest.SchemaVersion);
        Assert.Equal(
            [
                (UmodFileRoot.Plugins, "SampleMod/payload/Sample.dll"),
                (UmodFileRoot.Patchers, TestPackages.ModId + "/Sample.Preloader.dll")
            ],
            manifest.Files.Select(file => (file.Root, file.Destination)));
    }

    [Fact]
    public void The_inspector_rejects_a_v2_package_whose_patcher_is_outside_its_mod_folder()
    {
        var patcher = new ZipItem("patchers/Sample.Preloader.dll", TestPackages.Content(32));
        var package = TestPackages.Build(
            [patcher],
            manifest =>
            {
                manifest["schemaVersion"] = 2;
                manifest["files"]![0]!["root"] = "patchers";
                manifest["files"]![0]!["destination"] = "other-mod/Sample.Preloader.dll";
            });

        using var stream = new MemoryStream(package);
        var error = Assert.Throws<PackageValidationException>(
            () => new UmodPackageInspector().Inspect(stream, TestPackages.ModId, TestPackages.Version, TestContext.Current.CancellationToken));

        Assert.Equal(PackageErrors.InvalidManifest("$.files[0].destination", ManifestV2Cases.PatcherFolder), error.Message);
    }

    private static JsonNode WithoutDescriptions(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                obj.Remove("description");
                foreach (var child in obj.Select(pair => pair.Value).Where(value => value is not null).ToList())
                {
                    WithoutDescriptions(child!);
                }

                break;
            case JsonArray array:
                foreach (var child in array.Where(value => value is not null))
                {
                    WithoutDescriptions(child!);
                }

                break;
        }

        return node;
    }
}
