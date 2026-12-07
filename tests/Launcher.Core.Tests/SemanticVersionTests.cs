using Launcher.Core.Catalog;

namespace Launcher.Core.Tests;

public sealed class SemanticVersionTests
{
    [Theory]
    [InlineData("0.0.0", 0L, 0L, 0L)]
    [InlineData("1.2.3", 1L, 2L, 3L)]
    [InlineData("10.20.30", 10L, 20L, 30L)]
    [InlineData("1.0.0-alpha", 1L, 0L, 0L)]
    [InlineData("1.0.0-alpha.1", 1L, 0L, 0L)]
    [InlineData("1.0.0-0.3.7", 1L, 0L, 0L)]
    [InlineData("1.0.0-x.7.z.92", 1L, 0L, 0L)]
    [InlineData("1.0.0-x-y-z.--", 1L, 0L, 0L)]
    [InlineData("1.0.0-alpha+001", 1L, 0L, 0L)]
    [InlineData("1.0.0+20130313144700", 1L, 0L, 0L)]
    [InlineData("1.0.0-beta+exp.sha.5114f85", 1L, 0L, 0L)]
    [InlineData("1.0.0+21AF26D3----117B344092BD", 1L, 0L, 0L)]
    [InlineData("1.0.0+0001", 1L, 0L, 0L)]
    [InlineData("9223372036854775807.0.0", long.MaxValue, 0L, 0L)]
    public void ParsesValidVersions(string text, long major, long minor, long patch)
    {
        Assert.True(SemanticVersion.TryParse(text, out var version));
        Assert.Equal(major, version.Major);
        Assert.Equal(minor, version.Minor);
        Assert.Equal(patch, version.Patch);
        Assert.Equal(text, version.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("01.2.3")]
    [InlineData("1.02.3")]
    [InlineData("1.2.03")]
    [InlineData("v1.2.3")]
    [InlineData(" 1.2.3")]
    [InlineData("1.2.3 ")]
    [InlineData("-1.2.3")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3+")]
    [InlineData("1.2.3-01")]
    [InlineData("1.2.3-alpha..1")]
    [InlineData("1.2.3-alpha.")]
    [InlineData("1.2.3+build..1")]
    [InlineData("1.2.3+build+more")]
    [InlineData("1.2.3-alpha_beta")]
    [InlineData("1.2.3-\u00e9")]
    [InlineData("\uff11.2.3")]
    [InlineData("1.2.3\u0000")]
    [InlineData("9223372036854775808.0.0")]
    [InlineData("1.2.-3")]
    [InlineData("1..3")]
    public void RejectsInvalidVersions(string text)
    {
        Assert.False(SemanticVersion.TryParse(text, out var version));
        Assert.Null(version);
        Assert.Throws<FormatException>(() => SemanticVersion.Parse(text));
    }

    [Fact]
    public void RejectsNullAndOverlongVersions()
    {
        Assert.False(SemanticVersion.TryParse(null, out _));
        var overlong = "1.0.0-" + new string('a', SemanticVersion.MaxLength - 5);
        Assert.Equal(SemanticVersion.MaxLength + 1, overlong.Length);
        Assert.False(SemanticVersion.TryParse(overlong, out _));
        Assert.True(SemanticVersion.TryParse(overlong[..^1], out _));
    }

    [Fact]
    public void OrdersBySemVerPrecedence()
    {
        // The example sequence from the SemVer 2.0.0 specification, plus core ordering.
        string[] ordered =
        [
            "1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2",
            "1.0.0-beta.11", "1.0.0-rc.1", "1.0.0", "1.0.1", "1.1.0", "2.0.0", "10.0.0"
        ];

        for (var i = 0; i < ordered.Length - 1; i++)
        {
            var lower = SemanticVersion.Parse(ordered[i]);
            var higher = SemanticVersion.Parse(ordered[i + 1]);
            Assert.True(lower < higher, $"{lower} < {higher}");
            Assert.True(higher > lower, $"{higher} > {lower}");
            Assert.True(lower <= higher, $"{lower} <= {higher}");
            Assert.True(higher >= lower, $"{higher} >= {lower}");
            Assert.True(lower.CompareTo(higher) < 0);
            Assert.True(higher.CompareTo(lower) > 0);
        }
    }

    [Fact]
    public void ComparesNumericPrereleaseIdentifiersBeyondInt64()
    {
        var smaller = SemanticVersion.Parse("1.0.0-99999999999999999999");
        var larger = SemanticVersion.Parse("1.0.0-100000000000000000000");
        var alphanumeric = SemanticVersion.Parse("1.0.0-a");

        Assert.True(smaller < larger);
        Assert.True(larger < alphanumeric);
    }

    [Fact]
    public void IgnoresBuildMetadataForEqualityButPreservesText()
    {
        var first = SemanticVersion.Parse("1.0.0+build.1");
        var second = SemanticVersion.Parse("1.0.0+build.2");

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.Equal(0, first.CompareTo(second));
        Assert.Equal("1.0.0+build.1", first.ToString());
        Assert.Equal("build.2", second.BuildMetadata);
        Assert.NotEqual(SemanticVersion.Parse("1.0.0"), SemanticVersion.Parse("1.0.0-rc.1"));
    }

    [Fact]
    public void ExposesPrereleaseIdentifiers()
    {
        var version = SemanticVersion.Parse("0.3.0-beta.1");

        Assert.True(version.IsPrerelease);
        Assert.Equal(["beta", "1"], version.PrereleaseIdentifiers);
        Assert.False(SemanticVersion.Parse("0.3.0").IsPrerelease);
    }

    [Fact]
    public void NullComparesBelowAnyVersion()
    {
        var version = SemanticVersion.Parse("0.0.0");
        SemanticVersion? missing = null;

        Assert.True(version.CompareTo(null) > 0);
        Assert.True(missing < version);
        Assert.False(version.Equals(missing));
    }
}
