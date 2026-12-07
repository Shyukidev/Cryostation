using Launcher.Core.Launching;

namespace Launcher.Core.Tests.Launching;

public sealed class LaunchPathRulesTests
{
    [Theory]
    [InlineData(@"C:\Games\Skul\Skul.exe")]
    [InlineData(@"d:\games\skul\SKUL.EXE")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Inscryption\Inscryption.exe")]
    [InlineData(@"E:\Ünïcode 日本\game name.v2.exe")]
    [InlineData(@"C:\a\.hidden\Game.exe")]
    public void AcceptsCanonicalLocalExecutables(string path)
    {
        Assert.Equal(GameLaunchError.None, LaunchPathRules.CheckExecutablePath(path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Game.exe")]
    [InlineData(@"Games\Game.exe")]
    [InlineData(@"\Games\Game.exe")]
    [InlineData(@"C:Game.exe")]
    [InlineData(@"C:\")]
    [InlineData(@"\\server\share\Game.exe")]
    [InlineData(@"\\?\C:\Games\Game.exe")]
    [InlineData(@"\\.\C:\Games\Game.exe")]
    [InlineData(@"\??\C:\Games\Game.exe")]
    [InlineData(@"\\?\UNC\server\share\Game.exe")]
    [InlineData(@"\\.\pipe\Game.exe")]
    [InlineData("C:/Games/Game.exe")]
    [InlineData(@"C:\Games/Game.exe")]
    [InlineData(@"C:\Games\\Game.exe")]
    [InlineData(@"C:\Games\.\Game.exe")]
    [InlineData(@"C:\Games\..\Game.exe")]
    [InlineData(@"C:\Games \Game.exe")]
    [InlineData(@"C:\Games.\Game.exe")]
    [InlineData(@"C:\Games\Game.exe.")]
    [InlineData(@"C:\Games\Game.exe ")]
    [InlineData(@"C:\Games\Game.exe:stream")]
    [InlineData(@"C:\Games\Game.exe::$DATA")]
    [InlineData(@"C:\Games:ads\Game.exe")]
    [InlineData(@"C:\Ga*mes\Game.exe")]
    [InlineData(@"C:\Ga?mes\Game.exe")]
    [InlineData("C:\\Ga\"mes\\Game.exe")]
    [InlineData(@"C:\Ga<mes\Game.exe")]
    [InlineData(@"C:\Ga|mes\Game.exe")]
    [InlineData("C:\\Ga\tmes\\Game.exe")]
    [InlineData("C:\\Games\\Ga\0me.exe")]
    [InlineData("1:\\Games\\Game.exe")]
    [InlineData(" C:\\Games\\Game.exe")]
    public void RejectsNonCanonicalOrNonLocalExecutablePaths(string? path)
    {
        Assert.Equal(GameLaunchError.InvalidExecutablePath, LaunchPathRules.CheckExecutablePath(path));
    }

    [Fact]
    public void RejectsUnpairedSurrogatesInPaths()
    {
        // Attribute data cannot carry lone surrogates, so these are built in code.
        Assert.Equal(GameLaunchError.InvalidExecutablePath, LaunchPathRules.CheckExecutablePath(@"C:\Games\Ga" + '\uD800' + "me.exe"));
        Assert.Equal(GameLaunchError.InvalidExecutablePath, LaunchPathRules.CheckExecutablePath(@"C:\Games\" + '\uDC00' + @"\Game.exe"));
        Assert.Equal(GameLaunchError.InvalidWorkingDirectory, LaunchPathRules.CheckWorkingDirectory(@"C:\Games\Dir" + '\uD83C'));
    }

    [Theory]
    [InlineData(@"C:\CON\Game.exe")]
    [InlineData(@"C:\Games\con.exe")]
    [InlineData(@"C:\Games\NUL.exe")]
    [InlineData(@"C:\Games\aux .txt\Game.exe")]
    [InlineData(@"C:\Games\PRN\Game.exe")]
    [InlineData(@"C:\Games\COM1.exe")]
    [InlineData(@"C:\Games\lpt9\Game.exe")]
    [InlineData(@"C:\Games\COM0\Game.exe")]
    [InlineData(@"C:\Games\COM¹.exe")]
    [InlineData(@"C:\Games\LPT³\Game.exe")]
    [InlineData(@"C:\Games\CONIN$\Game.exe")]
    [InlineData(@"C:\Games\conout$.exe")]
    public void RejectsReservedDeviceNamesInAnySegment(string path)
    {
        Assert.Equal(GameLaunchError.InvalidExecutablePath, LaunchPathRules.CheckExecutablePath(path));
    }

    [Theory]
    [InlineData(@"C:\Games\CONSOLE\Game.exe")]
    [InlineData(@"C:\Games\COM10\Game.exe")]
    [InlineData(@"C:\Games\LPT\Game.exe")]
    [InlineData(@"C:\Games\NULL.exe")]
    public void AcceptsNamesThatOnlyResembleDevices(string path)
    {
        Assert.Equal(GameLaunchError.None, LaunchPathRules.CheckExecutablePath(path));
    }

    [Theory]
    [InlineData(@"C:\Games\Game")]
    [InlineData(@"C:\Games\Game.bat")]
    [InlineData(@"C:\Games\Game.cmd")]
    [InlineData(@"C:\Games\Game.com")]
    [InlineData(@"C:\Games\Game.lnk")]
    [InlineData(@"C:\Games\Game.url")]
    [InlineData(@"C:\Games\Game.ps1")]
    [InlineData(@"C:\Games\Game.scr")]
    [InlineData(@"C:\Games\Game.msi")]
    [InlineData(@"C:\Games\Game.exe.txt")]
    [InlineData(@"C:\Games\Game.exex")]
    [InlineData(@"C:\Games\.exe")]
    public void RejectsUnsupportedExecutableTypes(string path)
    {
        Assert.Equal(GameLaunchError.UnsupportedExecutableType, LaunchPathRules.CheckExecutablePath(path));
    }

    [Fact]
    public void EnforcesPathLengthLimits()
    {
        var prefix = @"C:\";
        var executableAtLimit = prefix + new string('a', LaunchPathRules.MaxExecutablePathLength - prefix.Length - 4) + ".exe";
        Assert.Equal(LaunchPathRules.MaxExecutablePathLength, executableAtLimit.Length);
        Assert.Equal(GameLaunchError.None, LaunchPathRules.CheckExecutablePath(executableAtLimit));
        Assert.Equal(GameLaunchError.InvalidExecutablePath, LaunchPathRules.CheckExecutablePath(prefix + "a" + executableAtLimit[prefix.Length..]));

        var directoryAtLimit = prefix + new string('d', LaunchPathRules.MaxWorkingDirectoryLength - prefix.Length);
        Assert.Equal(GameLaunchError.None, LaunchPathRules.CheckWorkingDirectory(directoryAtLimit));
        Assert.Equal(GameLaunchError.InvalidWorkingDirectory, LaunchPathRules.CheckWorkingDirectory(directoryAtLimit + "d"));
    }

    [Fact]
    public void AllowsADriveRootOnlyAsAWorkingDirectory()
    {
        Assert.Equal(GameLaunchError.None, LaunchPathRules.CheckWorkingDirectory(@"C:\"));
        Assert.Equal(GameLaunchError.InvalidExecutablePath, LaunchPathRules.CheckExecutablePath(@"C:\"));
        Assert.Equal(GameLaunchError.InvalidWorkingDirectory, LaunchPathRules.CheckWorkingDirectory("C:"));
    }

    [Theory]
    [InlineData(@"C:\Games\Skul", @"C:\Games\Skul", true)]
    [InlineData(@"C:\Games\Skul", @"C:\Games\Skul\", true)]
    [InlineData(@"C:\Games\Skul\", @"C:\Games\Skul", true)]
    [InlineData(@"C:\Games\Skul", @"c:\games\skul\Skul.exe", true)]
    [InlineData(@"C:\Games\Skul", @"C:\Games\Skul\Bin\Skul.exe", true)]
    [InlineData(@"C:\", @"C:\Games\Skul.exe", true)]
    [InlineData(@"C:\Games\Skul", @"C:\Games\Skul2\Skul.exe", false)]
    [InlineData(@"C:\Games\Skul", @"C:\Games\SkulGame.exe", false)]
    [InlineData(@"C:\Games\Skul", @"C:\Games", false)]
    [InlineData(@"C:\Games\Skul", @"D:\Games\Skul\Skul.exe", false)]
    [InlineData(@"C:\", @"D:\Skul.exe", false)]
    public void ContainmentRequiresASeparatorBoundary(string root, string candidate, bool expected)
    {
        Assert.Equal(expected, LaunchPathRules.IsSameOrWithin(root, candidate));
    }
}
