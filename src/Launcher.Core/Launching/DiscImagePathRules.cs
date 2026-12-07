namespace Launcher.Core.Launching;

/// <summary>
/// Lexical rules for a PS2 disc image path (ADR 0014, section 3), mirroring
/// <see cref="LaunchPathRules"/>: a canonical local drive path (no UNC, device, namespace,
/// relative, alternate-data-stream, reserved-name or trailing-dot form) of at most 259 characters,
/// ending in an allowed extension, never beginning with <c>-</c>. These checks are necessary but not
/// sufficient: the PCSX2 planner opens the image by handle, without reading its content, and
/// checks what the path actually refers to immediately before every start.
/// </summary>
public static class DiscImagePathRules
{
    /// <summary>Legacy MAX_PATH minus the terminator, as for executables.</summary>
    public const int MaxPathLength = LaunchPathRules.MaxExecutablePathLength;

    /// <summary>
    /// The image types PCSX2 is given (ADR 0014, O3), CHD first. Not allowed: <c>.bin</c>/<c>.cue</c>
    /// (a cue sheet names further files PCSX2 would open unchecked), <c>.elf</c> (a program, not a
    /// disc), and compressed or other container formats.
    /// </summary>
    public static IReadOnlyList<string> AllowedExtensions { get; } = Array.AsReadOnly([".chd", ".iso"]);

    /// <summary>
    /// <see cref="GameLaunchError.None"/>, <see cref="GameLaunchError.InvalidDiscImagePath"/> or
    /// <see cref="GameLaunchError.UnsupportedDiscImageType"/>.
    /// </summary>
    public static GameLaunchError Check(string? path)
    {
        if (path is null || BeginsLikeAnOption(path) ||
            !LaunchPathRules.IsCanonicalLocalPath(path, MaxPathLength, allowDriveRoot: false))
        {
            return GameLaunchError.InvalidDiscImagePath;
        }

        return HasAllowedExtension(path) ? GameLaunchError.None : GameLaunchError.UnsupportedDiscImageType;
    }

    /// <summary>True when the file name ends in an allowed extension and has a name before it.</summary>
    public static bool HasAllowedExtension(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var name = path[(path.LastIndexOf('\\') + 1)..];
        foreach (var extension in AllowedExtensions)
        {
            if (name.Length > extension.Length && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A path PCSX2 could read as an option. A canonical <c>X:\</c> path never begins with <c>-</c>
    /// and the image always follows <c>--</c>; this rule is kept on its own so that a later change of
    /// either can never turn the image into an option.
    /// </summary>
    public static bool BeginsLikeAnOption(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.StartsWith('-');
    }
}
