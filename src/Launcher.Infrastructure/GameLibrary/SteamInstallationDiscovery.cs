using System.Security;
using Launcher.Core;

namespace Launcher.Infrastructure.GameLibrary;

public sealed record SteamInstallationDiscoveryResult(
    IReadOnlyList<GameInstallation> Installations,
    int WarningCount,
    IReadOnlyList<string>? PrerequisiteGameIds = null)
{
    /// <summary>
    /// Prerequisite games that Steam reports as installed. They are never library installations
    /// and appear only here.
    /// </summary>
    public IReadOnlyList<string> PrerequisiteGameIds { get; } = PrerequisiteGameIds ?? [];
}

public interface ISteamInstallationDiscovery
{
    SteamInstallationDiscoveryResult Discover();
}

public sealed class SteamInstallationDiscovery(ISteamRootLocator rootLocator) : ISteamInstallationDiscovery
{
    private const long MaximumMetadataBytes = 2 * 1024 * 1024;
    private static IReadOnlyDictionary<string, string> SteamAppIds => SteamApps.LibraryGames;

    public SteamInstallationDiscoveryResult Discover()
    {
        ArgumentNullException.ThrowIfNull(rootLocator);
        var rootSearch = rootLocator.FindRoots();
        var warnings = rootSearch.WarningCount;
        var libraries = FindLibraries(rootSearch.Roots, ref warnings);
        var installations = new Dictionary<string, GameInstallation>(StringComparer.Ordinal);
        var prerequisites = new List<string>();

        foreach (var library in libraries)
        {
            foreach (var (appId, gameId) in SteamAppIds)
            {
                if (!TryFindInstallation(library, appId, ref warnings, out var installPath))
                {
                    continue;
                }

                var installation = new GameInstallation(gameId, installPath, GameInstallationOrigin.Steam, isAvailable: true);
                if (!installations.TryAdd(gameId, installation))
                {
                    warnings++;
                }
            }

            foreach (var prerequisite in SteamPrerequisiteGames.All)
            {
                if (!prerequisites.Contains(prerequisite.GameId, StringComparer.Ordinal)
                    && TryFindInstallation(library, prerequisite.AppId, ref warnings, out _))
                {
                    prerequisites.Add(prerequisite.GameId);
                }
            }
        }

        return new SteamInstallationDiscoveryResult(installations.Values.ToArray(), warnings, prerequisites);
    }

    private static bool TryFindInstallation(string library, string appId, ref int warnings, out string installPath)
    {
        installPath = string.Empty;
        var manifestPath = Path.Combine(library, "steamapps", $"appmanifest_{appId}.acf");
        if (!File.Exists(manifestPath))
        {
            return false;
        }

        if (!TryReadManifest(manifestPath, appId, out var installDirectory)
            || !TryResolveInstallDirectory(library, installDirectory, out installPath)
            || !Directory.Exists(installPath))
        {
            warnings++;
            return false;
        }

        return true;
    }

    private static List<string> FindLibraries(IReadOnlyList<string> roots, ref int warnings)
    {
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            if (!TryAddDirectory(root, libraries))
            {
                warnings++;
                continue;
            }

            var libraryFoldersPath = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(libraryFoldersPath))
            {
                continue;
            }

            try
            {
                var file = new FileInfo(libraryFoldersPath);
                if (file.Length > MaximumMetadataBytes)
                {
                    warnings++;
                    continue;
                }

                var parsed = SteamLibraryFoldersParser.Parse(File.ReadAllText(libraryFoldersPath));
                if (!parsed.Succeeded)
                {
                    warnings++;
                    continue;
                }

                foreach (var libraryPath in parsed.LibraryPaths)
                {
                    if (!TryAddDirectory(libraryPath, libraries))
                    {
                        warnings++;
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
            {
                warnings++;
            }
        }

        return libraries.ToList();
    }

    private static bool TryAddDirectory(string path, ISet<string> libraries)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(path);
            if (!Directory.Exists(fullPath))
            {
                return false;
            }

            libraries.Add(fullPath);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryReadManifest(string manifestPath, string expectedAppId, out string installDirectory)
    {
        installDirectory = string.Empty;
        try
        {
            var file = new FileInfo(manifestPath);
            if (file.Length > MaximumMetadataBytes)
            {
                return false;
            }

            var manifest = SteamKeyValuesParser.Parse(File.ReadAllText(manifestPath));
            if (!manifest.TryGetValue("AppState", out var appState)
                || appState is not Dictionary<string, object> values
                || !values.TryGetValue("appid", out var appIdValue)
                || appIdValue is not string appId
                || !string.Equals(appId, expectedAppId, StringComparison.Ordinal)
                || !IsKnownAppId(appId)
                || !values.TryGetValue("installdir", out var directoryValue)
                || directoryValue is not string directory
                || !IsSingleDirectoryName(directory))
            {
                return false;
            }

            installDirectory = directory;
            return true;
        }
        catch (Exception exception) when (exception is FormatException or IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsKnownAppId(string appId) =>
        SteamAppIds.ContainsKey(appId) || SteamPrerequisiteGames.All.Any(game => game.AppId == appId);

    private static bool IsSingleDirectoryName(string directory) =>
        !string.IsNullOrWhiteSpace(directory)
        && directory.Length <= 255
        && directory is not "." and not ".."
        && !Path.IsPathRooted(directory)
        && string.Equals(Path.GetFileName(directory), directory, StringComparison.Ordinal)
        && directory.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static bool TryResolveInstallDirectory(string library, string installDirectory, out string installPath)
    {
        installPath = string.Empty;
        try
        {
            var commonDirectory = Path.GetFullPath(Path.Combine(library, "steamapps", "common"));
            installPath = Path.GetFullPath(Path.Combine(commonDirectory, installDirectory));
            var relativePath = Path.GetRelativePath(commonDirectory, installPath);
            return !Path.IsPathRooted(relativePath)
                && relativePath != ".."
                && !relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
