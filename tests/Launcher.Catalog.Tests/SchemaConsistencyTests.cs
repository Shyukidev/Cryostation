using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Launcher.Catalog.Tests;

/// <summary>
/// Checks that the published JSON Schemas and the readers agree: the schema accepts what the
/// reader accepts (and the reader-only rejections), rejects the other reader rejections at the
/// reader's location, accepts the fixtures, and matches the reader's package-path rules exactly.
/// </summary>
public sealed class SchemaConsistencyTests
{
    private const string PackagePathPointer = "#/$defs/packagePath";
    private const string BadManifestPackage = "fixture-bad-manifest-1.0.0.umod";

    private static readonly string[] SharedDefinitionNames =
        ["dependency", "packagePath", "semanticVersion", "sha256", "stableId", "versionConstraint"];

    private static readonly MiniJsonSchema CatalogSchema = MiniJsonSchema.Load(TestFiles.Schema("catalog.schema.json"));
    private static readonly MiniJsonSchema ManifestSchema = MiniJsonSchema.Load(TestFiles.Schema("umod.schema.json"));

    public static TheoryData<string> FixturePackageNames => TestData.Names(
        Directory.EnumerateFiles(TestFiles.PackageDirectory, "*.umod")
            .Select(path => Path.GetFileName(path))
            .Order(StringComparer.Ordinal));

    public static TheoryData<string> SharedDefinitions => TestData.Names(SharedDefinitionNames);

    [Theory]
    [MemberData(nameof(CatalogCases.AcceptNames), MemberType = typeof(CatalogCases))]
    public void CatalogSchemaAcceptsWhatTheReaderAccepts(string name) =>
        AssertValid(CatalogSchema, CatalogCases.All.Accepts[name]());

    [Theory]
    [MemberData(nameof(CatalogCases.ReaderOnlyNames), MemberType = typeof(CatalogCases))]
    public void CatalogSchemaAcceptsReaderOnlyRejections(string name) =>
        AssertValid(CatalogSchema, CatalogCases.All.Rejects[name].Build());

    [Theory]
    [MemberData(nameof(CatalogCases.SchemaRejectNames), MemberType = typeof(CatalogCases))]
    public void CatalogSchemaRejectsAtTheReaderLocation(string name) =>
        AssertRejectedAt(CatalogSchema, CatalogCases.All.Rejects[name]);

    [Theory]
    [MemberData(nameof(CatalogCases.SchemaRejectWithOtherDefectsNames), MemberType = typeof(CatalogCases))]
    public void CatalogSchemaReportsTheReaderDefectAndTheOthers(string name) =>
        AssertRejectedAmongOthers(CatalogSchema, CatalogCases.All.Rejects[name]);

    [Theory]
    [MemberData(nameof(ManifestCases.AcceptNames), MemberType = typeof(ManifestCases))]
    public void ManifestSchemaAcceptsWhatTheReaderAccepts(string name) =>
        AssertValid(ManifestSchema, ManifestCases.All.Accepts[name]());

    [Theory]
    [MemberData(nameof(ManifestCases.ReaderOnlyNames), MemberType = typeof(ManifestCases))]
    public void ManifestSchemaAcceptsReaderOnlyRejections(string name) =>
        AssertValid(ManifestSchema, ManifestCases.All.Rejects[name].Build());

    [Theory]
    [MemberData(nameof(ManifestCases.SchemaRejectNames), MemberType = typeof(ManifestCases))]
    public void ManifestSchemaRejectsAtTheReaderLocation(string name) =>
        AssertRejectedAt(ManifestSchema, ManifestCases.All.Rejects[name]);

    [Theory]
    [MemberData(nameof(ManifestCases.SchemaRejectWithOtherDefectsNames), MemberType = typeof(ManifestCases))]
    public void ManifestSchemaReportsTheReaderDefectAndTheOthers(string name) =>
        AssertRejectedAmongOthers(ManifestSchema, ManifestCases.All.Rejects[name]);

    [Fact]
    public void FixtureCatalogMatchesTheSchema() =>
        AssertValid(CatalogSchema, File.ReadAllBytes(TestFiles.FixtureCatalog));

    [Theory]
    [MemberData(nameof(FixturePackageNames))]
    public void FixtureManifestsMatchTheSchemaExceptTheDeliberatelyBadOne(string fileName)
    {
        using var archive = ZipFile.OpenRead(TestFiles.FixturePackage(fileName));
        var entry = archive.GetEntry("umod.json");
        Assert.NotNull(entry);
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);

        var errors = ManifestSchema.Validate(buffer.ToArray());
        if (fileName == BadManifestPackage)
        {
            Assert.Contains(errors, error => error.Path == "$.files[0].destination");
        }
        else
        {
            Assert.True(errors.Count == 0, Describe(errors));
        }
    }

    [Theory]
    [MemberData(nameof(PackagePathCorpus.ValidPaths), MemberType = typeof(PackagePathCorpus))]
    public void PackagePathSchemaAcceptsTheValidCorpus(string path) =>
        Assert.True(PackagePathSchemaAccepts(path), $"The schema rejects '{path}', which the reader accepts.");

    [Theory]
    [MemberData(nameof(PackagePathCorpus.InvalidPaths), MemberType = typeof(PackagePathCorpus))]
    public void PackagePathSchemaRejectsTheInvalidCorpus(string path, string reason) =>
        Assert.False(PackagePathSchemaAccepts(path), $"The schema accepts '{path}', which the reader rejects: {reason}");

    [Fact]
    public void PackagePathSchemaAgreesWithTheReaderOnGeneratedPaths()
    {
        var disagreements = new List<string>();
        var accepted = 0;
        foreach (var path in PackagePathCorpus.Generated(20_000, seed: 20_261_101))
        {
            var reader = PackagePath.IsValid(path);
            accepted += reader ? 1 : 0;
            if (reader != PackagePathSchemaAccepts(path) && disagreements.Count < 10)
            {
                disagreements.Add($"'{path}': the reader {(reader ? "accepts" : "rejects")} it and the schema does not");
            }
        }

        Assert.True(disagreements.Count == 0, string.Join(Environment.NewLine, disagreements));
        Assert.InRange(accepted, 1, 19_999);
    }

    [Fact]
    public void PackagePathSchemaAgreesWithTheReaderOnEveryBmpCharacter()
    {
        var disagreements = new List<string>();
        for (var c = 0; c <= 0xFFFF; c++)
        {
            if (char.IsSurrogate((char)c))
            {
                continue;
            }

            var path = $"a{(char)c}b";
            var reader = PackagePath.IsValid(path);
            if (reader != PackagePathSchemaAccepts(path))
            {
                disagreements.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"U+{c:X4}: the reader {(reader ? "accepts" : "rejects")} it and the schema does not"));
            }
        }

        Assert.True(disagreements.Count == 0, string.Join(Environment.NewLine, disagreements.Take(20)));
    }

    [Fact]
    public void SharedDefinitionListIsComplete()
    {
        var catalog = DefinitionNames("catalog.schema.json");
        var manifest = DefinitionNames("umod.schema.json");
        Assert.Equal(SharedDefinitionNames, catalog.Intersect(manifest, StringComparer.Ordinal).Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(SharedDefinitions))]
    public void SharedDefinitionsAreIdenticalInBothSchemas(string name)
    {
        using var catalog = JsonDocument.Parse(File.ReadAllBytes(TestFiles.Schema("catalog.schema.json")));
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(TestFiles.Schema("umod.schema.json")));
        Assert.True(JsonElement.DeepEquals(
            catalog.RootElement.GetProperty("$defs").GetProperty(name),
            manifest.RootElement.GetProperty("$defs").GetProperty(name)));
    }

    internal static void AssertValid(MiniJsonSchema schema, byte[] document)
    {
        var errors = schema.Validate(document);
        Assert.True(errors.Count == 0, Describe(errors));
    }

    /// <summary>Requires schema errors, all at, inside, or enclosing the reader's error location.</summary>
    internal static void AssertRejectedAt(MiniJsonSchema schema, RejectCase rejectCase)
    {
        var errors = schema.Validate(rejectCase.Build());
        Assert.True(errors.Count > 0, $"The schema accepts a document that the reader rejects at {rejectCase.Location}: {rejectCase.Reason}");
        var unrelated = errors.Where(error => !Related(error.Path, rejectCase.Location)).ToList();
        Assert.True(
            unrelated.Count == 0,
            $"The reader rejects {rejectCase.Location} ({rejectCase.Reason}), but the schema also reports: {Describe(unrelated)}");
    }

    private static bool Related(string left, string right) => Encloses(left, right) || Encloses(right, left);

    /// <summary>Requires a schema error related to the reader's location and another for the defects the reader never reaches.</summary>
    internal static void AssertRejectedAmongOthers(MiniJsonSchema schema, RejectCase rejectCase)
    {
        var errors = schema.Validate(rejectCase.Build());
        Assert.True(
            errors.Any(error => Related(error.Path, rejectCase.Location)),
            $"The schema does not report the reader's defect at {rejectCase.Location} ({rejectCase.Reason}): {Describe(errors)}");
        Assert.True(
            errors.Any(error => !Related(error.Path, rejectCase.Location)),
            $"The schema reports no other defect, so the case should use {nameof(SchemaVerdict.Rejects)}: {Describe(errors)}");
    }

    private static bool Encloses(string outer, string inner) =>
        string.Equals(outer, inner, StringComparison.Ordinal) ||
        (inner.StartsWith(outer, StringComparison.Ordinal) && inner[outer.Length] is '.' or '[');

    private static bool PackagePathSchemaAccepts(string path) =>
        ManifestSchema.Validate(JsonString(path), PackagePathPointer).Count == 0;

    /// <summary>Encodes a JSON string literal with every non-printable-ASCII UTF-16 unit escaped.</summary>
    private static byte[] JsonString(string value)
    {
        var builder = new StringBuilder("\"");
        foreach (var c in value)
        {
            if (c is >= ' ' and <= '~' and not '"' and not '\\')
            {
                builder.Append(c);
            }
            else
            {
                builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
            }
        }

        return Encoding.UTF8.GetBytes(builder.Append('"').ToString());
    }

    private static List<string> DefinitionNames(string schemaFile)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(TestFiles.Schema(schemaFile)));
        return [.. document.RootElement.GetProperty("$defs").EnumerateObject().Select(definition => definition.Name)];
    }

    private static string Describe(IEnumerable<SchemaError> errors) => string.Join("; ", errors);
}
