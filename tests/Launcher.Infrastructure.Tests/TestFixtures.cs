using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Launcher.Catalog;
using Launcher.Core.Catalog;
using Launcher.Core.Downloads;

namespace Launcher.Infrastructure.Tests;

/// <summary>The development fixture catalog, copied into the test output.</summary>
internal static class TestFixtures
{
    public static string FixtureDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "fixtures", "development");

    public static string CatalogPath { get; } = Path.Combine(FixtureDirectory, "catalog.json");

    public static CatalogSnapshot Catalog { get; } = CatalogDocumentReader.Read(File.ReadAllBytes(CatalogPath));

    public static byte[] CatalogBytes() => File.ReadAllBytes(CatalogPath);

    public static long Revision(byte[] document) => CatalogDocumentReader.Read(document).Revision;

    public static ModRelease Release(string modId, string version) =>
        Catalog.Mods.Single(mod => mod.Id == modId).Releases.Single(release => release.Version.ToString() == version);

    public static PackageDownloadRequest Request(string modId, string version) =>
        PackageDownloadRequest.FromRelease(modId, Release(modId, version));

    public static string PackageFile(PackageDownloadRequest request) =>
        Path.Combine(
            FixtureDirectory,
            request.PackageUri.AbsolutePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

    public static byte[] WithRevision(byte[] document, long revision)
    {
        var catalog = JsonNode.Parse(document) as JsonObject
            ?? throw new InvalidOperationException("The fixture catalog root must be an object.");
        catalog["revision"] = revision;
        return Encoding.UTF8.GetBytes(catalog.ToJsonString());
    }

    /// <summary>Changes the content without changing the revision.</summary>
    public static byte[] WithLaterPublishedAt(byte[] document)
    {
        var catalog = JsonNode.Parse(document) as JsonObject
            ?? throw new InvalidOperationException("The fixture catalog root must be an object.");
        var publishedAt = catalog["publishedAt"]?.GetValue<string>()
            ?? throw new InvalidOperationException("The fixture catalog has no publishedAt value.");
        catalog["publishedAt"] = DateTimeOffset.Parse(publishedAt, CultureInfo.InvariantCulture)
            .AddDays(1)
            .ToUniversalTime()
            .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        return Encoding.UTF8.GetBytes(catalog.ToJsonString());
    }

    public static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
}
