using Launcher.Core.Catalog;

namespace Launcher.Core.Mods;

public enum DependencyProblemKind
{
    /// <summary>A separate dependency is neither listed in the catalog nor installed at a satisfying version.</summary>
    MissingFromCatalog,

    /// <summary>The dependency mod does not list the target game as supported.</summary>
    UnsupportedGame,

    /// <summary>No release of the dependency satisfies the constraint and the target game.</summary>
    NoMatchingRelease,

    /// <summary>A dependency that was already selected does not satisfy a later constraint.</summary>
    VersionConflict,

    /// <summary>The dependency leads back to a mod that is already being resolved.</summary>
    Cycle,

    /// <summary>The dependency chain is deeper, or the plan larger, than the resolver's bounds.</summary>
    LimitExceeded
}

/// <param name="Kind">What went wrong.</param>
/// <param name="ModId">The dependency concerned; for a cycle, the mod that closes the loop.</param>
/// <param name="RequiredBy">The mod whose release declares the dependency.</param>
/// <param name="Constraint">The declared constraint, when it is relevant.</param>
/// <param name="Selected">The version already selected, for a conflict.</param>
public sealed record DependencyProblem(
    DependencyProblemKind Kind,
    string ModId,
    string RequiredBy,
    VersionConstraint? Constraint = null,
    SemanticVersion? Selected = null);

public enum DependencyInstallState
{
    /// <summary>Shipped inside the package; nothing separate to install.</summary>
    Bundled,

    NotInstalled,

    /// <summary>The selected version is already installed for the game.</summary>
    Installed,

    /// <summary>A different version is installed, so the dependency would need an update.</summary>
    UpdateRequired
}

/// <param name="Version">The release that would satisfy the dependency; null for a bundled dependency.</param>
/// <param name="InstalledVersion">The version installed for the game, if any.</param>
public sealed record ResolvedDependency(
    string ModId,
    DependencyDistribution Distribution,
    VersionConstraint Constraint,
    SemanticVersion? Version,
    SemanticVersion? InstalledVersion,
    DependencyInstallState State,
    string RequiredBy);

/// <summary>
/// The outcome of resolving a release's dependencies. <see cref="Dependencies"/> lists
/// dependencies before the mods that need them (the order a later installer would follow).
/// </summary>
public sealed record DependencyResolution(
    IReadOnlyList<ResolvedDependency> Dependencies,
    IReadOnlyList<DependencyProblem> Problems)
{
    public static DependencyResolution Empty { get; } = new([], []);

    public bool IsResolved => Problems.Count == 0;
}

/// <summary>
/// Resolves a release's <c>separate</c> dependencies from the catalog. Deterministic and
/// bounded: one version per mod, the installed version when it satisfies the constraint,
/// otherwise the highest satisfying stable release (a prerelease only when no stable release
/// satisfies it) that is not marked incompatible with the game.
/// There is no backtracking, so two mods that need disjoint ranges of the same dependency are
/// reported as a conflict instead of being searched for alternatives. Resolution only plans;
/// it downloads and installs nothing.
/// </summary>
public static class DependencyResolver
{
    public const int MaxDepth = 8;
    public const int MaxDependencies = 32;

    public static DependencyResolution Resolve(
        CatalogSnapshot catalog,
        CatalogMod mod,
        ModRelease release,
        string gameId,
        IReadOnlyList<InstalledModInfo> installed)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(mod);
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(installed);
        var walker = new Walker(catalog, gameId, installed);
        walker.Walk(mod.Id, release, 0);
        return new DependencyResolution(walker.Resolved, walker.Problems);
    }

    private sealed class Walker
    {
        private readonly string _gameId;
        private readonly Dictionary<string, CatalogMod> _mods = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SemanticVersion> _installed = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ResolvedDependency> _selected = new(StringComparer.Ordinal);
        private readonly List<string> _path = [];

        public Walker(CatalogSnapshot catalog, string gameId, IReadOnlyList<InstalledModInfo> installed)
        {
            _gameId = gameId;
            foreach (var catalogMod in catalog.Mods)
            {
                _mods.TryAdd(catalogMod.Id, catalogMod);
            }

            foreach (var entry in installed)
            {
                if (entry.GameId == gameId)
                {
                    _installed.TryAdd(entry.ModId, entry.Version);
                }
            }
        }

        public List<ResolvedDependency> Resolved { get; } = [];

        public List<DependencyProblem> Problems { get; } = [];

        public void Walk(string modId, ModRelease release, int depth)
        {
            _path.Add(modId);
            foreach (var dependency in release.Dependencies)
            {
                if (dependency.Distribution == DependencyDistribution.Bundled)
                {
                    // Listing only the root's bundled dependencies keeps the plan about what the user chose.
                    if (depth == 0)
                    {
                        Resolved.Add(new ResolvedDependency(
                            dependency.ModId, dependency.Distribution, dependency.VersionConstraint, null, null,
                            DependencyInstallState.Bundled, modId));
                    }

                    continue;
                }

                Visit(modId, dependency, depth + 1);
            }

            _path.RemoveAt(_path.Count - 1);
        }

        private void Visit(string requiredBy, ModDependency dependency, int depth)
        {
            var id = dependency.ModId;
            var constraint = dependency.VersionConstraint;
            if (_path.Contains(id))
            {
                Problems.Add(new DependencyProblem(DependencyProblemKind.Cycle, id, requiredBy));
                return;
            }

            if (_selected.TryGetValue(id, out var existing))
            {
                if (existing.Version is not null && !constraint.IsSatisfiedBy(existing.Version))
                {
                    Problems.Add(new DependencyProblem(
                        DependencyProblemKind.VersionConflict, id, requiredBy, constraint, existing.Version));
                }

                return;
            }

            if (depth > MaxDepth || _selected.Count >= MaxDependencies)
            {
                Problems.Add(new DependencyProblem(DependencyProblemKind.LimitExceeded, id, requiredBy, constraint));
                return;
            }

            _installed.TryGetValue(id, out var installedVersion);
            if (!_mods.TryGetValue(id, out var dependencyMod))
            {
                // An installed copy is enough even if the catalog no longer lists the mod.
                if (installedVersion is not null && constraint.IsSatisfiedBy(installedVersion))
                {
                    Accept(requiredBy, dependency, installedVersion, installedVersion, null, depth);
                }
                else
                {
                    Problems.Add(new DependencyProblem(DependencyProblemKind.MissingFromCatalog, id, requiredBy, constraint));
                }

                return;
            }

            if (!dependencyMod.SupportedGameIds.Contains(_gameId))
            {
                Problems.Add(new DependencyProblem(DependencyProblemKind.UnsupportedGame, id, requiredBy, constraint));
                return;
            }

            var installedRelease = installedVersion is null
                ? null
                : dependencyMod.Releases.FirstOrDefault(candidate => candidate.Version == installedVersion);
            if (installedVersion is not null
                && constraint.IsSatisfiedBy(installedVersion)
                && installedRelease?.CompatibilityFor(_gameId) != CompatibilityStatus.Incompatible)
            {
                Accept(requiredBy, dependency, installedVersion, installedVersion, installedRelease, depth);
                return;
            }

            // A prerelease is chosen only when no stable release satisfies the constraint.
            var chosen = dependencyMod.Releases
                .Where(candidate => constraint.IsSatisfiedBy(candidate.Version)
                    && candidate.CompatibilityFor(_gameId) != CompatibilityStatus.Incompatible)
                .OrderBy(candidate => candidate.Version.IsPrerelease)
                .ThenByDescending(candidate => candidate.Version)
                .FirstOrDefault();
            if (chosen is null)
            {
                Problems.Add(new DependencyProblem(DependencyProblemKind.NoMatchingRelease, id, requiredBy, constraint));
                return;
            }

            Accept(requiredBy, dependency, chosen.Version, installedVersion, chosen, depth);
        }

        private void Accept(
            string requiredBy,
            ModDependency dependency,
            SemanticVersion version,
            SemanticVersion? installedVersion,
            ModRelease? release,
            int depth)
        {
            var state = installedVersion is null
                ? DependencyInstallState.NotInstalled
                : installedVersion == version ? DependencyInstallState.Installed : DependencyInstallState.UpdateRequired;
            var resolved = new ResolvedDependency(
                dependency.ModId, dependency.Distribution, dependency.VersionConstraint, version, installedVersion, state, requiredBy);

            // Selected before walking its own dependencies so a loop back to it is seen as a cycle.
            _selected[dependency.ModId] = resolved;
            if (release is not null)
            {
                Walk(dependency.ModId, release, depth);
            }

            Resolved.Add(resolved);
        }
    }
}
