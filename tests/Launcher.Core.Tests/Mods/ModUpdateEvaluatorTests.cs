using Launcher.Core.Mods;
using static Launcher.Core.Tests.Mods.ModTestData;

namespace Launcher.Core.Tests.Mods;

public sealed class ModUpdateEvaluatorTests
{
    private static readonly string[] Skul = ["skul"];

    [Fact]
    public void ReportsANotInstalledModWithItsLatestVersion()
    {
        var mod = Mod("mod", Skul, [Release("1.0.0"), Release("1.2.0")]);

        var status = ModUpdateEvaluator.Evaluate(mod, null);

        Assert.Equal(ModUpdateState.NotInstalled, status.State);
        Assert.Null(status.InstalledVersion);
        Assert.Equal(V("1.2.0"), status.AvailableVersion);
        Assert.False(status.IsUpdateAvailable);
    }

    [Fact]
    public void OffersAnUpdateWhenTheCatalogIsAhead()
    {
        var mod = Mod("mod", Skul, [Release("1.0.0"), Release("1.1.0")]);

        var status = ModUpdateEvaluator.Evaluate(mod, Installed("skul", "mod", "1.0.0"));

        Assert.Equal(ModUpdateState.UpdateAvailable, status.State);
        Assert.True(status.IsUpdateAvailable);
        Assert.Equal(V("1.0.0"), status.InstalledVersion);
        Assert.Equal(V("1.1.0"), status.AvailableVersion);
    }

    [Theory]
    [InlineData("1.1.0", "1.1.0")]
    [InlineData("1.1.0+local.build", "1.1.0")]
    [InlineData("1.1.0", "1.1.0+catalog.build")]
    public void TreatsEqualPrecedenceAsUpToDateIgnoringBuildMetadata(string installed, string latest)
    {
        var mod = Mod("mod", Skul, [Release(latest)]);

        Assert.Equal(ModUpdateState.UpToDate, ModUpdateEvaluator.Evaluate(mod, Installed("skul", "mod", installed)).State);
    }

    [Fact]
    public void DoesNotDowngradeToAnOlderCatalogRelease()
    {
        var mod = Mod("mod", Skul, [Release("1.0.0")]);

        var status = ModUpdateEvaluator.Evaluate(mod, Installed("skul", "mod", "1.3.0"));

        Assert.Equal(ModUpdateState.NewerThanCatalog, status.State);
        Assert.False(status.IsUpdateAvailable);
    }

    [Theory]
    [InlineData("1.1.0-rc.1", "1.1.0", ModUpdateState.UpdateAvailable)]
    [InlineData("1.1.0", "1.1.0-rc.2", ModUpdateState.NewerThanCatalog)]
    [InlineData("1.1.0-rc.1", "1.1.0-rc.2", ModUpdateState.UpdateAvailable)]
    [InlineData("1.1.0-rc.2", "1.1.0-rc.2", ModUpdateState.UpToDate)]
    public void FollowsSemVerPrereleasePrecedence(string installed, string latest, ModUpdateState expected)
    {
        var mod = Mod("mod", Skul, [Release(latest)]);

        Assert.Equal(expected, ModUpdateEvaluator.Evaluate(mod, Installed("skul", "mod", installed)).State);
    }

    [Fact]
    public void UsesTheCatalogsLatestVersionRatherThanTheHighestListedRelease()
    {
        // The owner keeps a beta listed but does not offer it as the latest version.
        var mod = Mod("mod", Skul, [Release("1.0.0"), Release("2.0.0-beta.1")], latest: "1.0.0");

        var status = ModUpdateEvaluator.Evaluate(mod, Installed("skul", "mod", "1.0.0"));

        Assert.Equal(ModUpdateState.UpToDate, status.State);
        Assert.Equal(V("1.0.0"), status.AvailableVersion);
    }

    [Fact]
    public void CannotCompareWhenTheCatalogHasNoLatestRelease()
    {
        var unreleased = Mod("mod", Skul, []);
        var installed = Installed("skul", "mod", "1.0.0");

        var status = ModUpdateEvaluator.Evaluate(unreleased, installed);

        Assert.Equal(ModUpdateState.ReleaseUnknown, status.State);
        Assert.Equal(V("1.0.0"), status.InstalledVersion);
        Assert.Null(status.AvailableVersion);
        Assert.False(status.IsUpdateAvailable);
    }

    [Fact]
    public void CannotCompareAnInstalledModThatTheCatalogDoesNotList()
    {
        var status = ModUpdateEvaluator.Evaluate(null, Installed("skul", "mod", "1.0.0"));

        Assert.Equal(ModUpdateState.ReleaseUnknown, status.State);
        Assert.Equal(V("1.0.0"), status.InstalledVersion);
        Assert.False(status.IsUpdateAvailable);
    }

    [Fact]
    public void ReportsNothingWhenNeitherSideIsKnown()
    {
        var status = ModUpdateEvaluator.Evaluate(null, null);

        Assert.Equal(ModUpdateState.NotInstalled, status.State);
        Assert.Null(status.AvailableVersion);
    }
}
