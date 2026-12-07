namespace Launcher.Installers.Tests;

public sealed class BepInExLoaderReleaseTests
{
    [Theory]
    [InlineData("inscryption", BepInExLoaderArchitecture.X86)]
    [InlineData("skul", BepInExLoaderArchitecture.X64)]
    public void ArchitectureForGameMatchesTheVerifiedSupportedExecutable(
        string gameId,
        BepInExLoaderArchitecture expected)
    {
        Assert.Equal(expected, BepInExLoaderRelease.ArchitectureForGame(gameId));
    }

    [Theory]
    [InlineData(
        BepInExLoaderArchitecture.X86,
        641457L,
        "a4024dafaca5d3784097e34b3c2921415030c0b461e52f30053ed8914be9622d",
        "BepInEx_win_x86_5.4.23.6.zip")]
    [InlineData(
        BepInExLoaderArchitecture.X64,
        642076L,
        "6c57a714a892efb4e9e1fef63d608a3391f30ec984031c465404e4ee381a0755",
        "BepInEx_win_x64_5.4.23.6.zip")]
    public void ForArchitectureReturnsThePinnedOfficialRelease(
        BepInExLoaderArchitecture architecture,
        long expectedSize,
        string expectedSha256,
        string expectedAsset)
    {
        var release = BepInExLoaderRelease.ForArchitecture(architecture);

        Assert.Equal("5.4.23.6", release.Version);
        Assert.Equal(architecture, release.Architecture);
        Assert.Equal(expectedSize, release.PackageSizeBytes);
        Assert.Equal(expectedSha256, release.PackageSha256);
        Assert.Equal(
            $"https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.6/{expectedAsset}",
            release.DownloadUri.AbsoluteUri);
    }

    [Fact]
    public void ArchitectureForGameRejectsUnsupportedGames()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BepInExLoaderRelease.ArchitectureForGame("shadow-tower-abyss"));
    }

    [Theory]
    [InlineData(
        "a4024dafaca5d3784097e34b3c2921415030c0b461e52f30053ed8914be9622d",
        BepInExLoaderArchitecture.X86)]
    [InlineData(
        "6c57a714a892efb4e9e1fef63d608a3391f30ec984031c465404e4ee381a0755",
        BepInExLoaderArchitecture.X64)]
    public void PackageHashResolvesToItsOriginalOwnershipPolicy(
        string packageSha256,
        BepInExLoaderArchitecture expectedArchitecture)
    {
        var policy = BepInExLoaderRelease.PolicyForPackageSha256(packageSha256);

        Assert.NotNull(policy);
        Assert.Equal(expectedArchitecture, policy.Architecture);
        Assert.Equal(packageSha256, policy.PackageSha256);
    }

    [Fact]
    public void PackageHashDoesNotResolveToAnUnpinnedOwnershipPolicy()
    {
        Assert.Null(BepInExLoaderRelease.PolicyForPackageSha256(new string('0', 64)));
    }
}
