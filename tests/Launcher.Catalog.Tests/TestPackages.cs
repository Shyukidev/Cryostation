using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Launcher.Catalog.Tests;

/// <summary>Valid UMOD packages for inspector tests, built in memory with exact manifests.</summary>
internal static class TestPackages
{
    public const string ModId = "sample-mod";
    public const string Version = "1.2.3";

    public static byte[] Content(int length, int seed = 1)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    /// <summary>A compressed binary, a stored text file, and an empty file.</summary>
    public static ZipItem[] Payload() =>
    [
        new("payload/Sample.dll", Content(300)),
        new("payload/readme.txt", Encoding.ASCII.GetBytes("Sample readme.\n")) { Method = ZipBuilder.Stored },
        new("payload/empty.cfg", [])
    ];

    public static JsonObject ManifestFor(IEnumerable<ZipItem> files) => new()
    {
        ["schemaVersion"] = 1,
        ["modId"] = ModId,
        ["version"] = Version,
        ["installer"] = new JsonObject { ["type"] = "bepinex-plugin" },
        ["games"] = new JsonArray(new JsonObject { ["gameId"] = "inscryption", ["versionConstraint"] = "*" }),
        ["dependencies"] = new JsonArray(),
        ["files"] = new JsonArray(files.Select(Declaration).ToArray())
    };

    public static JsonObject Declaration(ZipItem item) => new()
    {
        ["source"] = item.Name,
        ["destination"] = "SampleMod/" + item.Name,
        ["sizeBytes"] = item.Data.Length,
        ["sha256"] = Sha256(item.Data)
    };

    public static ZipItem Manifest(JsonObject manifest, ushort method = ZipBuilder.Deflate) =>
        new(PackageLimits.ManifestName, Encoding.UTF8.GetBytes(manifest.ToJsonString())) { Method = method };

    /// <summary>Builds the manifest first, then the declared payload, then any undeclared entries.</summary>
    public static byte[] Build(
        IReadOnlyList<ZipItem>? payload = null,
        Action<JsonObject>? editManifest = null,
        IEnumerable<ZipItem>? undeclared = null,
        ushort manifestMethod = ZipBuilder.Deflate,
        byte[]? archiveComment = null)
    {
        payload ??= Payload();
        var manifest = ManifestFor(payload);
        editManifest?.Invoke(manifest);
        return ZipBuilder.Build([Manifest(manifest, manifestMethod), .. payload, .. undeclared ?? []], archiveComment);
    }

    public static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    /// <summary>The uncompressed entry sizes that <see cref="Build"/> writes, manifest first.</summary>
    public static long[] EntrySizes(IReadOnlyList<ZipItem> payload) =>
        [Manifest(ManifestFor(payload)).Data.Length, .. payload.Select(item => (long)item.Data.Length)];
}

/// <summary>The inspector's exact messages.</summary>
internal static class PackageErrors
{
    public const string NotZip = "The package is not a valid ZIP archive.";
    public const string NotSupportedZip = "The package is not a valid or supported ZIP archive.";
    public const string Zip64 = "ZIP64 packages are not supported.";
    public const string MultiVolume = "Multi-volume ZIP packages are not supported.";
    public const string Malformed = "The package's ZIP directory is malformed.";
    public const string DirectoryEntry = "The package contains a directory entry; UMOD v1 lists files only.";
    public const string SpecialEntry = "The package contains a link, directory, or other special entry.";
    public const string Encrypted = "The package contains an encrypted entry.";
    public const string UnsafeName = "The package contains an unsafe or unsupported entry name.";
    public const string Duplicate = "The package contains duplicate entry names or names that differ only by case.";
    public const string NoManifest = "The package has no umod.json manifest at its root.";
    public const string ManifestLarger = "The package manifest is larger than its declared size.";
    public const string ManifestShorter = "The package manifest is shorter than its declared size.";
    public const string InvalidManifestPrefix = "The package manifest is invalid: ";
    public const string Mismatch = "The package manifest's mod ID or version does not match the catalog release.";
    public const string Missing = "A file that the manifest declares is missing from the package.";
    public const string Undeclared = "The package contains a file that its manifest does not declare.";
    public const string SizeDiffers = "A package file's size differs from its manifest declaration.";
    public const string FileLarger = "A package file is larger than its declared size.";
    public const string FileShorter = "A package file is shorter than its declared size.";
    public const string HashDiffers = "A package file's SHA-256 differs from its manifest declaration.";

    public static string PackageTooLarge(long max) => $"The package exceeds the {max}-byte limit.";

    public static string TooManyEntries(int max) => $"The package contains more than {max} entries.";

    public static string EntryTooLarge(long max) => $"A package entry exceeds the {max}-byte limit.";

    public static string RatioTooHigh(int ratio) => $"A package entry exceeds the {ratio}:1 compression ratio limit.";

    public static string TotalTooLarge(long max) => $"The package's uncompressed size exceeds the {max}-byte limit.";

    public static string ManifestTooLarge(int max) => $"The package manifest exceeds the {max}-byte limit.";

    public static string InvalidManifest(string location, string reason) => $"{InvalidManifestPrefix}{location} {reason}.";
}
