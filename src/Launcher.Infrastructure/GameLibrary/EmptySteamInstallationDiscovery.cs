using Launcher.Core;

namespace Launcher.Infrastructure.GameLibrary;

public sealed class EmptySteamInstallationDiscovery : ISteamInstallationDiscovery
{
    public SteamInstallationDiscoveryResult Discover() => new(Array.Empty<GameInstallation>(), 0);
}
