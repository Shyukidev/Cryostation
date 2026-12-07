using Launcher.Core.Catalog;
using Launcher.Core.Mods;
using static Launcher.Core.Tests.Mods.ModTestData;

namespace Launcher.Core.Tests.Mods;

public sealed class ModAssessorTests
{
    private static readonly string[] Inscryption = ["inscryption"];
    private static readonly string[] Skul = ["skul"];
    private static readonly string[] InscryptionAndCloverPit = ["inscryption", "cloverpit"];

    private static GameCompatibility[] Verified(string gameId = "inscryption") =>
        [Compat(gameId, CompatibilityStatus.Verified)];

    private static ModAssessment Assess(
        FakeRequiredGameDetector detector,
        CatalogSnapshot catalog,
        string[]? libraryGameIds = null,
        params InstalledModInfo[] installed) =>
        new ModAssessor(detector).Assess(
            catalog,
            libraryGameIds ?? ["inscryption", "skul", "shadow-tower-abyss"],
            new InstalledModsSnapshot(installed, IsDevelopmentPreview: false));

    private static FakeRequiredGameDetector WithCloverPit(RequiredGameState cloverPit) =>
        new(("inscryption", RequiredGameState.Present), ("cloverpit", cloverPit));

    [Fact]
    public void AssessesAnEmptyCatalogAsEmpty()
    {
        var assessment = Assess(new FakeRequiredGameDetector(), CatalogOf());

        Assert.Empty(assessment.Available);
        Assert.Empty(assessment.Installed);
        Assert.Null(assessment.Find("anything"));
    }

    [Fact]
    public void ThePrimaryGameIsTheFirstSupportedGameInTheLibrary()
    {
        var mod = Mod("shared", ["other-game", "skul", "inscryption"], [Release("1.0.0")]);

        var assessment = Assess(new FakeRequiredGameDetector(), CatalogOf(mod), libraryGameIds: ["inscryption", "skul"]);

        Assert.Equal("skul", Assert.Single(assessment.Available).GameId);
    }

    [Fact]
    public void ThePreferredGameIsUsedForASharedModWhenItIsInTheLibrary()
    {
        var mod = Mod("shared", ["inscryption", "skul"], [Release("1.0.0")]);

        var assessment = new ModAssessor(new FakeRequiredGameDetector()).Assess(
            CatalogOf(mod),
            ["inscryption", "skul"],
            InstalledModsSnapshot.Empty,
            preferredGameId: "skul");

        Assert.Equal("skul", Assert.Single(assessment.Available).GameId);
    }

    [Fact]
    public void ThePreferredGameIsIgnoredWhenTheModDoesNotSupportIt()
    {
        var mod = Mod("inscryption-only", ["inscryption"], [Release("1.0.0")]);

        var assessment = new ModAssessor(new FakeRequiredGameDetector()).Assess(
            CatalogOf(mod),
            ["inscryption", "skul"],
            InstalledModsSnapshot.Empty,
            preferredGameId: "skul");

        Assert.Equal("inscryption", Assert.Single(assessment.Available).GameId);
    }

    [Fact]
    public void ThePrimaryGameFallsBackToTheFirstSupportedGameWhenNoneIsInTheLibrary()
    {
        var mod = Mod("elsewhere", ["other-game", "another-game"], [Release("1.0.0")]);

        var assessment = Assess(new FakeRequiredGameDetector(), CatalogOf(mod), libraryGameIds: ["inscryption"]);

        Assert.Equal("other-game", Assert.Single(assessment.Available).GameId);
    }

    [Fact]
    public void AModThatSupportsNoGameIsNotAssessed()
    {
        var assessment = Assess(new FakeRequiredGameDetector(), CatalogOf(Mod("orphan", [], [Release("1.0.0")])));

        Assert.Empty(assessment.Available);
    }

    [Fact]
    public void BlocksTheReleaseThatNeedsAMissingGameAndAllowsItOnceThatGameIsPresent()
    {
        var mod = Mod(
            "cloverpit-mod",
            Inscryption,
            [Release("1.0.0", compatibility: Verified(), requiredGameIds: InscryptionAndCloverPit)]);
        var catalog = CatalogOf(mod);

        var blocked = Assess(WithCloverPit(RequiredGameState.Missing), catalog).Find("cloverpit-mod")!;
        var allowed = Assess(WithCloverPit(RequiredGameState.Present), catalog).Find("cloverpit-mod")!;

        Assert.True(blocked.Eligibility!.IsBlocked);
        var issue = Assert.Single(blocked.Eligibility.BlockingIssues);
        Assert.Equal((ModIssueKind.RequiredGameMissing, "cloverpit"), (issue.Kind, issue.SubjectId));
        Assert.False(allowed.Eligibility!.IsBlocked);
    }

    [Fact]
    public void BlocksTheReleaseWhenTheRequirementCannotBeVerified()
    {
        var mod = Mod("needs-unknown", Inscryption, [Release("1.0.0", compatibility: Verified(), requiredGameIds: ["mystery"])]);

        var entry = Assess(new FakeRequiredGameDetector(), CatalogOf(mod)).Find("needs-unknown")!;

        Assert.Equal(ModIssueKind.RequiredGameUnverifiable, Assert.Single(entry.Eligibility!.BlockingIssues).Kind);
    }

    [Fact]
    public void TheUnverifiableDetectorBlocksOnlyModsThatRequireAGame()
    {
        var plain = Mod("plain", Inscryption, [Release("1.0.0", compatibility: Verified())]);
        var gated = Mod("gated", Inscryption, [Release("1.0.0", compatibility: Verified(), requiredGameIds: InscryptionAndCloverPit)]);
        var assessor = new ModAssessor(new UnverifiableRequiredGameDetector());

        var assessment = assessor.Assess(CatalogOf(plain, gated), ["inscryption"], InstalledModsSnapshot.Empty);

        Assert.False(assessment.Find("plain")!.Eligibility!.IsBlocked);
        Assert.True(assessment.Find("gated")!.Eligibility!.IsBlocked);
        Assert.All(
            assessment.Find("gated")!.Eligibility!.BlockingIssues,
            issue => Assert.Equal(ModIssueKind.RequiredGameUnverifiable, issue.Kind));
    }

    [Fact]
    public void TheUnverifiableDetectorNeverReportsAGameAsPresent()
    {
        var status = new UnverifiableRequiredGameDetector().Check("cloverpit");

        Assert.Equal(RequiredGameState.Unverifiable, status.State);
        Assert.False(status.IsSatisfied);
        Assert.Throws<ArgumentException>(() => new UnverifiableRequiredGameDetector().Check(string.Empty));
    }

    [Fact]
    public void ChecksEachRequiredGameOncePerPassAndAgainOnTheNextPass()
    {
        var detector = WithCloverPit(RequiredGameState.Missing);
        var catalog = CatalogOf(
            Mod("one", Inscryption, [Release("1.0.0", requiredGameIds: InscryptionAndCloverPit)]),
            Mod("two", Inscryption, [Release("1.0.0", requiredGameIds: InscryptionAndCloverPit)]),
            Mod("three", Inscryption, [Release("1.0.0", requiredGameIds: ["cloverpit"])]));
        var assessor = new ModAssessor(detector);
        InstalledModsSnapshot installed = new([Installed("inscryption", "one", "1.0.0")], false);

        assessor.Assess(catalog, ["inscryption"], installed);
        Assert.Equal(["inscryption", "cloverpit"], detector.Checked);

        assessor.Assess(catalog, ["inscryption"], installed);
        Assert.Equal(["inscryption", "cloverpit", "inscryption", "cloverpit"], detector.Checked);
    }

    [Fact]
    public void ReportsAvailableUpdatesAgainstTheVersionInstalledForThePrimaryGame()
    {
        var mod = Mod("lib", Skul, [Release("1.0.0"), Release("1.1.0")], latest: "1.1.0");
        var catalog = CatalogOf(mod);

        var updatable = Assess(new FakeRequiredGameDetector(), catalog, installed: Installed("skul", "lib", "1.0.0")).Find("lib")!;
        var current = Assess(new FakeRequiredGameDetector(), catalog, installed: Installed("skul", "lib", "1.1.0")).Find("lib")!;
        var notInstalled = Assess(new FakeRequiredGameDetector(), catalog).Find("lib")!;
        var otherGame = Assess(new FakeRequiredGameDetector(), catalog, installed: Installed("inscryption", "lib", "1.0.0")).Find("lib")!;

        Assert.Equal(ModUpdateState.UpdateAvailable, updatable.Update.State);
        Assert.Equal(ModUpdateState.UpToDate, current.Update.State);
        Assert.Equal(ModUpdateState.NotInstalled, notInstalled.Update.State);
        Assert.Equal(ModUpdateState.NotInstalled, otherGame.Update.State);
    }

    [Fact]
    public void AModWithoutALatestReleaseIsListedWithoutEligibility()
    {
        var mod = Mod("unreleased", Inscryption, []);

        var entry = Assert.Single(Assess(new FakeRequiredGameDetector(), CatalogOf(mod)).Available);

        Assert.Null(entry.Eligibility);
        Assert.Equal(ModUpdateState.NotInstalled, entry.Update.State);
    }

    [Fact]
    public void DependenciesAreResolvedAgainstTheModsInstalledForTheGame()
    {
        var library = Mod("library", Skul, [Release("1.0.0")]);
        var addon = Mod("addon", Skul, [Release("1.0.0", dependencies: [Dep("library", ">=1.0.0")])]);
        var catalog = CatalogOf(library, addon);

        var without = Assess(new FakeRequiredGameDetector(), catalog).Find("addon")!;
        var with = Assess(new FakeRequiredGameDetector(), catalog, installed: Installed("skul", "library", "1.0.0")).Find("addon")!;

        Assert.Equal(DependencyInstallState.NotInstalled, Assert.Single(without.Eligibility!.Dependencies.Dependencies).State);
        Assert.Equal(DependencyInstallState.Installed, Assert.Single(with.Eligibility!.Dependencies.Dependencies).State);
    }

    [Fact]
    public void AssessesEveryInstalledModWithItsUpdateStatus()
    {
        var catalog = CatalogOf(
            Mod("lib", Skul, [Release("1.0.0"), Release("1.1.0")], latest: "1.1.0"),
            Mod("current", Inscryption, [Release("2.0.0")]));

        var assessment = Assess(
            new FakeRequiredGameDetector(),
            catalog,
            installed: [Installed("skul", "lib", "1.0.0"), Installed("inscryption", "current", "2.0.0"), Installed("skul", "removed", "1.0.0")]);

        Assert.Equal(
            [("lib", ModUpdateState.UpdateAvailable), ("current", ModUpdateState.UpToDate), ("removed", ModUpdateState.ReleaseUnknown)],
            assessment.Installed.Select(entry => (entry.Installed.ModId, entry.Update.State)));
        Assert.Null(assessment.Installed[2].Mod);
        Assert.Equal("lib", assessment.Installed[0].Mod!.Id);
    }

    [Fact]
    public void ListsTheRequiredGamesAnInstalledReleaseIsMissing()
    {
        var mod = Mod("cloverpit-mod", Inscryption, [Release("1.0.0", requiredGameIds: InscryptionAndCloverPit)]);
        var catalog = CatalogOf(mod);

        var missing = Assess(WithCloverPit(RequiredGameState.Missing), catalog, installed: Installed("inscryption", "cloverpit-mod", "1.0.0"));
        var present = Assess(WithCloverPit(RequiredGameState.Present), catalog, installed: Installed("inscryption", "cloverpit-mod", "1.0.0"));
        var unverifiable = Assess(WithCloverPit(RequiredGameState.Unverifiable), catalog, installed: Installed("inscryption", "cloverpit-mod", "1.0.0"));

        var unmet = Assert.Single(Assert.Single(missing.Installed).UnmetRequiredGames);
        Assert.Equal(("cloverpit", RequiredGameState.Missing), (unmet.GameId, unmet.State));
        Assert.Empty(Assert.Single(present.Installed).UnmetRequiredGames);
        Assert.Equal(RequiredGameState.Unverifiable, Assert.Single(Assert.Single(unverifiable.Installed).UnmetRequiredGames).State);
    }

    [Fact]
    public void AnInstalledReleaseTheCatalogDoesNotListHasNoKnownRequirements()
    {
        var mod = Mod("cloverpit-mod", Inscryption, [Release("2.0.0", requiredGameIds: InscryptionAndCloverPit)]);

        var assessment = Assess(
            WithCloverPit(RequiredGameState.Missing),
            CatalogOf(mod),
            installed: Installed("inscryption", "cloverpit-mod", "1.0.0"));

        Assert.Empty(Assert.Single(assessment.Installed).UnmetRequiredGames);
    }

    [Fact]
    public void RejectsMissingArguments()
    {
        var assessor = new ModAssessor(new FakeRequiredGameDetector());

        Assert.Throws<ArgumentNullException>(() => assessor.Assess(null!, [], InstalledModsSnapshot.Empty));
        Assert.Throws<ArgumentNullException>(() => assessor.Assess(CatalogOf(), null!, InstalledModsSnapshot.Empty));
        Assert.Throws<ArgumentNullException>(() => assessor.Assess(CatalogOf(), [], null!));
    }
}
