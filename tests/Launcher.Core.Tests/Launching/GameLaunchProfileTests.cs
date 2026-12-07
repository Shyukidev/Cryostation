using Launcher.Core.Launching;

namespace Launcher.Core.Tests.Launching;

public sealed class GameLaunchProfileTests
{
    [Fact]
    public void TheDefaultProfileHasNoArgumentsTheExecutableFolderAndOneInstance()
    {
        var profile = GameLaunchProfile.CreateDefault("skul");

        Assert.Equal("skul", profile.GameId);
        Assert.Empty(profile.Arguments);
        Assert.Null(profile.WorkingDirectory);
        Assert.False(profile.AllowMultipleInstances);
        Assert.Equal(GameLaunchError.None, GameLaunchProfileRules.Validate(profile));
    }

    [Fact]
    public void ArgumentsAreCopiedSoLaterChangesToTheSourceHaveNoEffect()
    {
        var source = new List<string> { "-a", "b" };
        var profile = new GameLaunchProfile("skul", source);

        source[0] = "changed";
        source.Add("extra");

        Assert.Equal(["-a", "b"], profile.Arguments);
    }

    [Fact]
    public void EqualityComparesArgumentSequencesOrdinally()
    {
        var first = new GameLaunchProfile("skul", ["-a", ""], @"C:\Games\Skul", allowMultipleInstances: true);
        var same = new GameLaunchProfile("skul", ["-a", ""], @"C:\Games\Skul", allowMultipleInstances: true);

        Assert.Equal(first, same);
        Assert.Equal(first.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(first, new GameLaunchProfile("skul", ["-A", ""], @"C:\Games\Skul", allowMultipleInstances: true));
        Assert.NotEqual(first, new GameLaunchProfile("skul", ["", "-a"], @"C:\Games\Skul", allowMultipleInstances: true));
        Assert.NotEqual(first, new GameLaunchProfile("skul", ["-a", ""], @"C:\Games\skul", allowMultipleInstances: true));
        Assert.NotEqual(first, new GameLaunchProfile("skul", ["-a", ""], @"C:\Games\Skul"));
        Assert.NotEqual(first, new GameLaunchProfile("inscryption", ["-a", ""], @"C:\Games\Skul", allowMultipleInstances: true));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("with spaces")]
    [InlineData("\"quoted\"")]
    [InlineData("trailing\\")]
    [InlineData("tab\tseparated")]
    [InlineData("& ^ > < | %PATH% $() !x! `id`")]
    [InlineData("ünïcödé 日本語 \U0001F3AE")]
    public void AcceptsArgumentsThatCanBePassedExactly(string argument)
    {
        Assert.True(GameLaunchProfileRules.IsValidArgument(argument));
        Assert.Equal(GameLaunchError.None, GameLaunchProfileRules.Validate(new GameLaunchProfile("skul", [argument])));
    }

    [Theory]
    [InlineData("nul\0char")]
    [InlineData("line\nbreak")]
    [InlineData("carriage\rreturn")]
    [InlineData("escape\u001B[31m")]
    [InlineData("delete\u007F")]
    [InlineData("c1\u0085")]
    public void RejectsControlCharacters(string argument)
    {
        Assert.False(GameLaunchProfileRules.IsValidArgument(argument));
        Assert.Equal(GameLaunchError.InvalidArguments, GameLaunchProfileRules.Validate(new GameLaunchProfile("skul", [argument])));
    }

    [Fact]
    public void RejectsUnpairedSurrogates()
    {
        // Attribute data cannot carry lone surrogates, so these are built in code.
        string[] arguments = ["lone" + '\uD800' + "high", "lone" + '\uDC00' + "low", "trailing" + '\uD83C', '\uDFAE' + "reversed" + '\uD83C'];
        foreach (var argument in arguments)
        {
            Assert.False(GameLaunchProfileRules.IsValidArgument(argument));
            Assert.Equal(GameLaunchError.InvalidArguments, GameLaunchProfileRules.Validate(new GameLaunchProfile("skul", [argument])));
        }
    }

    [Fact]
    public void EnforcesArgumentCountAndLengthBounds()
    {
        var atLimit = Enumerable.Repeat(new string('a', GameLaunchProfileRules.MaxArgumentLength), GameLaunchProfileRules.MaxArguments).ToArray();
        Assert.Equal(GameLaunchError.None, GameLaunchProfileRules.Validate(new GameLaunchProfile("skul", atLimit)));

        var tooMany = Enumerable.Repeat("a", GameLaunchProfileRules.MaxArguments + 1).ToArray();
        Assert.Equal(GameLaunchError.InvalidArguments, GameLaunchProfileRules.Validate(new GameLaunchProfile("skul", tooMany)));

        var tooLong = new string('a', GameLaunchProfileRules.MaxArgumentLength + 1);
        Assert.Equal(GameLaunchError.InvalidArguments, GameLaunchProfileRules.Validate(new GameLaunchProfile("skul", [tooLong])));
    }

    [Fact]
    public void RejectsNullArgumentElements()
    {
        Assert.False(GameLaunchProfileRules.AreValidArguments(null));
        Assert.False(GameLaunchProfileRules.AreValidArguments(["ok", null]));
        Assert.Equal(GameLaunchError.InvalidArguments, GameLaunchProfileRules.Validate(new GameLaunchProfile("skul", ["ok", null!])));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Skul")]
    [InlineData("-skul")]
    [InlineData("skul-")]
    [InlineData("sk--ul")]
    [InlineData("sk_ul")]
    [InlineData("skul ")]
    [InlineData("..\\skul")]
    public void RejectsMalformedGameIds(string gameId)
    {
        Assert.False(GameLaunchProfileRules.IsValidGameId(gameId));
        Assert.Equal(GameLaunchError.UnknownGame, GameLaunchProfileRules.Validate(new GameLaunchProfile(gameId)));
    }

    [Fact]
    public void RejectsGameIdsLongerThanTheLimit()
    {
        Assert.True(GameLaunchProfileRules.IsValidGameId(new string('a', GameLaunchProfileRules.MaxGameIdLength)));
        Assert.False(GameLaunchProfileRules.IsValidGameId(new string('a', GameLaunchProfileRules.MaxGameIdLength + 1)));
    }

    [Theory]
    [InlineData(@"C:\Games\Skul")]
    [InlineData(@"D:\")]
    [InlineData(@"E:\Spiele\Ünïcode Folder")]
    public void AcceptsCanonicalLocalWorkingDirectories(string directory)
    {
        Assert.Equal(GameLaunchError.None, GameLaunchProfileRules.Validate(new GameLaunchProfile("skul", workingDirectory: directory)));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(@"Games\Skul")]
    [InlineData(@"\\server\share\Skul")]
    [InlineData(@"\\?\C:\Games\Skul")]
    [InlineData(@"C:\Games\Skul\")]
    [InlineData(@"C:\Games\..\Skul")]
    [InlineData(@"C:\Games\Skul:stream")]
    [InlineData("C:/Games/Skul")]
    public void RejectsInvalidWorkingDirectories(string directory)
    {
        Assert.Equal(
            GameLaunchError.InvalidWorkingDirectory,
            GameLaunchProfileRules.Validate(new GameLaunchProfile("skul", workingDirectory: directory)));
    }
}
