using System.Text.Json;
using Launcher.Core.Catalog;
using static Launcher.Catalog.StrictJson;

namespace Launcher.Catalog;

/// <summary>Reads and fully validates a catalog v1 document. See <c>docs/CATALOG_FORMAT.md</c>.</summary>
public static class CatalogDocumentReader
{
    internal static readonly string[] RootProperties = ["schemaVersion", "revision", "publishedAt", "games", "mods"];
    internal static readonly string[] GameProperties = ["id", "displayName", "supportedPlatforms", "detectionMethods", "launch"];
    internal static readonly string[] GameRequiredProperties = ["id", "displayName", "supportedPlatforms", "detectionMethods"];
    internal static readonly string[] ManualDetectionProperties = ["type"];
    internal static readonly string[] SteamDetectionProperties = ["type", "appId"];
    internal static readonly string[] DirectLaunchProperties = ["mode", "executable", "arguments"];
    internal static readonly string[] SteamLaunchProperties = ["mode", "appId", "arguments"];
    internal static readonly string[] ModProperties =
        ["id", "displayName", "description", "publisher", "supportedGameIds", "latestVersion", "releases"];
    internal static readonly string[] ReleaseProperties =
    [
        "version", "publishedAt", "packageUrl", "packageSha256", "packageSizeBytes",
        "changelog", "compatibility", "dependencies", "requiredGameIds"
    ];
    internal static readonly string[] ReleaseRequiredProperties =
    [
        "version", "publishedAt", "packageUrl", "packageSha256", "packageSizeBytes",
        "changelog", "compatibility", "dependencies"
    ];
    internal static readonly string[] CompatibilityProperties = ["gameId", "status", "gameVersionConstraint"];
    internal static readonly string[] DependencyProperties = ["modId", "versionConstraint", "distribution"];

    public static bool TryRead(
        ReadOnlyMemory<byte> utf8Json,
        out CatalogSnapshot? snapshot,
        out DocumentValidationException? error)
    {
        try
        {
            snapshot = Read(utf8Json);
            error = null;
            return true;
        }
        catch (DocumentValidationException exception)
        {
            snapshot = null;
            error = exception;
            return false;
        }
    }

    public static CatalogSnapshot Read(ReadOnlyMemory<byte> utf8Json)
    {
        using var document = Parse(utf8Json, CatalogLimits.MaxDocumentBytes, CatalogLimits.MaxDepth);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Error("$", "must be an object");
        }

        // Check the version first so an unsupported future catalog gets a precise error.
        if (!TryGetProperty(root, "$", "schemaVersion", out var schemaElement))
        {
            throw Error("$", "is missing required property 'schemaVersion'");
        }

        ReadInteger(schemaElement, "$.schemaVersion", CatalogLimits.SchemaVersion, CatalogLimits.SchemaVersion);
        var properties = ReadObject(root, "$", RootProperties, RootProperties);
        var revision = ReadInteger(properties["revision"], "$.revision", 1, CatalogLimits.MaxRevision);
        var publishedAt = ReadTimestamp(properties["publishedAt"], "$.publishedAt");

        var games = ReadGames(properties["games"], "$.games");
        var gameIds = games.Select(game => game.Id).ToHashSet(StringComparer.Ordinal);
        var mods = ReadMods(properties["mods"], "$.mods", gameIds, publishedAt);
        return new CatalogSnapshot(CatalogLimits.SchemaVersion, revision, publishedAt, games, mods);
    }

    private static List<CatalogGame> ReadGames(JsonElement element, string location)
    {
        var games = new List<CatalogGame>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var items = ReadArray(element, location, 0, CatalogLimits.MaxGames);
        for (var i = 0; i < items.Count; i++)
        {
            var path = Item(location, i);
            var game = ReadObject(items[i], path, GameProperties, GameRequiredProperties);
            var id = ReadId(game["id"], Child(path, "id"));
            RequireUnique(ids, id, Child(path, "id"), "another game ID");
            var displayName = ReadSingleLineText(game["displayName"], Child(path, "displayName"), CatalogLimits.MaxDisplayNameLength);
            var platforms = ReadPlatforms(game["supportedPlatforms"], Child(path, "supportedPlatforms"));
            var detection = ReadDetectionMethods(game["detectionMethods"], Child(path, "detectionMethods"));
            GameLaunchConfiguration? launch = null;
            if (game.TryGetValue("launch", out var launchElement))
            {
                launch = ReadLaunch(launchElement, Child(path, "launch"), detection);
            }

            games.Add(new CatalogGame(id, displayName, platforms, detection, launch));
        }

        return games;
    }

    private static List<CatalogPlatform> ReadPlatforms(JsonElement element, string location)
    {
        var platforms = new List<CatalogPlatform>();
        var items = ReadArray(element, location, 1, CatalogLimits.MaxPlatforms);
        for (var i = 0; i < items.Count; i++)
        {
            var path = Item(location, i);
            var platform = ReadOneOf(items[i], path, CatalogLimits.Platforms) switch
            {
                "windows" => CatalogPlatform.Windows,
                "linux" => CatalogPlatform.Linux,
                _ => CatalogPlatform.MacOS
            };

            if (platforms.Contains(platform))
            {
                throw Error(path, "duplicates another platform");
            }

            platforms.Add(platform);
        }

        return platforms;
    }

    private static List<GameDetectionMethod> ReadDetectionMethods(JsonElement element, string location)
    {
        var methods = new List<GameDetectionMethod>();
        var items = ReadArray(element, location, 1, CatalogLimits.MaxDetectionMethods);
        for (var i = 0; i < items.Count; i++)
        {
            var path = Item(location, i);
            var type = ReadDiscriminator(items[i], path, "type", CatalogLimits.DetectionTypes);
            GameDetectionMethod method;
            if (type == "manual")
            {
                ReadObject(items[i], path, ManualDetectionProperties, ManualDetectionProperties);
                method = new GameDetectionMethod(GameDetectionKind.Manual, null);
            }
            else
            {
                var steam = ReadObject(items[i], path, SteamDetectionProperties, SteamDetectionProperties);
                method = new GameDetectionMethod(GameDetectionKind.Steam, ReadAppId(steam["appId"], Child(path, "appId")));
            }

            if (methods.Contains(method))
            {
                throw Error(path, "duplicates another detection method");
            }

            methods.Add(method);
        }

        return methods;
    }

    private static GameLaunchConfiguration ReadLaunch(
        JsonElement element,
        string location,
        IReadOnlyList<GameDetectionMethod> detection)
    {
        var mode = ReadDiscriminator(element, location, "mode", CatalogLimits.LaunchModes);
        if (mode == "direct")
        {
            var direct = ReadObject(element, location, DirectLaunchProperties, DirectLaunchProperties);
            var executablePath = Child(location, "executable");
            var executable = ReadString(direct["executable"], executablePath);
            var reason = PackagePath.Validate(executable);
            if (reason is not null)
            {
                throw Error(executablePath, reason);
            }

            return new GameLaunchConfiguration(
                GameLaunchMode.Direct,
                executable,
                null,
                ReadArguments(direct["arguments"], Child(location, "arguments")));
        }

        var steam = ReadObject(element, location, SteamLaunchProperties, SteamLaunchProperties);
        var appIdPath = Child(location, "appId");
        var appId = ReadAppId(steam["appId"], appIdPath);
        if (!detection.Contains(new GameDetectionMethod(GameDetectionKind.Steam, appId)))
        {
            throw Error(appIdPath, "must match a Steam detection method of the same game");
        }

        return new GameLaunchConfiguration(
            GameLaunchMode.Steam,
            null,
            appId,
            ReadArguments(steam["arguments"], Child(location, "arguments")));
    }

    private static List<string> ReadArguments(JsonElement element, string location)
    {
        var items = ReadArray(element, location, 0, CatalogLimits.MaxLaunchArguments);
        var arguments = new List<string>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            arguments.Add(ReadSingleLineText(items[i], Item(location, i), CatalogLimits.MaxLaunchArgumentLength));
        }

        return arguments;
    }

    private static uint ReadAppId(JsonElement element, string location) =>
        (uint)ReadInteger(element, location, 1, uint.MaxValue);

    private static List<CatalogMod> ReadMods(
        JsonElement element,
        string location,
        HashSet<string> gameIds,
        DateTimeOffset catalogPublishedAt)
    {
        var mods = new List<CatalogMod>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var packageHashes = new HashSet<string>(StringComparer.Ordinal);
        var separateDependencies = new List<(string Location, string ModId)>();
        var items = ReadArray(element, location, 0, CatalogLimits.MaxMods);
        for (var i = 0; i < items.Count; i++)
        {
            var path = Item(location, i);
            var mod = ReadObject(items[i], path, ModProperties, ModProperties);
            var id = ReadId(mod["id"], Child(path, "id"));
            RequireUnique(ids, id, Child(path, "id"), "another mod ID");
            var displayName = ReadSingleLineText(mod["displayName"], Child(path, "displayName"), CatalogLimits.MaxDisplayNameLength);
            var description = ReadMultiLineText(
                mod["description"], Child(path, "description"), CatalogLimits.MaxDescriptionLength, allowEmpty: false);
            var publisher = ReadSingleLineText(mod["publisher"], Child(path, "publisher"), CatalogLimits.MaxPublisherLength);
            var supported = ReadSupportedGames(mod["supportedGameIds"], Child(path, "supportedGameIds"), gameIds);

            var releasesPath = Child(path, "releases");
            var releaseItems = ReadArray(mod["releases"], releasesPath, 0, CatalogLimits.MaxReleasesPerMod);
            var releases = new List<ModRelease>(releaseItems.Count);
            var versions = new HashSet<SemanticVersion>();
            for (var r = 0; r < releaseItems.Count; r++)
            {
                var releasePath = Item(releasesPath, r);
                var release = ReadRelease(
                    releaseItems[r], releasePath, id, supported, catalogPublishedAt, separateDependencies);
                RequireUnique(versions, release.Version, Child(releasePath, "version"), "the SemVer precedence of another release");
                RequireUnique(packageHashes, release.PackageSha256, Child(releasePath, "packageSha256"), "another package hash");
                releases.Add(release);
            }

            var latestPath = Child(path, "latestVersion");
            SemanticVersion? latest = null;
            if (mod["latestVersion"].ValueKind != JsonValueKind.Null)
            {
                latest = ReadVersion(mod["latestVersion"], latestPath);
                if (!releases.Any(release => release.Version.ToString() == latest.ToString()))
                {
                    throw Error(latestPath, "must exactly match the version of a listed release");
                }
            }

            mods.Add(new CatalogMod(id, displayName, description, publisher, supported, latest, releases));
        }

        foreach (var (dependencyPath, modId) in separateDependencies)
        {
            if (!ids.Contains(modId))
            {
                throw Error(dependencyPath, "must reference a mod in this catalog when distribution is 'separate'");
            }
        }

        return mods;
    }

    private static List<string> ReadSupportedGames(JsonElement element, string location, HashSet<string> gameIds)
    {
        var supported = new List<string>();
        var items = ReadArray(element, location, 1, CatalogLimits.MaxSupportedGamesPerMod);
        for (var i = 0; i < items.Count; i++)
        {
            var path = Item(location, i);
            var gameId = ReadId(items[i], path);
            if (!gameIds.Contains(gameId))
            {
                throw Error(path, "must reference a game in this catalog");
            }

            if (supported.Contains(gameId))
            {
                throw Error(path, "duplicates another game ID");
            }

            supported.Add(gameId);
        }

        return supported;
    }

    private static ModRelease ReadRelease(
        JsonElement element,
        string location,
        string modId,
        List<string> supportedGameIds,
        DateTimeOffset catalogPublishedAt,
        List<(string Location, string ModId)> separateDependencies)
    {
        var release = ReadObject(element, location, ReleaseProperties, ReleaseRequiredProperties);
        var version = ReadVersion(release["version"], Child(location, "version"));
        var publishedPath = Child(location, "publishedAt");
        var publishedAt = ReadTimestamp(release["publishedAt"], publishedPath);
        if (publishedAt > catalogPublishedAt)
        {
            throw Error(publishedPath, "must not be later than the catalog's publishedAt");
        }

        var packageUri = ReadHttpsUrl(release["packageUrl"], Child(location, "packageUrl"), CatalogLimits.MaxUrlLength);
        var sha256 = ReadSha256(release["packageSha256"], Child(location, "packageSha256"));
        var size = ReadInteger(release["packageSizeBytes"], Child(location, "packageSizeBytes"), 1, PackageLimits.MaxPackageBytes);
        var changelog = ReadMultiLineText(
            release["changelog"], Child(location, "changelog"), CatalogLimits.MaxChangelogLength, allowEmpty: true);

        var compatibilityPath = Child(location, "compatibility");
        var compatibilityItems = ReadArray(release["compatibility"], compatibilityPath, 0, CatalogLimits.MaxCompatibilityEntries);
        var compatibility = new List<GameCompatibility>(compatibilityItems.Count);
        var compatibilityGames = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < compatibilityItems.Count; i++)
        {
            var path = Item(compatibilityPath, i);
            var entry = ReadObject(compatibilityItems[i], path, CompatibilityProperties, CompatibilityProperties);
            var gameIdPath = Child(path, "gameId");
            var gameId = ReadId(entry["gameId"], gameIdPath);
            if (!supportedGameIds.Contains(gameId))
            {
                throw Error(gameIdPath, "must be one of the mod's supportedGameIds");
            }

            RequireUnique(compatibilityGames, gameId, gameIdPath, "another compatibility entry");
            var status = ReadOneOf(entry["status"], Child(path, "status"), CatalogLimits.CompatibilityStatuses) switch
            {
                "verified" => CompatibilityStatus.Verified,
                "incompatible" => CompatibilityStatus.Incompatible,
                _ => CompatibilityStatus.Unknown
            };

            compatibility.Add(new GameCompatibility(
                gameId, status, ReadConstraint(entry["gameVersionConstraint"], Child(path, "gameVersionConstraint"))));
        }

        var dependenciesPath = Child(location, "dependencies");
        var dependencies = ReadDependencies(release["dependencies"], dependenciesPath, modId, CatalogLimits.MaxDependencies);
        for (var i = 0; i < dependencies.Count; i++)
        {
            if (dependencies[i].Distribution == DependencyDistribution.Separate)
            {
                separateDependencies.Add((Child(Item(dependenciesPath, i), "modId"), dependencies[i].ModId));
            }
        }

        var requiredGameIds = release.TryGetValue("requiredGameIds", out var requiredGamesElement)
            ? ReadRequiredGameIds(requiredGamesElement, Child(location, "requiredGameIds"), CatalogLimits.MaxRequiredGames)
            : [];

        return new ModRelease(
            version, publishedAt, packageUri, sha256, size, changelog, compatibility, dependencies, requiredGameIds);
    }

    /// <summary>
    /// Reads the optional list of games that must be installed. IDs need not appear in the catalog's <c>games</c>:
    /// the launcher decides which of them it can detect, and treats any other ID as unverifiable.
    /// </summary>
    internal static List<string> ReadRequiredGameIds(JsonElement element, string location, int maxCount)
    {
        var items = ReadArray(element, location, 0, maxCount);
        var ids = new List<string>(items.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < items.Count; i++)
        {
            var path = Item(location, i);
            var id = ReadId(items[i], path);
            RequireUnique(seen, id, path, "another required game");
            ids.Add(id);
        }

        return ids;
    }

    internal static List<ModDependency> ReadDependencies(JsonElement element, string location, string ownModId, int maxCount)
    {
        var items = ReadArray(element, location, 0, maxCount);
        var dependencies = new List<ModDependency>(items.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < items.Count; i++)
        {
            var path = Item(location, i);
            var entry = ReadObject(items[i], path, DependencyProperties, DependencyProperties);
            var modIdPath = Child(path, "modId");
            var modId = ReadId(entry["modId"], modIdPath);
            if (modId == ownModId)
            {
                throw Error(modIdPath, "must not reference the mod itself");
            }

            RequireUnique(seen, modId, modIdPath, "another dependency");
            var distribution = ReadOneOf(entry["distribution"], Child(path, "distribution"), CatalogLimits.DependencyDistributions)
                == "bundled"
                ? DependencyDistribution.Bundled
                : DependencyDistribution.Separate;
            dependencies.Add(new ModDependency(
                modId, ReadConstraint(entry["versionConstraint"], Child(path, "versionConstraint")), distribution));
        }

        return dependencies;
    }

    private static string ReadDiscriminator(
        JsonElement element,
        string location,
        string name,
        IReadOnlyList<string> values)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw Error(location, "must be an object");
        }

        if (!TryGetProperty(element, location, name, out var discriminator))
        {
            throw Error(location, $"is missing required property '{name}'");
        }

        // The discriminator selects the object shape, which the caller then validates strictly.
        return ReadOneOf(discriminator, Child(location, name), values);
    }
}
