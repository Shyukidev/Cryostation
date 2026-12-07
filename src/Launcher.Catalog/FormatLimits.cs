namespace Launcher.Catalog;

/// <summary>Engineering limits for catalog v1 documents (see ADR 0005).</summary>
public static class CatalogLimits
{
    public const int SchemaVersion = 1;
    public const int MaxDocumentBytes = 4 * 1024 * 1024;
    public const int MaxDepth = 16;
    public const long MaxRevision = 9_007_199_254_740_991;
    public const int MaxGames = 64;
    public const int MaxMods = 1000;
    public const int MaxReleasesPerMod = 200;
    public const int MaxPlatforms = 3;
    public const int MaxDetectionMethods = 8;
    public const int MaxLaunchArguments = 32;
    public const int MaxLaunchArgumentLength = 256;
    public const int MaxSupportedGamesPerMod = MaxGames;
    public const int MaxCompatibilityEntries = MaxGames;
    public const int MaxDependencies = 64;
    public const int MaxRequiredGames = 8;
    public const int MaxDisplayNameLength = 80;
    public const int MaxPublisherLength = 80;
    public const int MaxDescriptionLength = 2000;
    public const int MaxChangelogLength = 10_000;
    public const int MaxUrlLength = 2048;

    public static IReadOnlyList<string> Platforms { get; } = ["windows", "linux", "macos"];
    public static IReadOnlyList<string> DetectionTypes { get; } = ["manual", "steam"];
    public static IReadOnlyList<string> LaunchModes { get; } = ["direct", "steam"];
    public static IReadOnlyList<string> CompatibilityStatuses { get; } = ["unknown", "verified", "incompatible"];
    public static IReadOnlyList<string> DependencyDistributions { get; } = ["bundled", "separate"];
}

/// <summary>
/// Limits for the development-only installed-state preview document (<c>--dev-installed-state</c>).
/// It is not a published contract and carries no authority.
/// </summary>
public static class InstalledStateLimits
{
    public const int SchemaVersion = 1;
    public const int MaxDocumentBytes = 64 * 1024;
    public const int MaxDepth = 8;
    public const int MaxMods = 256;
}

/// <summary>Engineering limits for UMOD v1 and v2 packages and manifests (see ADR 0005 and ADR 0015).</summary>
public static class PackageLimits
{
    /// <summary>The oldest supported manifest version, UMOD v1.</summary>
    public const int SchemaVersion = 1;

    /// <summary>The newest supported manifest version. v2 adds only the per-file <c>root</c> (ADR 0015).</summary>
    public const int MaxSchemaVersion = 2;

    /// <summary>The first manifest version whose files may name a <c>root</c>.</summary>
    public const int FileRootSchemaVersion = 2;

    /// <summary>At most this many files of one package may use the <c>patchers</c> root (ADR 0015, section 2).</summary>
    public const int MaxPatcherFiles = 16;

    public const string ManifestName = "umod.json";
    public const long MaxPackageBytes = 256L * 1024 * 1024;
    public const int MaxEntries = 2048;
    public const long MaxEntryBytes = 256L * 1024 * 1024;
    public const long MaxTotalUncompressedBytes = 1024L * 1024 * 1024;
    public const int MaxCompressionRatio = 100;
    public const long CompressionRatioThresholdBytes = 1024 * 1024;
    public const int MaxManifestBytes = 1024 * 1024;
    public const int MaxDepth = 16;
    public const int MaxGames = 64;
    public const int MaxDependencies = 64;
    public const int MaxRequirements = 32;
    public const int MaxRequiredGames = 8;

    public static IReadOnlyList<string> InstallerTypes { get; } = ["bepinex-plugin", "file-overlay"];
    public static IReadOnlyList<string> ReservedInstallerTypes { get; } = ["patcher"];
    public static IReadOnlyList<string> FileOverlayRoots { get; } = ["game-root", "managed-profile"];

    /// <summary>The <c>root</c> values of a v2 file entry; <c>plugins</c> is the default when it is absent.</summary>
    public static IReadOnlyList<string> FileRoots { get; } = ["plugins", "patchers"];
}
