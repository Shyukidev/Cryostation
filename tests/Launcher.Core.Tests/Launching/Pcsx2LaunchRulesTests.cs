using Launcher.Core.Launching;

namespace Launcher.Core.Tests.Launching;

/// <summary>ADR 0014: the launch table, the disc image path rules, the PCSX2 argument vector and the PCSX2 profile rules.</summary>
public sealed class Pcsx2LaunchRulesTests
{
    private const string Image = @"E:\PS2\Shadow Tower Abyss [EN].chd";
    private const string Emulator = @"C:\Emulators\PCSX2\pcsx2-qt.exe";

    [Fact]
    public void OnlyShadowTowerAbyssIsAPs2GameAndItAllowsOnlyPcsx2()
    {
        Assert.Equal(["inscryption", "shadow-tower-abyss", "skul"], EmulatedGames.LaunchableGameIds);
        Assert.Equal([LaunchMethod.Pcsx2], EmulatedGames.GetAllowedMethods("shadow-tower-abyss"));
        Assert.Equal([LaunchMethod.Direct, LaunchMethod.Steam], EmulatedGames.GetAllowedMethods("inscryption"));
        Assert.Equal([LaunchMethod.Direct, LaunchMethod.Steam], EmulatedGames.GetAllowedMethods("skul"));
        Assert.Empty(EmulatedGames.GetAllowedMethods("unknown-game"));
        Assert.Empty(EmulatedGames.GetAllowedMethods(null));

        Assert.True(EmulatedGames.UsesDiscImage("shadow-tower-abyss"));
        Assert.False(EmulatedGames.UsesDiscImage("skul"));
        Assert.False(EmulatedGames.UsesDiscImage("Shadow-Tower-Abyss"));
        Assert.Equal(GamePlatform.PlayStation2, EmulatedGames.GetPlatform("shadow-tower-abyss"));
        Assert.Equal(GamePlatform.Windows, EmulatedGames.GetPlatform("inscryption"));
        Assert.Null(EmulatedGames.GetPlatform("unknown-game"));

        Assert.False(EmulatedGames.IsMethodAllowed("shadow-tower-abyss", LaunchMethod.Direct));
        Assert.False(EmulatedGames.IsMethodAllowed("shadow-tower-abyss", LaunchMethod.Steam));
        Assert.False(EmulatedGames.IsMethodAllowed("skul", LaunchMethod.Pcsx2));
        Assert.False(EmulatedGames.IsMethodAllowed("unknown-game", LaunchMethod.Direct));
        Assert.False(EmulatedGames.IsLaunchable("unknown-game"));

        Assert.Equal(LaunchMethod.Pcsx2, EmulatedGames.GetDefaultMethod("shadow-tower-abyss"));
        Assert.Equal(LaunchMethod.Direct, EmulatedGames.GetDefaultMethod("skul"));
        Assert.Equal(LaunchMethod.Direct, EmulatedGames.GetDefaultMethod("unknown-game"));
    }

    [Fact]
    public void TheLaunchTableCannotBeChangedThroughItsLists()
    {
        var methods = EmulatedGames.GetAllowedMethods("shadow-tower-abyss");

        Assert.Throws<NotSupportedException>(() => ((IList<LaunchMethod>)methods)[0] = LaunchMethod.Direct);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)EmulatedGames.LaunchableGameIds).Add("evil"));
        Assert.Throws<NotSupportedException>(() => ((IList<string>)DiscImagePathRules.AllowedExtensions)[0] = ".cue");
        Assert.Equal([LaunchMethod.Pcsx2], EmulatedGames.GetAllowedMethods("shadow-tower-abyss"));
    }

    [Theory]
    [InlineData(@"E:\PS2\game.chd")]
    [InlineData(@"E:\PS2\game.CHD")]
    [InlineData(@"E:\PS2\game.iso")]
    [InlineData(@"E:\PS2\Game.ISO")]
    [InlineData(@"E:\PS2 Games\Shadow Tower Abyss [EN] (v1.1).chd")]
    [InlineData(@"E:\Spiele\Schatten ü ✓ 😀\game.iso")]
    [InlineData(@"E:\PS2\-starts-with-dash.chd")]
    [InlineData(@"E:\game.chd")]
    public void LocalChdAndIsoImagesAreAllowed(string path)
    {
        Assert.Equal(GameLaunchError.None, DiscImagePathRules.Check(path));
    }

    [Theory]
    [InlineData(@"E:\PS2\game.cue")]
    [InlineData(@"E:\PS2\game.bin")]
    [InlineData(@"E:\PS2\game.elf")]
    [InlineData(@"E:\PS2\game.ELF")]
    [InlineData(@"E:\PS2\game.gz")]
    [InlineData(@"E:\PS2\game.iso.gz")]
    [InlineData(@"E:\PS2\game.cso")]
    [InlineData(@"E:\PS2\game.zso")]
    [InlineData(@"E:\PS2\game.mdf")]
    [InlineData(@"E:\PS2\game.exe")]
    [InlineData(@"E:\PS2\game.chd.exe")]
    [InlineData(@"E:\PS2\game")]
    [InlineData(@"E:\PS2\.chd")]
    [InlineData(@"E:\PS2\.iso")]
    [InlineData(@"E:\PS2\gamechd")]
    public void OtherImageTypesAreUnsupported(string path)
    {
        Assert.Equal(GameLaunchError.UnsupportedDiscImageType, DiscImagePathRules.Check(path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("game.chd")]
    [InlineData(@"PS2\game.chd")]
    [InlineData(@"\PS2\game.chd")]
    [InlineData(@"E:game.chd")]
    [InlineData(@"E:/PS2/game.chd")]
    [InlineData(@"\\server\share\game.chd")]
    [InlineData(@"\\?\E:\PS2\game.chd")]
    [InlineData(@"\\.\E:\PS2\game.chd")]
    [InlineData(@"\??\E:\PS2\game.chd")]
    [InlineData(@"\\?\UNC\server\share\game.chd")]
    [InlineData(@"E:\PS2\..\game.chd")]
    [InlineData(@"E:\PS2\.\game.chd")]
    [InlineData(@"E:\PS2\\game.chd")]
    [InlineData(@"E:\PS2\game.chd:stream")]
    [InlineData(@"E:\PS2\game.chd::$DATA")]
    [InlineData(@"E:\PS2.\game.chd")]
    [InlineData(@"E:\PS2 \game.chd")]
    [InlineData(@"E:\PS2\game.chd.")]
    [InlineData(@"E:\PS2\game.chd ")]
    [InlineData(@"E:\NUL\game.chd")]
    [InlineData(@"E:\PS2\CON.chd")]
    [InlineData(@"E:\PS2\com1.iso")]
    [InlineData(@"E:\PS2\LPT9.chd")]
    [InlineData(@"E:\PS2\ga*me.chd")]
    [InlineData(@"E:\PS2\ga?me.chd")]
    [InlineData(@"E:\PS2\ga""me.chd")]
    [InlineData(@"E:\PS2\ga|me.chd")]
    [InlineData("E:\\PS2\\ga\u0001me.chd")]
    [InlineData(@"E:\")]
    [InlineData(@"-E:\PS2\game.chd")]
    [InlineData(@"--")]
    [InlineData(@"-fullscreen")]
    [InlineData(@"-elf E:\PS2\game.chd")]
    public void NonCanonicalOrOptionLikePathsAreInvalid(string? path)
    {
        Assert.Equal(GameLaunchError.InvalidDiscImagePath, DiscImagePathRules.Check(path));
    }

    [Fact]
    public void ThePathLengthIsLimitedToMaxPath()
    {
        var prefix = @"E:\" + new string('a', 200) + @"\";
        var longest = prefix + new string('b', DiscImagePathRules.MaxPathLength - prefix.Length - 4) + ".chd";

        Assert.Equal(259, longest.Length);
        Assert.Equal(GameLaunchError.None, DiscImagePathRules.Check(longest));
        Assert.Equal(GameLaunchError.InvalidDiscImagePath, DiscImagePathRules.Check(longest[..^4] + "b.chd"));
    }

    [Theory]
    [InlineData("-x", true)]
    [InlineData("--", true)]
    [InlineData("-", true)]
    [InlineData(@"E:\-x.chd", false)]
    [InlineData("x-", false)]
    [InlineData("", false)]
    public void APathThatBeginsWithADashLooksLikeAnOption(string path, bool expected)
    {
        Assert.Equal(expected, DiscImagePathRules.BeginsLikeAnOption(path));
    }

    [Theory]
    [InlineData(false, false, new[] { "--", Image })]
    [InlineData(false, true, new[] { "-batch", "--", Image })]
    [InlineData(true, false, new[] { "-fullscreen", "--", Image })]
    [InlineData(true, true, new[] { "-fullscreen", "-batch", "--", Image })]
    public void TheArgumentVectorIsExactlyTheTogglesThenTheEndOfOptionsThenTheImage(bool fullscreen, bool exitWithGame, string[] expected)
    {
        var arguments = Pcsx2LaunchArguments.Build(fullscreen, exitWithGame, Image);

        Assert.Equal(expected, arguments);
        Assert.Equal(Image, arguments[^1]);
        Assert.Equal("--", arguments[^2]);
        Assert.Single(arguments, argument => argument == "--");
        Assert.All(arguments.Take(arguments.Count - 1), argument => Assert.Contains(argument, new[] { "-fullscreen", "-batch", "--" }));
    }

    [Fact]
    public void TheVectorNeverCarriesAnythingElseAndCannotBeChanged()
    {
        var arguments = Pcsx2LaunchArguments.Build(true, true, Image);
        string[] forbidden =
        [
            "-datapath", "-portable", "-elf", "-bios", "-disc", "-statefile", "-state", "-gameargs", "-logfile",
            "-nogui", "-bigpicture", "-fastboot", "-slowboot", "-debugger", "-setupwizard", "-testconfig",
            "-help", "--help", "-version", "-nofullscreen"
        ];

        Assert.Empty(arguments.Intersect(forbidden, StringComparer.OrdinalIgnoreCase));
        Assert.Throws<NotSupportedException>(() => ((IList<string>)arguments).Add("-nogui"));
        Assert.Equal(4, arguments.Count);
    }

    [Theory]
    [InlineData(@"-E:\PS2\game.chd")]
    [InlineData("--")]
    [InlineData("-batch")]
    [InlineData(@"E:\PS2\game.cue")]
    [InlineData(@"\\server\share\game.chd")]
    [InlineData(@"E:\PS2\game.chd:stream")]
    [InlineData("game.chd")]
    [InlineData("")]
    public void AnImageThatBreaksThePathRulesNeverReachesTheVector(string path)
    {
        Assert.Throws<ArgumentException>(() => Pcsx2LaunchArguments.Build(false, true, path));
        Assert.Throws<ArgumentNullException>(() => Pcsx2LaunchArguments.Build(false, true, null!));
    }

    [Theory]
    [InlineData(@"C:\Emulators\PCSX2\pcsx2-qt.exe", GameLaunchError.None)]
    [InlineData(@"C:\Emulators\PCSX2\PCSX2-QT.EXE", GameLaunchError.None)]
    [InlineData(@"D:\PCSX2\pcsx2-qt.exe", GameLaunchError.None)]
    [InlineData(@"D:\pcsx2-qt.exe", GameLaunchError.EmulatorNotAllowed)]
    [InlineData(@"c:\PCSX2-QT.EXE", GameLaunchError.EmulatorNotAllowed)]
    [InlineData(@"C:\Emulators\PCSX2\pcsx2.exe", GameLaunchError.EmulatorNotAllowed)]
    [InlineData(@"C:\Emulators\PCSX2\pcsx2-qtx.exe", GameLaunchError.EmulatorNotAllowed)]
    [InlineData(@"C:\Emulators\PCSX2\xpcsx2-qt.exe", GameLaunchError.EmulatorNotAllowed)]
    [InlineData(@"C:\Windows\System32\cmd.exe", GameLaunchError.EmulatorNotAllowed)]
    [InlineData(@"C:\Emulators\PCSX2\pcsx2-qt.exe.lnk", GameLaunchError.EmulatorNotAllowed)]
    [InlineData(@"C:\Emulators\PCSX2\pcsx2-qt", GameLaunchError.EmulatorNotAllowed)]
    [InlineData(@"\\server\share\pcsx2-qt.exe", GameLaunchError.EmulatorNotAllowed)]
    [InlineData(@"\\?\C:\PCSX2\pcsx2-qt.exe", GameLaunchError.EmulatorNotAllowed)]
    [InlineData(@"C:\PCSX2\..\pcsx2-qt.exe", GameLaunchError.EmulatorNotAllowed)]
    [InlineData(@"C:\PCSX2\pcsx2-qt.exe:stream", GameLaunchError.EmulatorNotAllowed)]
    [InlineData(@"C:\PCSX2\pcsx2-qt.exe.", GameLaunchError.EmulatorNotAllowed)]
    [InlineData(@"pcsx2-qt.exe", GameLaunchError.EmulatorNotAllowed)]
    [InlineData(null, GameLaunchError.EmulatorNotAllowed)]
    public void OnlyACanonicalLocalPcsx2QtExeIsAccepted(string? path, GameLaunchError expected)
    {
        Assert.Equal(expected, Pcsx2LaunchArguments.CheckExecutablePath(path));
    }

    [Fact]
    public void ThePs2DefaultProfileIsPcsx2WithoutAProgramWithoutFullScreenAndClosingWithTheGame()
    {
        var profile = GameLaunchProfile.CreateDefault("shadow-tower-abyss");

        Assert.Equal(LaunchMethod.Pcsx2, profile.Method);
        Assert.Null(profile.EmulatorExecutablePath);
        Assert.False(profile.StartFullscreen);
        Assert.True(profile.ExitWithGame);
        Assert.Empty(profile.Arguments);
        Assert.Null(profile.WorkingDirectory);
        Assert.False(profile.AllowMultipleInstances);
        Assert.Equal(GameLaunchError.None, GameLaunchProfileRules.Validate(profile));
        Assert.Equal(LaunchMethod.Direct, GameLaunchProfile.CreateDefault("skul").Method);
    }

    [Fact]
    public void Pcsx2ProfilesAllowOnlyTheProgramAndTheTwoToggles()
    {
        Assert.Equal(GameLaunchError.None, Validate(new GameLaunchProfile("shadow-tower-abyss", method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator, startFullscreen: true, exitWithGame: false)));
        Assert.Equal(GameLaunchError.InvalidProfile, Validate(new GameLaunchProfile("shadow-tower-abyss", ["-nogui"], method: LaunchMethod.Pcsx2)));
        Assert.Equal(GameLaunchError.InvalidProfile, Validate(new GameLaunchProfile("shadow-tower-abyss", [""], method: LaunchMethod.Pcsx2)));
        Assert.Equal(GameLaunchError.InvalidProfile, Validate(new GameLaunchProfile("shadow-tower-abyss", workingDirectory: @"C:\Emulators", method: LaunchMethod.Pcsx2)));
        Assert.Equal(GameLaunchError.InvalidProfile, Validate(new GameLaunchProfile("shadow-tower-abyss", allowMultipleInstances: true, method: LaunchMethod.Pcsx2)));
        Assert.Equal(GameLaunchError.EmulatorNotAllowed, Validate(new GameLaunchProfile("shadow-tower-abyss", method: LaunchMethod.Pcsx2, emulatorExecutablePath: @"C:\Windows\System32\cmd.exe")));
        Assert.Equal(GameLaunchError.EmulatorNotAllowed, Validate(new GameLaunchProfile("shadow-tower-abyss", method: LaunchMethod.Pcsx2, emulatorExecutablePath: @"\\server\share\pcsx2-qt.exe")));
    }

    [Fact]
    public void EachGameTakesOnlyItsOwnMethodsAndTheEmulatorFieldsBelongToPcsx2Only()
    {
        Assert.Equal(GameLaunchError.LaunchMethodNotSupported, Validate(new GameLaunchProfile("shadow-tower-abyss")));
        Assert.Equal(GameLaunchError.LaunchMethodNotSupported, Validate(new GameLaunchProfile("shadow-tower-abyss", method: LaunchMethod.Steam)));
        Assert.Equal(GameLaunchError.LaunchMethodNotSupported, Validate(new GameLaunchProfile("skul", method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator)));
        Assert.Equal(GameLaunchError.LaunchMethodNotSupported, Validate(new GameLaunchProfile("inscryption", method: LaunchMethod.Pcsx2)));
        Assert.Equal(GameLaunchError.InvalidProfile, Validate(new GameLaunchProfile("skul", emulatorExecutablePath: Emulator)));
        Assert.Equal(GameLaunchError.InvalidProfile, Validate(new GameLaunchProfile("skul", startFullscreen: true)));
        Assert.Equal(GameLaunchError.InvalidProfile, Validate(new GameLaunchProfile("skul", exitWithGame: false, method: LaunchMethod.Steam)));
        Assert.Equal(GameLaunchError.UnknownGame, Validate(new GameLaunchProfile("Shadow Tower", method: LaunchMethod.Pcsx2)));
    }

    [Fact]
    public void TheEmulatorFieldsArePartOfTheProfilesEquality()
    {
        var profile = new GameLaunchProfile("shadow-tower-abyss", method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator);

        Assert.Equal(profile, new GameLaunchProfile("shadow-tower-abyss", method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator));
        Assert.Equal(profile.GetHashCode(), new GameLaunchProfile("shadow-tower-abyss", method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator).GetHashCode());
        Assert.NotEqual(profile, new GameLaunchProfile("shadow-tower-abyss", method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator.ToUpperInvariant()));
        Assert.NotEqual(profile, new GameLaunchProfile("shadow-tower-abyss", method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator, startFullscreen: true));
        Assert.NotEqual(profile, new GameLaunchProfile("shadow-tower-abyss", method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator, exitWithGame: false));
        Assert.NotEqual(profile, new GameLaunchProfile("shadow-tower-abyss", method: LaunchMethod.Pcsx2));
    }

    [Fact]
    public void AnInstallationHasEitherAnExecutableOrADiscImage()
    {
        var installation = new GameInstallation("shadow-tower-abyss", @"E:\PS2", GameInstallationOrigin.Manual, true, discImagePath: Image);

        Assert.Equal(Image, installation.DiscImagePath);
        Assert.Null(installation.ExecutablePath);
        Assert.Equal(GameExecutableSource.None, installation.ExecutableSource);
        Assert.Null(new GameInstallation("skul", @"E:\Skul", GameInstallationOrigin.Manual, true).DiscImagePath);
        Assert.Throws<ArgumentException>(() => new GameInstallation("shadow-tower-abyss", @"E:\PS2", GameInstallationOrigin.Manual, true, discImagePath: "game.chd"));
        Assert.Throws<ArgumentException>(() => new GameInstallation("shadow-tower-abyss", @"E:\PS2", GameInstallationOrigin.Manual, true, @"E:\PS2\x.exe", discImagePath: Image));
    }

    private static GameLaunchError Validate(GameLaunchProfile profile) => GameLaunchProfileRules.Validate(profile);
}
