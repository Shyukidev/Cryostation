namespace Launcher.Core;

/// <summary>
/// The Steam app IDs of the library games. They belong to the launcher: catalogs, packages, mods
/// and stored settings never supply or change them. Steam discovery uses them to find the games,
/// and the Steam launch (ADR 0012) to ask Steam to start one.
/// </summary>
public static class SteamApps
{
    /// <summary>App ID to game ID, for the games the launcher manages.</summary>
    public static IReadOnlyDictionary<string, string> LibraryGames { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["1092790"] = "inscryption",
            ["1147560"] = "skul"
        };

    /// <summary>The app ID of a library game, or null when the game has none.</summary>
    public static string? GetAppId(string? gameId) =>
        gameId is null ? null : LibraryGames.FirstOrDefault(pair => string.Equals(pair.Value, gameId, StringComparison.Ordinal)).Key;

    /// <summary>A decimal number of 1 to 10 digits without a leading zero, as Steam app IDs are written.</summary>
    public static bool IsValidAppId(string? appId)
    {
        if (appId is not { Length: >= 1 and <= 10 } || appId[0] == '0')
        {
            return false;
        }

        foreach (var c in appId)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }
}
