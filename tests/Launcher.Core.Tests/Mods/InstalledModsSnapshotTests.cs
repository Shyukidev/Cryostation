using Launcher.Core.Mods;
using static Launcher.Core.Tests.Mods.ModTestData;

namespace Launcher.Core.Tests.Mods;

public sealed class InstalledModsSnapshotTests
{
    [Fact]
    public void TheEmptySnapshotHasNoModsAndIsNotAPreview()
    {
        Assert.Empty(InstalledModsSnapshot.Empty.Mods);
        Assert.False(InstalledModsSnapshot.Empty.IsDevelopmentPreview);
        Assert.Empty(InstalledModsSnapshot.Empty.ForGame("skul"));
    }

    [Fact]
    public void FiltersInstalledModsByGame()
    {
        var snapshot = new InstalledModsSnapshot(
            [Installed("skul", "a", "1.0.0"), Installed("inscryption", "b", "2.0.0"), Installed("skul", "c", "3.0.0")],
            true);

        Assert.Equal(["a", "c"], snapshot.ForGame("skul").Select(mod => mod.ModId));
        Assert.Equal(["b"], snapshot.ForGame("inscryption").Select(mod => mod.ModId));
        Assert.Empty(snapshot.ForGame("shadow-tower-abyss"));
        Assert.True(snapshot.IsDevelopmentPreview);
    }
}
