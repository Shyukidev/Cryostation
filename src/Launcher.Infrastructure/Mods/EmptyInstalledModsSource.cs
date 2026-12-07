using Launcher.Core.Mods;

namespace Launcher.Infrastructure.Mods;

/// <summary>
/// An empty installed-mods source used when installation persistence is not configured.
/// Production composition uses the SQLite ownership source.
/// </summary>
public sealed class EmptyInstalledModsSource : IInstalledModsSource
{
    public InstalledModsSnapshot GetSnapshot() => InstalledModsSnapshot.Empty;
}
