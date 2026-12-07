using Launcher.Core.Catalog;
using Launcher.Core.Mods;
using static Launcher.Core.Tests.Mods.ModTestData;

namespace Launcher.Core.Tests.Mods;

public sealed class DependencyResolverTests
{
    private static readonly string[] Skul = ["skul"];
    private static readonly string[] Inscryption = ["inscryption"];
    private static readonly string[] BothGames = ["skul", "inscryption"];

    private static DependencyResolution Resolve(
        CatalogMod root,
        CatalogSnapshot catalog,
        string gameId = "skul",
        params InstalledModInfo[] installed) =>
        DependencyResolver.Resolve(catalog, root, root.LatestRelease!, gameId, installed);

    [Fact]
    public void ResolvesAReleaseWithoutDependenciesToNothing()
    {
        var root = Mod("root", Skul, [Release("1.0.0")]);

        var result = Resolve(root, CatalogOf(root));

        Assert.True(result.IsResolved);
        Assert.Empty(result.Dependencies);
    }

    [Fact]
    public void ListsBundledDependenciesWithoutLookingThemUpInTheCatalog()
    {
        var root = Mod("root", Skul, [Release("1.0.0", dependencies: [Dep("shipped", ">=1.0.0", DependencyDistribution.Bundled)])]);

        var result = Resolve(root, CatalogOf(root));

        Assert.True(result.IsResolved);
        var bundled = Assert.Single(result.Dependencies);
        Assert.Equal("shipped", bundled.ModId);
        Assert.Equal(DependencyInstallState.Bundled, bundled.State);
        Assert.Null(bundled.Version);
        Assert.Equal("root", bundled.RequiredBy);
    }

    [Fact]
    public void SelectsTheHighestSatisfyingStableReleaseNotMarkedIncompatible()
    {
        var library = Mod(
            "library",
            Skul,
            [
                Release("1.0.0"),
                Release("1.4.0"),
                Release("1.5.0", compatibility: [Compat("skul", CompatibilityStatus.Incompatible)]),
                Release("2.0.0")
            ]);
        var root = Mod("root", Skul, [Release("1.0.0", dependencies: [Dep("library", ">=1.0.0 <2.0.0")])]);

        var result = Resolve(root, CatalogOf(root, library));

        Assert.True(result.IsResolved);
        var dependency = Assert.Single(result.Dependencies);
        Assert.Equal(V("1.4.0"), dependency.Version);
        Assert.Equal(DependencyInstallState.NotInstalled, dependency.State);
        Assert.Equal(DependencyDistribution.Separate, dependency.Distribution);
    }

    [Fact]
    public void PrefersAStableReleaseOverAHigherPrereleaseAndUsesAPrereleaseOnlyAsALastResort()
    {
        var library = Mod("library", Skul, [Release("1.0.0"), Release("2.0.0-beta.1")]);
        var root = Mod("root", Skul, [Release("1.0.0", dependencies: [Dep("library", ">=1.0.0")])]);
        var prereleaseOnly = Mod("only-beta", Skul, [Release("2.0.0-beta.1")]);
        var needsBeta = Mod("needs-beta", Skul, [Release("1.0.0", dependencies: [Dep("only-beta", ">=1.0.0")])]);

        var stable = Resolve(root, CatalogOf(root, library));
        var fallback = Resolve(needsBeta, CatalogOf(needsBeta, prereleaseOnly));

        Assert.Equal(V("1.0.0"), Assert.Single(stable.Dependencies).Version);
        Assert.Equal(V("2.0.0-beta.1"), Assert.Single(fallback.Dependencies).Version);
    }

    [Fact]
    public void KeepsAnInstalledVersionThatSatisfiesTheConstraint()
    {
        var library = Mod("library", Skul, [Release("1.0.0"), Release("1.4.0")]);
        var root = Mod("root", Skul, [Release("1.0.0", dependencies: [Dep("library", ">=1.0.0")])]);

        var result = Resolve(root, CatalogOf(root, library), "skul", Installed("skul", "library", "1.0.0"));

        var dependency = Assert.Single(result.Dependencies);
        Assert.Equal(V("1.0.0"), dependency.Version);
        Assert.Equal(V("1.0.0"), dependency.InstalledVersion);
        Assert.Equal(DependencyInstallState.Installed, dependency.State);
    }

    [Fact]
    public void RequiresAnUpdateWhenTheInstalledVersionDoesNotSatisfyTheConstraint()
    {
        var library = Mod("library", Skul, [Release("1.0.0"), Release("1.4.0")]);
        var root = Mod("root", Skul, [Release("1.0.0", dependencies: [Dep("library", ">=1.2.0")])]);

        var result = Resolve(root, CatalogOf(root, library), "skul", Installed("skul", "library", "1.0.0"));

        var dependency = Assert.Single(result.Dependencies);
        Assert.Equal(V("1.4.0"), dependency.Version);
        Assert.Equal(V("1.0.0"), dependency.InstalledVersion);
        Assert.Equal(DependencyInstallState.UpdateRequired, dependency.State);
    }

    [Fact]
    public void IgnoresMarkedIncompatibleInstalledReleasesAndOtherGamesInstallations()
    {
        var library = Mod(
            "library",
            BothGames,
            [Release("1.0.0", compatibility: [Compat("skul", CompatibilityStatus.Incompatible)]), Release("1.1.0")]);
        var root = Mod("root", Skul, [Release("1.0.0", dependencies: [Dep("library")])]);

        var incompatibleInstalled = Resolve(root, CatalogOf(root, library), "skul", Installed("skul", "library", "1.0.0"));
        var otherGame = Resolve(root, CatalogOf(root, library), "skul", Installed("inscryption", "library", "1.1.0"));

        Assert.Equal(DependencyInstallState.UpdateRequired, Assert.Single(incompatibleInstalled.Dependencies).State);
        Assert.Equal(DependencyInstallState.NotInstalled, Assert.Single(otherGame.Dependencies).State);
    }

    [Fact]
    public void AcceptsAnInstalledDependencyThatTheCatalogNoLongerListsWhenItSatisfiesTheConstraint()
    {
        var root = Mod("root", Skul, [Release("1.0.0", dependencies: [Dep("legacy", ">=1.0.0")])]);

        var result = Resolve(root, CatalogOf(root), "skul", Installed("skul", "legacy", "1.2.0"));

        Assert.True(result.IsResolved);
        Assert.Equal(DependencyInstallState.Installed, Assert.Single(result.Dependencies).State);
    }

    [Fact]
    public void ReportsADependencyThatIsNeitherListedNorInstalledAtASatisfyingVersion()
    {
        var root = Mod("root", Skul, [Release("1.0.0", dependencies: [Dep("legacy", ">=2.0.0")])]);

        var missing = Resolve(root, CatalogOf(root));
        var tooOld = Resolve(root, CatalogOf(root), "skul", Installed("skul", "legacy", "1.0.0"));

        foreach (var result in new[] { missing, tooOld })
        {
            Assert.False(result.IsResolved);
            var problem = Assert.Single(result.Problems);
            Assert.Equal(DependencyProblemKind.MissingFromCatalog, problem.Kind);
            Assert.Equal("legacy", problem.ModId);
            Assert.Equal("root", problem.RequiredBy);
        }
    }

    [Fact]
    public void ReportsADependencyThatDoesNotSupportTheTargetGame()
    {
        var library = Mod("library", Inscryption, [Release("1.0.0")]);
        var root = Mod("root", Skul, [Release("1.0.0", dependencies: [Dep("library")])]);

        var result = Resolve(root, CatalogOf(root, library));

        Assert.Equal(DependencyProblemKind.UnsupportedGame, Assert.Single(result.Problems).Kind);
    }

    [Fact]
    public void ReportsWhenNoReleaseSatisfiesTheConstraintOrTheGame()
    {
        var library = Mod(
            "library",
            Skul,
            [Release("1.0.0"), Release("2.0.0", compatibility: [Compat("skul", CompatibilityStatus.Incompatible)])]);
        var wrongRange = Mod("root", Skul, [Release("1.0.0", dependencies: [Dep("library", ">=3.0.0")])]);
        var onlyIncompatible = Mod("other", Skul, [Release("1.0.0", dependencies: [Dep("library", ">=2.0.0")])]);

        var range = Resolve(wrongRange, CatalogOf(wrongRange, library));
        var incompatible = Resolve(onlyIncompatible, CatalogOf(onlyIncompatible, library));

        Assert.Equal(DependencyProblemKind.NoMatchingRelease, Assert.Single(range.Problems).Kind);
        var problem = Assert.Single(incompatible.Problems);
        Assert.Equal(DependencyProblemKind.NoMatchingRelease, problem.Kind);
        Assert.Equal(">=2.0.0", problem.Constraint!.Text);
    }

    [Fact]
    public void ListsTransitiveDependenciesBeforeTheModsThatNeedThem()
    {
        var core = Mod("core", Skul, [Release("1.0.0")]);
        var library = Mod("library", Skul, [Release("1.0.0", dependencies: [Dep("core")])]);
        var root = Mod("root", Skul, [Release("1.0.0", dependencies: [Dep("library")])]);

        var result = Resolve(root, CatalogOf(root, library, core));

        Assert.True(result.IsResolved);
        Assert.Equal(["core", "library"], result.Dependencies.Select(dependency => dependency.ModId));
        Assert.Equal("library", result.Dependencies[0].RequiredBy);
        Assert.Equal("root", result.Dependencies[1].RequiredBy);
    }

    [Fact]
    public void ResolvesASharedDependencyOnce()
    {
        var shared = Mod("shared", Skul, [Release("1.0.0"), Release("1.2.0")]);
        var left = Mod("left", Skul, [Release("1.0.0", dependencies: [Dep("shared", ">=1.0.0")])]);
        var right = Mod("right", Skul, [Release("1.0.0", dependencies: [Dep("shared", ">=1.1.0")])]);
        var root = Mod("root", Skul, [Release("1.0.0", dependencies: [Dep("left"), Dep("right")])]);

        var result = Resolve(root, CatalogOf(root, left, right, shared));

        Assert.True(result.IsResolved);
        Assert.Equal(["shared", "left", "right"], result.Dependencies.Select(dependency => dependency.ModId));
        Assert.Equal(V("1.2.0"), result.Dependencies[0].Version);
    }

    [Fact]
    public void ReportsAConflictInsteadOfSearchingForAnotherVersion()
    {
        var shared = Mod("shared", Skul, [Release("1.0.0"), Release("1.5.0"), Release("2.0.0")]);
        var other = Mod("other", Skul, [Release("1.0.0", dependencies: [Dep("shared", ">=2.0.0")])]);
        var root = Mod("root", Skul, [Release("1.0.0", dependencies: [Dep("shared", "<2.0.0"), Dep("other")])]);

        var result = Resolve(root, CatalogOf(root, other, shared));

        Assert.False(result.IsResolved);
        var problem = Assert.Single(result.Problems);
        Assert.Equal(DependencyProblemKind.VersionConflict, problem.Kind);
        Assert.Equal("shared", problem.ModId);
        Assert.Equal("other", problem.RequiredBy);
        Assert.Equal(">=2.0.0", problem.Constraint!.Text);
        Assert.Equal(V("1.5.0"), problem.Selected);
    }

    [Fact]
    public void DetectsADirectCycleBackToTheRoot()
    {
        var library = Mod("library", Skul, [Release("1.0.0", dependencies: [Dep("root")])]);
        var root = Mod("root", Skul, [Release("1.0.0", dependencies: [Dep("library")])]);

        var result = Resolve(root, CatalogOf(root, library));

        Assert.False(result.IsResolved);
        var problem = Assert.Single(result.Problems);
        Assert.Equal(DependencyProblemKind.Cycle, problem.Kind);
        Assert.Equal("root", problem.ModId);
        Assert.Equal("library", problem.RequiredBy);
    }

    [Fact]
    public void DetectsACycleThatDoesNotIncludeTheRoot()
    {
        var b = Mod("b", Skul, [Release("1.0.0", dependencies: [Dep("c")])]);
        var c = Mod("c", Skul, [Release("1.0.0", dependencies: [Dep("b")])]);
        var root = Mod("root", Skul, [Release("1.0.0", dependencies: [Dep("b")])]);

        var result = Resolve(root, CatalogOf(root, b, c));

        Assert.False(result.IsResolved);
        var problem = Assert.Single(result.Problems);
        Assert.Equal(DependencyProblemKind.Cycle, problem.Kind);
        Assert.Equal("b", problem.ModId);
        Assert.Equal("c", problem.RequiredBy);
    }

    [Fact]
    public void DetectsASelfDependencyInAHandBuiltRelease()
    {
        var root = Mod("root", Skul, [Release("1.0.0", dependencies: [Dep("root")])]);

        var result = Resolve(root, CatalogOf(root));

        Assert.Equal(DependencyProblemKind.Cycle, Assert.Single(result.Problems).Kind);
    }

    [Fact]
    public void BoundsTheDepthOfADependencyChain()
    {
        // m0 -> m1 -> ... -> m(MaxDepth + 2): deeper than the resolver follows.
        var mods = Enumerable.Range(0, DependencyResolver.MaxDepth + 3)
            .Select(index => index < DependencyResolver.MaxDepth + 2
                ? Mod($"m{index}", Skul, [Release("1.0.0", dependencies: [Dep($"m{index + 1}")])])
                : Mod($"m{index}", Skul, [Release("1.0.0")]))
            .ToArray();

        var result = Resolve(mods[0], CatalogOf(mods));

        Assert.False(result.IsResolved);
        Assert.Equal(DependencyProblemKind.LimitExceeded, Assert.Single(result.Problems).Kind);
        Assert.Equal(DependencyResolver.MaxDepth, result.Dependencies.Count);
    }

    [Fact]
    public void BoundsTheSizeOfTheDependencyPlan()
    {
        var count = DependencyResolver.MaxDependencies + 5;
        var libraries = Enumerable.Range(0, count).Select(index => Mod($"lib{index}", Skul, [Release("1.0.0")])).ToArray();
        var root = Mod(
            "root",
            Skul,
            [Release("1.0.0", dependencies: libraries.Select(library => Dep(library.Id)).ToArray())]);

        var result = Resolve(root, CatalogOf([root, .. libraries]));

        Assert.Equal(DependencyResolver.MaxDependencies, result.Dependencies.Count);
        Assert.Equal(5, result.Problems.Count(problem => problem.Kind == DependencyProblemKind.LimitExceeded));
    }

    [Fact]
    public void ProducesTheSameResolutionEveryTime()
    {
        var shared = Mod("shared", Skul, [Release("1.0.0"), Release("1.2.0")]);
        var left = Mod("left", Skul, [Release("1.0.0", dependencies: [Dep("shared")])]);
        var root = Mod("root", Skul, [Release("1.0.0", dependencies: [Dep("left"), Dep("shared")])]);
        var catalog = CatalogOf(root, left, shared);

        var first = Resolve(root, catalog).Dependencies.Select(dependency => (dependency.ModId, dependency.Version));
        var second = Resolve(root, catalog).Dependencies.Select(dependency => (dependency.ModId, dependency.Version));

        Assert.Equal(first, second);
    }
}
