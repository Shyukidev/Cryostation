using System.Diagnostics.CodeAnalysis;

namespace Launcher.Catalog;

/// <summary>
/// Rules for archive entry names, manifest sources and destinations, and catalog
/// executable hints: relative, forward-slash separated, printable ASCII, and free of
/// anything Windows could resolve to a different file.
/// </summary>
public static class PackagePath
{
    public const int MaxLength = 240;
    public const int MaxDepth = 16;
    public const int MaxComponentLength = 128;

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.Ordinal)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static bool IsValid([NotNullWhen(true)] string? path) => Validate(path) is null;

    /// <summary>Returns <see langword="null"/> for a valid path, otherwise the reason it is rejected.</summary>
    public static string? Validate(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "must not be empty";
        }

        if (path.Length > MaxLength)
        {
            return $"must not exceed {MaxLength} characters";
        }

        foreach (var c in path)
        {
            if (c is < ' ' or > '~')
            {
                return "must contain printable ASCII characters only";
            }

            if (c is '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*')
            {
                return "must not contain backslashes, colons, or Windows wildcard characters";
            }
        }

        var components = path.Split('/');
        if (components.Length > MaxDepth)
        {
            return $"must not be nested more than {MaxDepth} levels deep";
        }

        foreach (var component in components)
        {
            if (component.Length == 0)
            {
                return "must be relative and must not contain empty components";
            }

            if (component is "." or "..")
            {
                return "must not contain '.' or '..' components";
            }

            if (component.Length > MaxComponentLength)
            {
                return $"must not contain components longer than {MaxComponentLength} characters";
            }

            if (component[0] == ' ' || component[^1] is ' ' or '.')
            {
                return "must not contain components with a leading space or a trailing dot or space";
            }

            if (IsReservedDeviceName(component))
            {
                return "must not use a reserved Windows device name";
            }

            if (HasShortNameAlias(component))
            {
                return "must not contain '~' followed by a digit, which can alias a Windows short name";
            }
        }

        return null;
    }

    /// <summary>A key that is equal for paths that would collide on a case-insensitive file system.</summary>
    public static string CollisionKey(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.ToUpperInvariant();
    }

    private static bool IsReservedDeviceName(string component)
    {
        // Windows ignores everything from the first dot and trailing spaces before it.
        var dot = component.IndexOf('.', StringComparison.Ordinal);
        var stem = (dot >= 0 ? component[..dot] : component).TrimEnd(' ');
        return ReservedDeviceNames.Contains(stem.ToUpperInvariant());
    }

    private static bool HasShortNameAlias(string component)
    {
        for (var i = 0; i < component.Length - 1; i++)
        {
            if (component[i] == '~' && char.IsAsciiDigit(component[i + 1]))
            {
                return true;
            }
        }

        return false;
    }
}
