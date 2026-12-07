using System.Globalization;

namespace Launcher.App;

/// <summary>
/// Reads the optional <c>--test-window-position X,Y</c> option used by the native test driver
/// (<c>tools/uia</c>). With it the main window opens at that desktop position in physical pixels
/// and without activation, so a test run on the owner's test monitor never takes keyboard or mouse
/// focus from the program in use. Without the option nothing changes. Problems never include the
/// value, because they are logged.
/// </summary>
public sealed record TestWindowCommandLine(int? X, int? Y, string? Problem)
{
    public const string Option = "--test-window-position";

    /// <summary>Windows desktop coordinates stay within the 16-bit range on every supported layout.</summary>
    private const int Limit = 32767;

    public bool HasPosition => X is not null && Y is not null;

    public static TestWindowCommandLine Parse(IReadOnlyList<string> arguments)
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
            return new TestWindowCommandLine(null, null, null);
        }

        if (count > 1)
        {
            return Fail($"Use {Option} once.");
        }

        var parts = value?.Split(',') ?? [];
        if (parts.Length != 2
            || !TryCoordinate(parts[0], out var x)
            || !TryCoordinate(parts[1], out var y))
        {
            return Fail($"{Option} needs two whole numbers between -{Limit} and {Limit}, written as X,Y.");
        }

        return new TestWindowCommandLine(x, y, null);
    }

    private static bool TryCoordinate(string text, out int coordinate) =>
        int.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out coordinate)
        && coordinate is >= -Limit and <= Limit;

    private static TestWindowCommandLine Fail(string problem) => new(null, null, problem);
}
