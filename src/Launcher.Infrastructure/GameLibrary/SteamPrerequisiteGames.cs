namespace Launcher.Infrastructure.GameLibrary;

/// <summary>
/// A Steam game that the launcher only needs to know is installed, because a mod uses its
/// assets. It is not a library game: it is never launched and has no manual registration, and
/// no catalog or package supplies its app ID or any other detection input.
/// </summary>
internal sealed record SteamPrerequisiteGame(string GameId, string DisplayName, string AppId);

internal static class SteamPrerequisiteGames
{
    public const string CloverPitId = "cloverpit";

    public static IReadOnlyList<SteamPrerequisiteGame> All { get; } =
    [
        new(CloverPitId, "CloverPit", "3314790")
    ];
}
