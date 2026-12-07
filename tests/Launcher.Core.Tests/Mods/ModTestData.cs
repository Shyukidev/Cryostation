using Launcher.Core.Catalog;
using Launcher.Core.Mods;

namespace Launcher.Core.Tests.Mods;

internal static class ModTestData
{
    public static SemanticVersion V(string text) => SemanticVersion.Parse(text);

    public static ModDependency Dep(
        string modId,
        string constraint = "*",
        DependencyDistribution distribution = DependencyDistribution.Separate) =>
        new(modId, VersionConstraint.Parse(constraint), distribution);

    public static GameCompatibility Compat(string gameId, CompatibilityStatus status, string constraint = "*") =>
        new(gameId, status, VersionConstraint.Parse(constraint));

    public static ModRelease Release(
        string version,
        ModDependency[]? dependencies = null,
        GameCompatibility[]? compatibility = null,
        string[]? requiredGameIds = null) =>
        new(
            V(version),
            new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero),
            new Uri($"https://example.org/mod-{version}.umod"),
            new string('a', 64),
            1024,
            string.Empty,
            compatibility ?? [],
            dependencies ?? [],
            requiredGameIds);

    /// <summary>A mod whose latest version is the highest listed release unless one is given.</summary>
    public static CatalogMod Mod(string id, string[] games, ModRelease[] releases, string? latest = null) =>
        new(
            id,
            id,
            "Description",
            "Owner",
            games,
            latest is not null
                ? V(latest)
                : releases.Length == 0 ? null : releases.Select(release => release.Version).Max(),
            releases);

    public static CatalogSnapshot CatalogOf(params CatalogMod[] mods) =>
        new(1, 1, new DateTimeOffset(2026, 10, 2, 0, 0, 0, TimeSpan.Zero), [], mods);

    public static InstalledModInfo Installed(string gameId, string modId, string version) =>
        new(gameId, modId, V(version));
}

internal sealed class FakeRequiredGameDetector : IRequiredGameDetector
{
    private readonly Dictionary<string, RequiredGameState> _states;

    public FakeRequiredGameDetector(params (string GameId, RequiredGameState State)[] states) =>
        _states = states.ToDictionary(entry => entry.GameId, entry => entry.State, StringComparer.Ordinal);

    public List<string> Checked { get; } = [];

    public RequiredGameStatus Check(string gameId)
    {
        Checked.Add(gameId);
        return new RequiredGameStatus(
            gameId,
            gameId.ToUpperInvariant(),
            _states.TryGetValue(gameId, out var state) ? state : RequiredGameState.Unverifiable);
    }
}
