using Launcher.Core.Catalog;

namespace Launcher.Core.Tests;

public sealed class VersionConstraintTests
{
    [Theory]
    [InlineData("*", "0.0.0", true)]
    [InlineData("*", "1.0.0-alpha", true)]
    [InlineData("1.2.3", "1.2.3", true)]
    [InlineData("1.2.3", "1.2.3+build", true)]
    [InlineData("1.2.3", "1.2.4", false)]
    [InlineData("1.2.3-rc.1", "1.2.3-rc.1", true)]
    [InlineData("1.2.3-rc.1", "1.2.3", false)]
    [InlineData(">=1.0.0", "1.0.0", true)]
    [InlineData(">=1.0.0", "0.9.9", false)]
    [InlineData(">1.0.0", "1.0.0", false)]
    [InlineData(">1.0.0", "1.0.1", true)]
    [InlineData("<=2.0.0", "2.0.0", true)]
    [InlineData("<2.0.0", "2.0.0", false)]
    [InlineData("<2.0.0", "2.0.0-rc.1", true)]
    [InlineData(">=1.0.0 <2.0.0", "1.5.0", true)]
    [InlineData(">=1.0.0 <2.0.0", "2.0.0", false)]
    [InlineData(">=1.0.0 <2.0.0", "0.9.0", false)]
    [InlineData("<2.0.0 >=1.0.0", "1.0.0", true)]
    [InlineData(">=1.0.0 <=1.0.0", "1.0.0", true)]
    [InlineData(">=1.0.0-beta.2 <1.0.0", "1.0.0-beta.10", true)]
    public void MatchesVersionsBySemVerPrecedence(string constraintText, string versionText, bool expected)
    {
        Assert.True(VersionConstraint.TryParse(constraintText, out var constraint));
        Assert.Equal(expected, constraint.IsSatisfiedBy(SemanticVersion.Parse(versionText)));
        Assert.Equal(constraintText, constraint.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("**")]
    [InlineData("x")]
    [InlineData("1.x")]
    [InlineData("^1.0.0")]
    [InlineData("~1.0.0")]
    [InlineData("=1.0.0")]
    [InlineData("==1.0.0")]
    [InlineData("1.0.0+build")]
    [InlineData(">=1.0.0+build")]
    [InlineData(">= 1.0.0")]
    [InlineData(">=1.0.0  <2.0.0")]
    [InlineData(" >=1.0.0")]
    [InlineData(">=1.0.0 ")]
    [InlineData(">=1.0.0,<2.0.0")]
    [InlineData(">=1.0.0 || <0.5.0")]
    [InlineData(">=1.0.0 >=1.5.0")]
    [InlineData("<2.0.0 <3.0.0")]
    [InlineData(">=1.0.0 <2.0.0 <3.0.0")]
    [InlineData(">2.0.0 <1.0.0")]
    [InlineData(">1.0.0 <1.0.0")]
    [InlineData(">=1.0.0 <1.0.0")]
    [InlineData(">1.0.0 <=1.0.0")]
    [InlineData(">=v1.0.0")]
    [InlineData("1.0.0 <2.0.0")]
    [InlineData("*  ")]
    public void RejectsUnsupportedOrUnsatisfiableConstraints(string text)
    {
        Assert.False(VersionConstraint.TryParse(text, out var constraint));
        Assert.Null(constraint);
        Assert.Throws<FormatException>(() => VersionConstraint.Parse(text));
    }

    [Fact]
    public void ExposesParsedBounds()
    {
        var range = VersionConstraint.Parse(">1.0.0 <=2.0.0");

        Assert.False(range.IsAny);
        Assert.Null(range.Exact);
        Assert.Equal(SemanticVersion.Parse("1.0.0"), range.Minimum);
        Assert.False(range.MinimumInclusive);
        Assert.Equal(SemanticVersion.Parse("2.0.0"), range.Maximum);
        Assert.True(range.MaximumInclusive);

        Assert.Same(VersionConstraint.Any, VersionConstraint.Parse("*"));
        Assert.True(VersionConstraint.Any.IsAny);
        Assert.Equal(SemanticVersion.Parse("1.2.3"), VersionConstraint.Parse("1.2.3").Exact);
    }

    [Fact]
    public void AcceptsTheLongestValidConstraintAndRejectsLonger()
    {
        var version = "1.0.0-" + new string('a', SemanticVersion.MaxLength - 6);
        var longest = $">={version} <={version}";

        Assert.Equal(VersionConstraint.MaxLength, longest.Length);
        Assert.True(VersionConstraint.TryParse(longest, out _));
        Assert.False(VersionConstraint.TryParse(longest + "0", out _));
        Assert.False(VersionConstraint.TryParse(null, out _));
    }
}
