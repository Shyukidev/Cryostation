using Launcher.Core;

namespace Launcher.Infrastructure.Launching;

/// <summary>
/// The games that may be launched, driven by the launcher-owned <see cref="EmulatedGames"/> table:
/// Inscryption and Skul directly or through Steam (ADR 0007, 0012), Shadow Tower Abyss only in
/// PCSX2 (ADR 0014). Which method a game may use is checked by the profile rules.
/// </summary>
public static class GameLaunchPolicy
{
    public static bool IsLaunchSupported(string? gameId) => EmulatedGames.IsLaunchable(gameId);
}
