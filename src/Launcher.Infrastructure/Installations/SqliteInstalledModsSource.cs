using Launcher.Core;
using Launcher.Core.Catalog;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Launcher.Core.Profiles;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Installations;

/// <summary>Reads launcher-owned installation records for presentation and eligibility assessment.</summary>
public sealed class SqliteInstalledModsSource(
    Func<IInstallationStore> storeFactory,
    IGameInstallationService gameInstallations,
    IInstallationFileSystem fileSystem,
    ILogger<SqliteInstalledModsSource> logger) : IInstalledModsSource, IInstalledReleasesSource
{
    public InstalledModsSnapshot GetSnapshot()
    {
        try
        {
            var store = storeFactory();
            var mods = new List<InstalledModInfo>();
            foreach (var installation in gameInstallations.GetSnapshot().Installations.Where(installation => installation.IsAvailable))
            {
                using var root = fileSystem.OpenRoot(installation.RootPath);
                var state = store.LoadTarget(root.Id.ToString());
                mods.AddRange(state.Mods.Select(mod => new InstalledModInfo(
                    installation.GameId,
                    mod.ModId,
                    SemanticVersion.Parse(mod.Version),
                    state.Files.Any(file => file.Base == InstallationPathBase.BepInEx
                        && string.Equals(file.ModId, mod.ModId, StringComparison.Ordinal)))));
            }

            return new InstalledModsSnapshot(mods.AsReadOnly(), IsDevelopmentPreview: false);
        }
        catch (Exception exception) when (exception is InstallationStoreMissingException or SqliteException
            or InstallationFileSystemException or InvalidDataException or FormatException or IOException
            or UnauthorizedAccessException)
        {
            logger.LogError(
                "Reading installed-mod records failed with {ExceptionType}",
                exception.GetType().FullName);
            return new InstalledModsSnapshot([], IsDevelopmentPreview: false, IsAvailable: false);
        }
    }
    /// <summary>
    /// The same records with their package hashes, per registered and available game folder, for
    /// named profiles. The folder path stays in memory; nothing here is a development preview.
    /// </summary>
    public InstalledReleasesSnapshot GetReleases()
    {
        try
        {
            var store = storeFactory();
            var games = new List<GameReleases>();
            foreach (var installation in gameInstallations.GetSnapshot().Installations.Where(installation => installation.IsAvailable))
            {
                using var root = fileSystem.OpenRoot(installation.RootPath);
                games.Add(new GameReleases(
                    installation.GameId,
                    installation.RootPath,
                    store.LoadTarget(root.Id.ToString()).Mods
                        .Select(mod => new InstalledRelease(mod.ModId, mod.Version, mod.PackageSha256))
                        .ToList()));
            }

            return new InstalledReleasesSnapshot(true, games.AsReadOnly());
        }
        catch (Exception exception) when (exception is InstallationStoreMissingException or SqliteException
            or InstallationFileSystemException or InvalidDataException or FormatException or IOException
            or UnauthorizedAccessException)
        {
            logger.LogError(
                "Reading installed releases failed with {ExceptionType}",
                exception.GetType().FullName);
            return InstalledReleasesSnapshot.Unavailable;
        }
    }
}
