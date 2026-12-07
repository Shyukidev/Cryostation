namespace Launcher.Core.Launching;

/// <summary>
/// The PCSX2 command line of ADR 0014, section 4, owned by the launcher. The vector is a pure
/// function of two toggles and one validated image path, in this fixed order:
/// <c>[-fullscreen] [-batch] -- &lt;image&gt;</c>. Nothing else is ever passed: no free text, no
/// <c>-datapath</c>, <c>-portable</c>, <c>-elf</c>, <c>-bios</c>, <c>-statefile</c>,
/// <c>-gameargs</c>, <c>-logfile</c> or any other option. Each element is passed to the process as
/// one argument (<c>ProcessStartInfo.ArgumentList</c>), so the image needs no quoting.
/// </summary>
public static class Pcsx2LaunchArguments
{
    /// <summary>The only PCSX2 program name the launcher starts (ADR 0014, O8), any case.</summary>
    public const string ExecutableFileName = "pcsx2-qt.exe";

    public const string FullscreenOption = "-fullscreen";
    public const string BatchOption = "-batch";
    public const string EndOfOptions = "--";

    /// <summary>Throws <see cref="ArgumentException"/> when the image path does not pass <see cref="DiscImagePathRules"/>.</summary>
    public static IReadOnlyList<string> Build(bool startFullscreen, bool exitWithGame, string imagePath)
    {
        ArgumentNullException.ThrowIfNull(imagePath);
        if (DiscImagePathRules.BeginsLikeAnOption(imagePath) || DiscImagePathRules.Check(imagePath) != GameLaunchError.None)
        {
            throw new ArgumentException("The disc image path is not allowed.", nameof(imagePath));
        }

        var arguments = new List<string>(4);
        if (startFullscreen)
        {
            arguments.Add(FullscreenOption);
        }

        if (exitWithGame)
        {
            arguments.Add(BatchOption);
        }

        arguments.Add(EndOfOptions);
        arguments.Add(imagePath);
        return arguments.AsReadOnly();
    }

    /// <summary>
    /// The lexical rule for a chosen PCSX2 program: <see cref="LaunchPathRules.CheckExecutablePath"/>,
    /// the file name <c>pcsx2-qt.exe</c>, and a folder that is not a drive root (the planner uses the
    /// program's folder as its root and working directory, and refuses a drive root there, so such a
    /// path could never start; q58 I2). Returns <see cref="GameLaunchError.None"/> or
    /// <see cref="GameLaunchError.EmulatorNotAllowed"/>.
    /// </summary>
    public static GameLaunchError CheckExecutablePath(string? path) =>
        path is not null &&
        LaunchPathRules.CheckExecutablePath(path) == GameLaunchError.None &&
        IsExecutableFileName(path) &&
        !IsDirectlyInDriveRoot(path)
            ? GameLaunchError.None
            : GameLaunchError.EmulatorNotAllowed;

    /// <summary>True for <c>X:\name</c>: a canonical path whose only separator is the root's.</summary>
    private static bool IsDirectlyInDriveRoot(string path) => path.LastIndexOf('\\') <= 2;

    /// <summary>True when the path's file name is <c>pcsx2-qt.exe</c> (any case).</summary>
    public static bool IsExecutableFileName(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return string.Equals(path[(path.LastIndexOf('\\') + 1)..], ExecutableFileName, StringComparison.OrdinalIgnoreCase);
    }
}
