using Launcher.Core.Launching;

namespace Launcher.Core.Tests.Launching;

/// <summary>The launcher-owned app IDs, the Steam argument allow-list and the launch method (ADR 0012).</summary>
public sealed class SteamLaunchRulesTests
{
    [Fact]
    public void OnlyTheLibraryGamesHaveAppIdsAndTheyAreTheOnesDiscoveryUses()
    {
        Assert.Equal("1092790", SteamApps.GetAppId("inscryption"));
        Assert.Equal("1147560", SteamApps.GetAppId("skul"));
        Assert.Null(SteamApps.GetAppId("shadow-tower-abyss"));
        Assert.Null(SteamApps.GetAppId("cloverpit"));
        Assert.Null(SteamApps.GetAppId(null));
        Assert.Null(SteamApps.GetAppId("Inscryption"));
        Assert.All(SteamApps.LibraryGames.Keys, appId => Assert.True(SteamApps.IsValidAppId(appId)));
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("1092790", true)]
    [InlineData("4294967295", true)]
    [InlineData("12345678901", false)]
    [InlineData("0", false)]
    [InlineData("01092790", false)]
    [InlineData("-1", false)]
    [InlineData("1092790 ", false)]
    [InlineData("١٢٣", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AnAppIdIsADecimalNumberWithoutALeadingZero(string? appId, bool valid)
    {
        Assert.Equal(valid, SteamApps.IsValidAppId(appId));
    }

    [Theory]
    [InlineData("-windowed")]
    [InlineData("-screen-width")]
    [InlineData("1920")]
    [InlineData("--mode=fast,quiet")]
    [InlineData(@"C:\Saves\Slot1")]
    [InlineData("+set")]
    [InlineData("user@host#1%")]
    public void ArgumentsMadeOfAllowedCharactersPass(string argument)
    {
        Assert.True(SteamLaunchArgumentRules.IsValid(argument));
    }

    [Theory]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("tab\there")]
    [InlineData("\"quoted\"")]
    [InlineData("'single'")]
    [InlineData("a&b")]
    [InlineData("a|b")]
    [InlineData("a^b")]
    [InlineData("<in>")]
    [InlineData("a;b")]
    [InlineData("$(x)")]
    [InlineData("`x`")]
    [InlineData("!x")]
    [InlineData("ünïcödé")]
    [InlineData("-applaunch")]
    [InlineData("-AppLaunch")]
    [InlineData("steam://open/console")]
    [InlineData("STEAM:x")]
    [InlineData(null)]
    public void EverythingElseIsRefused(string? argument)
    {
        Assert.False(SteamLaunchArgumentRules.IsValid(argument));
    }

    [Fact]
    public void CountAndLengthAreBounded()
    {
        Assert.True(SteamLaunchArgumentRules.IsValid(new string('a', 256)));
        Assert.False(SteamLaunchArgumentRules.IsValid(new string('a', 257)));
        Assert.True(SteamLaunchArgumentRules.AreValid([.. Enumerable.Repeat("-a", 16)]));
        Assert.False(SteamLaunchArgumentRules.AreValid([.. Enumerable.Repeat("-a", 17)]));
        Assert.True(SteamLaunchArgumentRules.AreValid([]));
        Assert.False(SteamLaunchArgumentRules.AreValid(null));
    }

    [Fact]
    public void AProfileIsCheckedAgainstTheSteamListOnlyWhenItLaunchesThroughSteam()
    {
        string[] arguments = ["two words"];

        Assert.Equal(GameLaunchError.None, GameLaunchProfileRules.Validate(new GameLaunchProfile("skul", arguments)));
        Assert.Equal(
            GameLaunchError.InvalidSteamArguments,
            GameLaunchProfileRules.Validate(new GameLaunchProfile("skul", arguments, method: LaunchMethod.Steam)));
        Assert.Equal(
            GameLaunchError.None,
            GameLaunchProfileRules.Validate(new GameLaunchProfile("skul", ["-windowed"], @"C:\Games\Skul", method: LaunchMethod.Steam)));
        Assert.Equal(GameLaunchError.InvalidProfile, GameLaunchProfileRules.Validate(new GameLaunchProfile("skul", method: (LaunchMethod)3)));
        // ADR 0014: PCSX2 is a defined method, but not one a Windows game allows.
        Assert.Equal(GameLaunchError.LaunchMethodNotSupported, GameLaunchProfileRules.Validate(new GameLaunchProfile("skul", method: LaunchMethod.Pcsx2)));
    }

    [Fact]
    public void TheLaunchMethodIsPartOfTheProfileAndDirectByDefault()
    {
        var direct = new GameLaunchProfile("skul", ["-windowed"]);
        var steam = new GameLaunchProfile("skul", ["-windowed"], method: LaunchMethod.Steam);

        Assert.Equal(LaunchMethod.Direct, GameLaunchProfile.CreateDefault("skul").Method);
        Assert.NotEqual(direct, steam);
        Assert.Equal(steam, new GameLaunchProfile("skul", ["-windowed"], method: LaunchMethod.Steam));
        Assert.Equal(steam.GetHashCode(), new GameLaunchProfile("skul", ["-windowed"], method: LaunchMethod.Steam).GetHashCode());
    }

    [Fact]
    public void ALaunchHandedToSteamTracksNothingUnlessInstancesAreRunning()
    {
        var handedOff = GameRunStatus.Stopped.BeginLaunch().LaunchHandedOff();

        Assert.Equal(GameRunState.HandedOff, handedOff.State);
        Assert.Equal(0, handedOff.RunningInstances);
        Assert.Equal(GameLaunchError.None, handedOff.Error);
        Assert.Equal(GameRunState.Starting, handedOff.BeginLaunch().State);

        var withRunning = GameRunStatus.Stopped.BeginLaunch().ProcessStarted().BeginLaunch().LaunchHandedOff();
        Assert.Equal(GameRunState.Running, withRunning.State);
        Assert.Equal(1, withRunning.RunningInstances);
    }
}
