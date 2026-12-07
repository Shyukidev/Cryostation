namespace Launcher.Core.Catalog;

// Instances produced by the catalog reader are fully validated. These records are
// display and download metadata only: they never authorize installation or launching.

public enum CatalogPlatform
{
    Windows,
    Linux,
    MacOS
}

public enum GameDetectionKind
{
    Manual,
    Steam
}

public sealed record GameDetectionMethod(GameDetectionKind Kind, uint? SteamAppId);

public enum GameLaunchMode
{
    Direct,
    Steam
}

/// <summary>
/// Advisory launch hint. A direct executable is a package-style relative path that a
/// later phase must validate against a user-confirmed installation; arguments are
/// discrete values, never a shell command.
/// </summary>
public sealed record GameLaunchConfiguration(
    GameLaunchMode Mode,
    string? Executable,
    uint? SteamAppId,
    IReadOnlyList<string> Arguments);

public sealed record CatalogGame(
    string Id,
    string DisplayName,
    IReadOnlyList<CatalogPlatform> SupportedPlatforms,
    IReadOnlyList<GameDetectionMethod> DetectionMethods,
    GameLaunchConfiguration? Launch);

public enum CompatibilityStatus
{
    Unknown,
    Verified,
    Incompatible
}

public sealed record GameCompatibility(
    string GameId,
    CompatibilityStatus Status,
    VersionConstraint GameVersionConstraint);

public enum DependencyDistribution
{
    Bundled,
    Separate
}

public sealed record ModDependency(
    string ModId,
    VersionConstraint VersionConstraint,
    DependencyDistribution Distribution);

public sealed record ModRelease(
    SemanticVersion Version,
    DateTimeOffset PublishedAt,
    Uri PackageUri,
    string PackageSha256,
    long PackageSizeBytes,
    string Changelog,
    IReadOnlyList<GameCompatibility> Compatibility,
    IReadOnlyList<ModDependency> Dependencies,
    IReadOnlyList<string>? RequiredGameIds = null)
{
    /// <summary>
    /// Games that must all be installed on this PC before the launcher offers to download or
    /// install this release (a mod that reuses another game's assets, for example). IDs need not
    /// be games in the catalog: the launcher resolves each one itself, and an ID it cannot detect
    /// is reported as unverifiable, which blocks the action like a missing game. This is a
    /// convenience check, not copy protection.
    /// </summary>
    public IReadOnlyList<string> RequiredGameIds { get; } = RequiredGameIds ?? [];

    /// <summary>The declared status for a game; a game that is not listed is unknown.</summary>
    public CompatibilityStatus CompatibilityFor(string gameId) =>
        Compatibility.FirstOrDefault(entry => entry.GameId == gameId)?.Status ?? CompatibilityStatus.Unknown;
}

public sealed record CatalogMod(
    string Id,
    string DisplayName,
    string Description,
    string Publisher,
    IReadOnlyList<string> SupportedGameIds,
    SemanticVersion? LatestVersion,
    IReadOnlyList<ModRelease> Releases)
{
    /// <summary>The release that <see cref="LatestVersion"/> identifies, if any.</summary>
    public ModRelease? LatestRelease =>
        LatestVersion is null ? null : Releases.FirstOrDefault(release => release.Version == LatestVersion);
}

public sealed record CatalogSnapshot(
    int SchemaVersion,
    long Revision,
    DateTimeOffset PublishedAt,
    IReadOnlyList<CatalogGame> Games,
    IReadOnlyList<CatalogMod> Mods);
