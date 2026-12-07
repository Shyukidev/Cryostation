using System.Globalization;

namespace Launcher.Catalog.Tests;

public sealed class PackagePathTests
{
    [Theory]
    [MemberData(nameof(PackagePathCorpus.ValidPaths), MemberType = typeof(PackagePathCorpus))]
    public void Accepts_safe_relative_paths(string path)
    {
        Assert.Null(PackagePath.Validate(path));
        Assert.True(PackagePath.IsValid(path));
    }

    [Theory]
    [MemberData(nameof(PackagePathCorpus.InvalidPaths), MemberType = typeof(PackagePathCorpus))]
    public void Rejects_unsafe_paths_with_the_first_failing_rule(string path, string reason)
    {
        Assert.Equal(reason, PackagePath.Validate(path));
        Assert.False(PackagePath.IsValid(path));
    }

    [Fact]
    public void Rejects_null()
    {
        Assert.Equal(PathReasons.Empty, PackagePath.Validate(null));
        Assert.False(PackagePath.IsValid(null));
    }

    [Fact]
    public void Allows_exactly_printable_ascii_without_windows_metacharacters()
    {
        for (var c = '\0'; c < char.MaxValue; c++)
        {
            if (char.IsSurrogate(c))
            {
                continue;
            }

            var expected = c is >= ' ' and <= '~' && !"\\:<>\"|?*".Contains(c);
            Assert.True(expected == PackagePath.IsValid($"a{c}b"), $"U+{(int)c:X4}");
        }
    }

    [Fact]
    public void Builds_case_insensitive_collision_keys()
    {
        Assert.Equal("MODONE/MODONE.DLL", PackagePath.CollisionKey("ModOne/modone.dll"));
        Assert.Equal(PackagePath.CollisionKey("README.txt"), PackagePath.CollisionKey("readme.TXT"));
        Assert.NotEqual(PackagePath.CollisionKey("a/b"), PackagePath.CollisionKey("a/c"));
        Assert.Throws<ArgumentNullException>(() => PackagePath.CollisionKey(null!));
    }

    [Fact]
    public void Ignores_the_current_culture()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");

            Assert.Equal(PathReasons.DeviceName, PackagePath.Validate("conin$"));
            Assert.Equal(PathReasons.DeviceName, PackagePath.Validate("lpt1.ini"));
            Assert.Equal("README.INI", PackagePath.CollisionKey("readme.ini"));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }
}
