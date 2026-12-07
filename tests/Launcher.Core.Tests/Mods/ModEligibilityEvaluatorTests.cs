using Launcher.Core.Catalog;
using Launcher.Core.Mods;
using static Launcher.Core.Tests.Mods.ModTestData;

namespace Launcher.Core.Tests.Mods;

public sealed class ModEligibilityEvaluatorTests
{
    private static readonly string[] Inscryption = ["inscryption"];

    private static ModEligibility Evaluate(
        FakeRequiredGameDetector detector,
        ModRelease release,
        string gameId = "inscryption",
        string[]? supportedGames = null,
        CatalogMod[]? otherMods = null,
        params InstalledModInfo[] installed)
    {
        var mod = Mod("mod", supportedGames ?? Inscryption, [release]);
        var catalog = CatalogOf([mod, .. otherMods ?? []]);
        return new ModEligibilityEvaluator(detector).Evaluate(catalog, mod, release, gameId, installed);
    }

    private static GameCompatibility[] Verified(string constraint = "*") =>
        [Compat("inscryption", CompatibilityStatus.Verified, constraint)];

    [Fact]
    public void AllowsAVerifiedReleaseThatRequiresNothing()
    {
        var eligibility = Evaluate(new FakeRequiredGameDetector(), Release("1.0.0", compatibility: Verified()));

        Assert.False(eligibility.IsBlocked);
        Assert.Empty(eligibility.Issues);
        Assert.Empty(eligibility.RequiredGames);
        Assert.True(eligibility.Dependencies.IsResolved);
    }

    [Fact]
    public void AllowsAReleaseWhoseRequiredGamesAreAllPresent()
    {
        var detector = new FakeRequiredGameDetector(("inscryption", RequiredGameState.Present), ("cloverpit", RequiredGameState.Present));

        var eligibility = Evaluate(detector, Release("1.0.0", compatibility: Verified(), requiredGameIds: ["inscryption", "cloverpit"]));

        Assert.False(eligibility.IsBlocked);
        Assert.Equal(["inscryption", "cloverpit"], eligibility.RequiredGames.Select(game => game.GameId));
        Assert.All(eligibility.RequiredGames, game => Assert.True(game.IsSatisfied));
    }

    [Fact]
    public void BlocksWhenARequiredGameIsMissing()
    {
        var detector = new FakeRequiredGameDetector(("inscryption", RequiredGameState.Present), ("cloverpit", RequiredGameState.Missing));

        var eligibility = Evaluate(detector, Release("1.0.0", compatibility: Verified(), requiredGameIds: ["inscryption", "cloverpit"]));

        Assert.True(eligibility.IsBlocked);
        var issue = Assert.Single(eligibility.BlockingIssues);
        Assert.Equal(ModIssueKind.RequiredGameMissing, issue.Kind);
        Assert.Equal("cloverpit", issue.SubjectId);
        Assert.Equal(RequiredGameState.Missing, eligibility.RequiredGames.Single(game => game.GameId == "cloverpit").State);
        Assert.True(eligibility.RequiredGames.Single(game => game.GameId == "inscryption").IsSatisfied);
    }

    [Fact]
    public void IncludesPackageRequiredGamesInTheSameEligibilityCheck()
    {
        var release = Release("1.0.0", compatibility: Verified(), requiredGameIds: ["inscryption"]);
        var mod = Mod("mod", Inscryption, [release]);
        var catalog = CatalogOf(mod);
        var detector = new FakeRequiredGameDetector(
            ("inscryption", RequiredGameState.Present),
            ("cloverpit", RequiredGameState.Missing));

        var eligibility = new ModEligibilityEvaluator(detector).Evaluate(
            catalog,
            mod,
            release,
            "inscryption",
            [],
            additionalRequiredGameIds: ["cloverpit"]);

        Assert.True(eligibility.IsBlocked);
        Assert.Equal(
            ["inscryption", "cloverpit"],
            eligibility.RequiredGames.Select(game => game.GameId));
        Assert.Equal("cloverpit", Assert.Single(eligibility.BlockingIssues).SubjectId);
    }

    [Fact]
    public void BlocksWhenTheTargetGameItselfIsRequiredAndMissing()
    {
        // "Both games": a mod that targets Inscryption and also needs CloverPit lists both.
        var detector = new FakeRequiredGameDetector(("inscryption", RequiredGameState.Missing), ("cloverpit", RequiredGameState.Present));

        var eligibility = Evaluate(detector, Release("1.0.0", compatibility: Verified(), requiredGameIds: ["inscryption", "cloverpit"]));

        Assert.True(eligibility.IsBlocked);
        Assert.Equal("inscryption", Assert.Single(eligibility.BlockingIssues).SubjectId);
    }

    [Fact]
    public void ReportsEveryMissingRequiredGame()
    {
        var detector = new FakeRequiredGameDetector(("inscryption", RequiredGameState.Missing), ("cloverpit", RequiredGameState.Missing));

        var eligibility = Evaluate(detector, Release("1.0.0", compatibility: Verified(), requiredGameIds: ["inscryption", "cloverpit"]));

        Assert.Equal(2, eligibility.BlockingIssues.Count);
        Assert.All(eligibility.BlockingIssues, issue => Assert.Equal(ModIssueKind.RequiredGameMissing, issue.Kind));
    }

    [Fact]
    public void FailsClosedForAGameTheLauncherCannotDetect()
    {
        var eligibility = Evaluate(
            new FakeRequiredGameDetector(),
            Release("1.0.0", compatibility: Verified(), requiredGameIds: ["some-unknown-game"]));

        Assert.True(eligibility.IsBlocked);
        var issue = Assert.Single(eligibility.BlockingIssues);
        Assert.Equal(ModIssueKind.RequiredGameUnverifiable, issue.Kind);
        Assert.Equal("some-unknown-game", issue.SubjectId);
    }

    [Fact]
    public void ChecksEachDistinctRequiredGameOnce()
    {
        var detector = new FakeRequiredGameDetector(("cloverpit", RequiredGameState.Present));

        Evaluate(detector, Release("1.0.0", compatibility: Verified(), requiredGameIds: ["cloverpit", "cloverpit"]));

        Assert.Equal(["cloverpit"], detector.Checked);
    }

    [Fact]
    public void NeverLetsTheCatalogDeclareARequiredGamePresent()
    {
        // The catalog lists CloverPit with a Steam detection hint. Only the launcher's detector decides.
        var cloverPit = new CatalogGame(
            "cloverpit", "CloverPit", [CatalogPlatform.Windows], [new GameDetectionMethod(GameDetectionKind.Steam, 3314790)], null);
        var release = Release("1.0.0", compatibility: Verified(), requiredGameIds: ["cloverpit"]);
        var mod = Mod("mod", Inscryption, [release]);
        var catalog = CatalogOf(mod) with { Games = [cloverPit] };
        var detector = new FakeRequiredGameDetector(("cloverpit", RequiredGameState.Missing));

        var eligibility = new ModEligibilityEvaluator(detector).Evaluate(catalog, mod, release, "inscryption", []);

        Assert.True(eligibility.IsBlocked);
        Assert.Equal(ModIssueKind.RequiredGameMissing, Assert.Single(eligibility.BlockingIssues).Kind);
    }

    [Fact]
    public void BlocksAGameTheModDoesNotSupportAndSkipsDependencyResolution()
    {
        var release = Release("1.0.0", dependencies: [Dep("library")], compatibility: Verified());

        var eligibility = Evaluate(new FakeRequiredGameDetector(), release, gameId: "skul");

        Assert.True(eligibility.IsBlocked);
        Assert.Equal(ModIssueKind.GameNotSupported, Assert.Single(eligibility.Issues).Kind);
        Assert.Empty(eligibility.Dependencies.Dependencies);
        Assert.Empty(eligibility.Dependencies.Problems);
    }

    [Fact]
    public void BlocksAReleaseMarkedIncompatibleWithTheGame()
    {
        var eligibility = Evaluate(
            new FakeRequiredGameDetector(),
            Release("1.0.0", compatibility: [Compat("inscryption", CompatibilityStatus.Incompatible)]));

        Assert.True(eligibility.IsBlocked);
        var issue = Assert.Single(eligibility.BlockingIssues);
        Assert.Equal(ModIssueKind.MarkedIncompatible, issue.Kind);
        Assert.Equal("inscryption", issue.SubjectId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WarnsButDoesNotBlockWhenCompatibilityIsUnknown(bool listedAsUnknown)
    {
        GameCompatibility[] compatibility = listedAsUnknown ? [Compat("inscryption", CompatibilityStatus.Unknown)] : [];

        var eligibility = Evaluate(new FakeRequiredGameDetector(), Release("1.0.0", compatibility: compatibility));

        Assert.False(eligibility.IsBlocked);
        Assert.Empty(eligibility.BlockingIssues);
        Assert.Equal(ModIssueKind.CompatibilityUnknown, Assert.Single(eligibility.Warnings).Kind);
    }

    [Fact]
    public void WarnsThatAGameVersionRangeCannotBeConfirmed()
    {
        var eligibility = Evaluate(new FakeRequiredGameDetector(), Release("1.0.0", compatibility: Verified(">=1.0.0 <2.0.0")));

        Assert.False(eligibility.IsBlocked);
        var warning = Assert.Single(eligibility.Warnings);
        Assert.Equal(ModIssueKind.GameVersionUnverifiable, warning.Kind);
        Assert.Equal(">=1.0.0 <2.0.0", warning.Detail);
    }

    [Fact]
    public void BlocksWhenADependencyCannotBeResolved()
    {
        var release = Release("1.0.0", dependencies: [Dep("library", ">=1.0.0")], compatibility: Verified());

        var eligibility = Evaluate(new FakeRequiredGameDetector(), release);

        Assert.True(eligibility.IsBlocked);
        Assert.Empty(eligibility.Issues);
        Assert.Equal(DependencyProblemKind.MissingFromCatalog, Assert.Single(eligibility.Dependencies.Problems).Kind);
    }

    [Fact]
    public void ResolvesDependenciesAgainstTheInstalledMods()
    {
        var library = Mod("library", Inscryption, [Release("1.0.0"), Release("1.3.0")]);
        var release = Release("1.0.0", dependencies: [Dep("library", ">=1.0.0")], compatibility: Verified());

        var eligibility = Evaluate(
            new FakeRequiredGameDetector(),
            release,
            otherMods: [library],
            installed: [Installed("inscryption", "library", "1.0.0")]);

        Assert.False(eligibility.IsBlocked);
        Assert.Equal(DependencyInstallState.Installed, Assert.Single(eligibility.Dependencies.Dependencies).State);
    }

    [Fact]
    public void KeepsBlockingAndWarningIssuesSeparate()
    {
        var detector = new FakeRequiredGameDetector(("cloverpit", RequiredGameState.Missing));

        var eligibility = Evaluate(detector, Release("1.0.0", requiredGameIds: ["cloverpit"]));

        Assert.True(eligibility.IsBlocked);
        Assert.Equal(ModIssueKind.RequiredGameMissing, Assert.Single(eligibility.BlockingIssues).Kind);
        Assert.Equal(ModIssueKind.CompatibilityUnknown, Assert.Single(eligibility.Warnings).Kind);
    }

    [Fact]
    public void ARequiredGameListIsEmptyByDefault()
    {
        Assert.Empty(Release("1.0.0").RequiredGameIds);
    }
}
