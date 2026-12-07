using Launcher.Core.Catalog;

namespace Launcher.Core.Mods;

/// <summary>
/// One mod recorded as installed for one game. This read-only view serves presentation and
/// planning: it carries no paths and no installation authority.
/// </summary>
/// <param name="HasPreloaderPatcher">
/// ADR 0015, section 9: true when the ownership records list a file of this mod below
/// <c>BepInEx\patchers</c>. Only the launcher's own records set it; a development preview never does.
/// </param>
public sealed record InstalledModInfo(string GameId, string ModId, SemanticVersion Version, bool HasPreloaderPatcher = false);

/// <summary>
/// The installed mods at one moment. <see cref="IsDevelopmentPreview"/> marks data that comes
/// from a development file rather than from the launcher's own installation records.
/// </summary>
public sealed record InstalledModsSnapshot(
    IReadOnlyList<InstalledModInfo> Mods,
    bool IsDevelopmentPreview,
    bool IsAvailable = true)
{
    public static InstalledModsSnapshot Empty { get; } = new([], false);

    public IReadOnlyList<InstalledModInfo> ForGame(string gameId) =>
        Mods.Where(mod => mod.GameId == gameId).ToList();
}

/// <summary>
/// Read-only access to installed-mod status. This contract does not grant installation authority.
/// </summary>
public interface IInstalledModsSource
{
    InstalledModsSnapshot GetSnapshot();
}
