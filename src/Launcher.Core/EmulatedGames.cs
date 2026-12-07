using Launcher.Core.Launching;

namespace Launcher.Core;

/// <summary>The platform a library game runs on.</summary>
public enum GamePlatform
{
    /// <summary>A Windows program in the game's folder.</summary>
    Windows,

    /// <summary>A PlayStation 2 disc image, started in PCSX2 (ADR 0014).</summary>
    PlayStation2
}

/// <summary>
/// The launch table of the library games (ADR 0014): each launchable game's platform and the
/// launch methods it allows. Like <see cref="SteamApps"/>, the entries are compile-time constants
/// that belong to the launcher: catalogs, packages, mods and stored settings never supply or change
/// them. A game without an entry is not launched at all. A future PS2 game is one reviewed line
/// here plus its library entry; which method a game may use is checked in code on every read and
/// before every launch, never by the database.
/// </summary>
public static class EmulatedGames
{
    private static readonly IReadOnlyDictionary<string, Entry> Entries =
        new Dictionary<string, Entry>(StringComparer.Ordinal)
        {
            ["inscryption"] = Of(GamePlatform.Windows, LaunchMethod.Direct, LaunchMethod.Steam),
            ["skul"] = Of(GamePlatform.Windows, LaunchMethod.Direct, LaunchMethod.Steam),
            ["shadow-tower-abyss"] = Of(GamePlatform.PlayStation2, LaunchMethod.Pcsx2)
        };

    /// <summary>The game IDs that have a launch entry, in ordinal order.</summary>
    public static IReadOnlyList<string> LaunchableGameIds { get; } =
        [.. Entries.Keys.Order(StringComparer.Ordinal)];

    /// <summary>True when the game has an entry, so some launch method exists for it.</summary>
    public static bool IsLaunchable(string? gameId) => gameId is not null && Entries.ContainsKey(gameId);

    /// <summary>The game's platform, or null when the game has no entry.</summary>
    public static GamePlatform? GetPlatform(string? gameId) =>
        gameId is not null && Entries.TryGetValue(gameId, out var entry) ? entry.Platform : null;

    /// <summary>True for a game that is registered and launched by its disc image (a PS2 game).</summary>
    public static bool UsesDiscImage(string? gameId) => GetPlatform(gameId) == GamePlatform.PlayStation2;

    /// <summary>The methods allowed for the game; empty when the game has no entry.</summary>
    public static IReadOnlyList<LaunchMethod> GetAllowedMethods(string? gameId) =>
        gameId is not null && Entries.TryGetValue(gameId, out var entry) ? entry.Methods : [];

    public static bool IsMethodAllowed(string? gameId, LaunchMethod method) =>
        GetAllowedMethods(gameId).Contains(method);

    /// <summary>
    /// The method of the game's default profile: the first allowed one (<see cref="LaunchMethod.Direct"/>
    /// for a Windows game, <see cref="LaunchMethod.Pcsx2"/> for a PS2 game). Direct for a game
    /// without an entry, which is never launched anyway.
    /// </summary>
    public static LaunchMethod GetDefaultMethod(string? gameId) =>
        GetAllowedMethods(gameId) is [var first, ..] ? first : LaunchMethod.Direct;

    private static Entry Of(GamePlatform platform, params LaunchMethod[] methods) => new(platform, Array.AsReadOnly(methods));

    private sealed record Entry(GamePlatform Platform, IReadOnlyList<LaunchMethod> Methods);
}
