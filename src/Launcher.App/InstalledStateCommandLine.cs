namespace Launcher.App;

/// <summary>
/// Reads the optional development installed-state file from the launcher's command line. Without
/// the option the launcher reports no installed mods. Problems never include paths, because they
/// are logged.
/// </summary>
public sealed record InstalledStateCommandLine(string? FilePath, string? Problem)
{
    public const string Option = "--dev-installed-state";

    public static InstalledStateCommandLine Parse(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        string? value = null;
        var count = 0;
        for (var index = 0; index < arguments.Count; index++)
        {
            if (!string.Equals(arguments[index], Option, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            count++;
            value = index + 1 < arguments.Count && !arguments[index + 1].StartsWith("--", StringComparison.Ordinal)
                ? arguments[++index]
                : null;
        }

        if (count == 0)
        {
            return new InstalledStateCommandLine(null, null);
        }

        if (count > 1)
        {
            return Fail($"Use {Option} once.");
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            return Fail($"{Option} needs the path of the installed-state JSON file.");
        }

        try
        {
            return new InstalledStateCommandLine(Path.GetFullPath(value), null);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail($"The {Option} path is not valid.");
        }
    }

    private static InstalledStateCommandLine Fail(string problem) => new(null, problem);
}
