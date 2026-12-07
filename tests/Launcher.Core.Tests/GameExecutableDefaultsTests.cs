namespace Launcher.Core.Tests;

public sealed class GameExecutableDefaultsTests
{
    [Theory]
    [InlineData("inscryption", "Inscryption.exe")]
    [InlineData("skul", "Skul.exe")]
    public void KnownGamesHaveAFixedFileNameWithoutAnyDirectory(string gameId, string expected)
    {
        var fileName = GameExecutableDefaults.GetFileName(gameId);

        Assert.Equal(expected, fileName);
        Assert.Equal(Path.GetFileName(fileName), fileName);
    }

    [Theory]
    [InlineData("shadow-tower-abyss")]
    [InlineData("cloverpit")]
    [InlineData("Inscryption")]
    [InlineData("")]
    [InlineData("..\\inscryption")]
    public void OtherGameIdsHaveNoDefault(string gameId)
    {
        Assert.Null(GameExecutableDefaults.GetFileName(gameId));
    }
}

public sealed class GameInstallationExecutableSourceTests
{
    private const string Root = @"C:\Games\Skul";
    private const string Executable = @"C:\Games\Skul\Skul.exe";

    [Fact]
    public void WithoutAnExecutableThereIsNoSource()
    {
        var installation = new GameInstallation("skul", Root, GameInstallationOrigin.Steam, isAvailable: true);

        Assert.Null(installation.ExecutablePath);
        Assert.Equal(GameExecutableSource.None, installation.ExecutableSource);
    }

    [Fact]
    public void AnExecutableWithoutAStatedSourceIsUserSelected()
    {
        var installation = new GameInstallation(
            "skul", Root, GameInstallationOrigin.Manual, isAvailable: true, Executable);

        Assert.Equal(GameExecutableSource.UserSelected, installation.ExecutableSource);
    }

    [Fact]
    public void ADetectedExecutableKeepsItsSource()
    {
        var installation = new GameInstallation(
            "skul", Root, GameInstallationOrigin.Steam, isAvailable: true, Executable, GameExecutableSource.Detected);

        Assert.Equal(GameExecutableSource.Detected, installation.ExecutableSource);
        Assert.Equal(Executable, installation.ExecutablePath);
    }

    [Theory]
    [InlineData(GameExecutableSource.UserSelected)]
    [InlineData(GameExecutableSource.Detected)]
    public void ASourceWithoutAnExecutableIsRejected(GameExecutableSource source)
    {
        Assert.Throws<ArgumentException>(() => new GameInstallation(
            "skul", Root, GameInstallationOrigin.Steam, isAvailable: true, executablePath: null, source));
    }

    [Fact]
    public void ARelativeExecutableIsStillRejected()
    {
        Assert.Throws<ArgumentException>(() => new GameInstallation(
            "skul", Root, GameInstallationOrigin.Steam, isAvailable: true, "Skul.exe", GameExecutableSource.Detected));
    }
}
