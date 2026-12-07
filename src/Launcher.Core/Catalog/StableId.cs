using System.Diagnostics.CodeAnalysis;

namespace Launcher.Core.Catalog;

/// <summary>
/// Stable lowercase ASCII identifiers for games, mods, and frameworks:
/// <c>^[a-z0-9]+(?:-[a-z0-9]+)*$</c>, at most <see cref="MaxLength"/> characters.
/// </summary>
public static class StableId
{
    public const int MaxLength = 64;
    public const string Pattern = "^[a-z0-9]+(?:-[a-z0-9]+)*$";

    public static bool IsValid([NotNullWhen(true)] string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
        {
            return false;
        }

        // Starting "after a hyphen" rejects a leading hyphen with the same rule as "--".
        var afterHyphen = true;
        foreach (var c in value)
        {
            if (c == '-')
            {
                if (afterHyphen)
                {
                    return false;
                }

                afterHyphen = true;
            }
            else if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                afterHyphen = false;
            }
            else
            {
                return false;
            }
        }

        return !afterHyphen;
    }
}
