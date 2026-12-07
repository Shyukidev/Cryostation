using Launcher.Core.Catalog;
using Launcher.Core.Downloads;

namespace Launcher.Core.Tests;

public sealed class CatalogModelTests
{
    [Theory]
    [InlineData("a")]
    [InlineData("inscryption")]
    [InlineData("shadow-tower-abyss")]
    [InlineData("mod-2")]
    [InlineData("0")]
    public void AcceptsStableIds(string value)
    {
        Assert.True(StableId.IsValid(value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-mod")]
    [InlineData("mod-")]
    [InlineData("mod--two")]
    [InlineData("Mod")]
    [InlineData("mod_two")]
    [InlineData("mod two")]
    [InlineData("mod.two")]
    [InlineData("m\u00f6d")]
    [InlineData("\u0131nscryption")]
    public void RejectsInvalidStableIds(string value)
    {
        Assert.False(StableId.IsValid(value));
    }

    [Fact]
    public void LimitsStableIdLength()
    {
        Assert.True(StableId.IsValid(new string('a', StableId.MaxLength)));
        Assert.False(StableId.IsValid(new string('a', StableId.MaxLength + 1)));
        Assert.False(StableId.IsValid(null));
    }

    [Fact]
    public void TreatsUnlistedCompatibilityAsUnknown()
    {
        var release = Release("1.0.0", new GameCompatibility("skul", CompatibilityStatus.Verified, VersionConstraint.Any));

        Assert.Equal(CompatibilityStatus.Verified, release.CompatibilityFor("skul"));
        Assert.Equal(CompatibilityStatus.Unknown, release.CompatibilityFor("inscryption"));
    }

    [Fact]
    public void ResolvesTheLatestReleaseByVersion()
    {
        var older = Release("1.0.0");
        var newer = Release("1.1.0");
        var mod = new CatalogMod("mod", "Mod", "Description", "Owner", ["skul"], SemanticVersion.Parse("1.1.0"), [older, newer]);
        var unreleased = mod with { LatestVersion = null, Releases = [] };

        Assert.Same(newer, mod.LatestRelease);
        Assert.Null(unreleased.LatestRelease);
    }

    [Fact]
    public void CreatesDownloadRequestsFromReleases()
    {
        var release = Release("2.0.0-rc.1");

        var request = PackageDownloadRequest.FromRelease("mod", release);

        Assert.Equal("mod", request.ModId);
        Assert.Equal(release.Version, request.Version);
        Assert.Equal(release.PackageUri, request.PackageUri);
        Assert.Equal(release.PackageSha256, request.PackageSha256);
        Assert.Equal(release.PackageSizeBytes, request.PackageSizeBytes);
    }

    [Theory]
    [InlineData(DownloadState.Queued, true)]
    [InlineData(DownloadState.Downloading, true)]
    [InlineData(DownloadState.Verifying, true)]
    [InlineData(DownloadState.Completed, false)]
    [InlineData(DownloadState.Failed, false)]
    [InlineData(DownloadState.Cancelled, false)]
    public void ReportsActiveDownloadStates(DownloadState state, bool active)
    {
        var snapshot = new DownloadSnapshot(
            Guid.NewGuid(), PackageDownloadRequest.FromRelease("mod", Release("1.0.0")), "Mod", state,
            0, 1, DownloadFailureKind.None, false, null);

        Assert.Equal(active, snapshot.IsActive);
    }

    [Fact]
    public void NoCatalogSourceIsTrustedForInstallation()
    {
        Assert.Equal(CatalogTrust.Unsigned, CatalogSourceInfo.NotConfigured.Trust);
        Assert.Equal(CatalogTrust.Unsigned, new CatalogSourceInfo(CatalogSourceKind.Remote, "example.org").Trust);
        Assert.Equal(
            CatalogTrust.DevelopmentFixture,
            new CatalogSourceInfo(CatalogSourceKind.DevelopmentFixture, "fixtures.invalid").Trust);
        Assert.Equal(CatalogLoadStatus.NotConfigured, CatalogLoadResult.NotConfigured.Status);
        Assert.Null(CatalogLoadResult.NotConfigured.Snapshot);
    }

    private static ModRelease Release(string version, params GameCompatibility[] compatibility) =>
        new(
            SemanticVersion.Parse(version),
            new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero),
            new Uri($"https://example.org/mod-{version}.umod"),
            new string('a', 64),
            1024,
            string.Empty,
            compatibility,
            []);
}
