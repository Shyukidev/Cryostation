using Launcher.Catalog;
using Launcher.Core.Catalog;
using Launcher.Infrastructure.Catalog;

namespace Launcher.Infrastructure.Tests;

public sealed class CatalogSourceConfigurationTests
{
    [Fact]
    public void NotConfiguredHasNoSource()
    {
        var source = CatalogSourceConfiguration.NotConfigured;

        Assert.Equal(CatalogSourceKind.NotConfigured, source.Kind);
        Assert.Null(source.CatalogUri);
        Assert.Null(source.FixtureDirectory);
        Assert.Same(CatalogSourceInfo.NotConfigured, source.Info);
        Assert.Equal(CatalogTrust.Unsigned, source.Info.Trust);
    }

    [Fact]
    public void ARemoteSourceExposesOnlyItsHostAndIsUnsigned()
    {
        var uri = new Uri("https://catalog.example.test/private-path/catalog.json?token=hidden-query");

        var source = CatalogSourceConfiguration.ForAddress(uri);

        Assert.Equal(CatalogSourceKind.Remote, source.Kind);
        Assert.Same(uri, source.CatalogUri);
        Assert.Null(source.FixtureDirectory);
        Assert.Equal(new CatalogSourceInfo(CatalogSourceKind.Remote, "catalog.example.test"), source.Info);
        Assert.Equal(CatalogTrust.Unsigned, source.Info.Trust);
        Assert.False(source.RequiresSignature);
        Assert.Empty(source.TrustedKeys);
    }

    [Fact]
    public void OnlyARemoteSourceCanRequireASignature()
    {
        var uri = new Uri("https://catalog.example.test/catalog.json");

        Assert.True(CatalogSourceConfiguration.Remote(uri, CatalogSignaturePolicy.Required, []).RequiresSignature);
        Assert.False(CatalogSourceConfiguration.Remote(uri, CatalogSignaturePolicy.Optional, []).RequiresSignature);
        Assert.False(CatalogSourceConfiguration.NotConfigured.RequiresSignature);
        Assert.False(CatalogSourceConfiguration.DevelopmentFixture(Path.GetTempPath()).RequiresSignature);
        // The flag changes nothing about what the source reports before anything is loaded.
        Assert.Equal(CatalogTrust.Unsigned, CatalogSourceConfiguration.Remote(uri, CatalogSignaturePolicy.Required, []).Info.Trust);
    }

    [Fact]
    public void ARemoteSourceReportsAnInternationalHostInAsciiForm()
    {
        var source = CatalogSourceConfiguration.ForAddress(new Uri("https://bücher.example/catalog.json"));

        Assert.Equal("xn--bcher-kva.example", source.Info.Host);
    }

    [Theory]
    [InlineData("http://catalog.example.test/catalog.json")]
    [InlineData("ftp://catalog.example.test/catalog.json")]
    [InlineData("file:///C:/catalog.json")]
    [InlineData("https://user:password@catalog.example.test/catalog.json")]
    [InlineData("https://catalog.example.test/catalog.json#latest")]
    [InlineData("https://fixtures.invalid/catalog.json")]
    [InlineData("https://FIXTURES.INVALID/catalog.json")]
    [InlineData("catalog.json")]
    public void RejectsUnsafeRemoteUrls(string url)
    {
        Assert.Throws<ArgumentException>(
            () => CatalogSourceConfiguration.Remote(new Uri(url, UriKind.RelativeOrAbsolute), CatalogSignaturePolicy.Optional, []));
    }

    [Fact]
    public void LimitsTheRemoteUrlLength()
    {
        const string prefix = "https://catalog.example.test/";
        var longest = new Uri(prefix + new string('a', CatalogLimits.MaxUrlLength - prefix.Length));
        var tooLong = new Uri(prefix + new string('a', CatalogLimits.MaxUrlLength - prefix.Length + 1));

        Assert.Equal(CatalogLimits.MaxUrlLength, longest.AbsoluteUri.Length);
        Assert.Equal(CatalogSourceKind.Remote, CatalogSourceConfiguration.ForAddress(longest).Kind);
        Assert.Throws<ArgumentException>(() => CatalogSourceConfiguration.ForAddress(tooLong));
        Assert.Throws<ArgumentNullException>(() => CatalogSourceConfiguration.ForAddress(null!));
        Assert.Throws<ArgumentNullException>(() => CatalogSourceConfiguration.Remote(null!, CatalogSignaturePolicy.Optional, []));
        Assert.Throws<ArgumentNullException>(() => CatalogSourceConfiguration.Remote(longest, CatalogSignaturePolicy.Optional, null!));
    }

    [Fact]
    public void ADevelopmentFixtureIsServedFromTheReservedHost()
    {
        var directory = TestFixtures.FixtureDirectory + Path.DirectorySeparatorChar;

        var source = CatalogSourceConfiguration.DevelopmentFixture(directory);

        Assert.Equal(CatalogSourceKind.DevelopmentFixture, source.Kind);
        Assert.Equal(FixtureCatalogHandler.CatalogUri, source.CatalogUri);
        Assert.Equal(TestFixtures.FixtureDirectory, source.FixtureDirectory);
        Assert.Equal(new CatalogSourceInfo(CatalogSourceKind.DevelopmentFixture, "fixtures.invalid"), source.Info);
        Assert.Equal(CatalogTrust.DevelopmentFixture, source.Info.Trust);
    }

    [Fact]
    public void ADevelopmentFixturePathIsNormalized()
    {
        var root = Path.GetPathRoot(TestFixtures.FixtureDirectory)!;
        var directory = Path.Combine(root, "launcher-fixtures", "nested", "..", "catalog");

        var source = CatalogSourceConfiguration.DevelopmentFixture(directory);

        Assert.Equal(Path.Combine(root, "launcher-fixtures", "catalog"), source.FixtureDirectory);
    }

    [Theory]
    [InlineData("fixtures")]
    [InlineData("C:fixtures")]
    [InlineData("\\fixtures")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void ADevelopmentFixtureNeedsAFullyQualifiedPath(string? directory)
    {
        Assert.ThrowsAny<ArgumentException>(() => CatalogSourceConfiguration.DevelopmentFixture(directory!));
    }
}
