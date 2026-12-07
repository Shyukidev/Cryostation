namespace Launcher.Core;

/// <summary>
/// The executable file name the launcher expects in a game's folder when the user has not chosen
/// one. The names belong to the launcher: catalogs, packages, and mods cannot supply or change
/// them. A match carries no launch authority; the launch planner validates the resolved file
/// immediately before every launch.
/// </summary>
public static class GameExecutableDefaults
{
    /// <summary>Returns the usual executable file name, or null when none is known for the game.</summary>
    public static string? GetFileName(string gameId) => gameId switch
    {
        "inscryption" => "Inscryption.exe",
        "skul" => "Skul.exe",
        _ => null
    };
}
