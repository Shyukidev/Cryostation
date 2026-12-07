using System.Diagnostics.CodeAnalysis;

namespace Launcher.Core.Launching;

/// <summary>
/// Lexical rules for launch paths: canonical drive-letter paths only. UNC, device
/// (<c>\\?\</c>, <c>\\.\</c>, <c>\??\</c>), relative, alternate-data-stream, reserved-device, and
/// non-canonical forms are rejected. These checks are necessary but not sufficient; the
/// launch planner also resolves the real file through an open handle.
/// </summary>
public static class LaunchPathRules
{
    /// <summary>Legacy MAX_PATH minus the terminator.</summary>
    public const int MaxExecutablePathLength = 259;

    /// <summary>CreateProcess limits the current directory to MAX_PATH minus a separator and the terminator.</summary>
    public const int MaxWorkingDirectoryLength = 258;

    public const string ExecutableExtension = ".exe";

    private static readonly string[] ReservedDeviceNames = ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"];

    public static GameLaunchError CheckExecutablePath(string? path)
    {
        if (!IsCanonicalLocalPath(path, MaxExecutablePathLength, allowDriveRoot: false))
        {
            return GameLaunchError.InvalidExecutablePath;
        }

        return HasExecutableExtension(path) ? GameLaunchError.None : GameLaunchError.UnsupportedExecutableType;
    }

    public static GameLaunchError CheckWorkingDirectory(string? path) =>
        IsCanonicalLocalPath(path, MaxWorkingDirectoryLength, allowDriveRoot: true)
            ? GameLaunchError.None
            : GameLaunchError.InvalidWorkingDirectory;

    public static bool HasExecutableExtension(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var name = path[(path.LastIndexOf('\\') + 1)..];
        return name.Length > ExecutableExtension.Length &&
            name.EndsWith(ExecutableExtension, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsCanonicalLocalPath([NotNullWhen(true)] string? path, int maxLength, bool allowDriveRoot)
    {
        if (path is null || path.Length < 3 || path.Length > maxLength ||
            !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
        {
            return false;
        }

        if (path.Length == 3)
        {
            return allowDriveRoot;
        }

        foreach (var segment in path[3..].Split('\\'))
        {
            if (!IsValidSegment(segment))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// True when <paramref name="candidate"/> is <paramref name="root"/> or below it. Both must be
    /// canonical paths, such as final paths resolved from open handles.
    /// </summary>
    public static bool IsSameOrWithin(string root, string candidate)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(candidate);
        var normalizedRoot = TrimSeparator(root);
        var normalizedCandidate = TrimSeparator(candidate);
        if (string.Equals(normalizedRoot, normalizedCandidate, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = normalizedRoot.EndsWith('\\') ? normalizedRoot : normalizedRoot + "\\";
        return normalizedCandidate.Length > prefix.Length &&
            normalizedCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string TrimSeparator(string path) => path.Length > 3 ? path.TrimEnd('\\') : path;

    private static bool IsValidSegment(string segment)
    {
        // Windows silently strips trailing dots and spaces, so such names are not canonical.
        if (segment.Length == 0 || segment is "." or ".." || segment[^1] is '.' or ' ')
        {
            return false;
        }

        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            if (char.IsControl(c) || c is '<' or '>' or ':' or '"' or '/' or '|' or '?' or '*')
            {
                return false;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= segment.Length || !char.IsLowSurrogate(segment[i + 1]))
                {
                    return false;
                }

                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return false;
            }
        }

        return !IsReservedDeviceName(segment);
    }

    private static bool IsReservedDeviceName(string segment)
    {
        var dot = segment.IndexOf('.', StringComparison.Ordinal);
        var stem = (dot >= 0 ? segment[..dot] : segment).TrimEnd(' ');
        if (ReservedDeviceNames.Contains(stem, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        return stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            (char.IsAsciiDigit(stem[3]) || stem[3] is '\u00B9' or '\u00B2' or '\u00B3');
    }
}
