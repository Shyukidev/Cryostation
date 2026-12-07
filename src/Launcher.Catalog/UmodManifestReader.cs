using System.Text.Json;
using Launcher.Core.Catalog;
using static Launcher.Catalog.StrictJson;

namespace Launcher.Catalog;

/// <summary>
/// Reads and fully validates a UMOD v1 or v2 <c>umod.json</c>. See <c>docs/MOD_FORMAT.md</c> and ADR 0015.
/// v2 is v1 plus the optional per-file <c>root</c>; a v1 manifest is read exactly as before.
/// </summary>
public static class UmodManifestReader
{
    internal static readonly string[] RootProperties =
        ["schemaVersion", "modId", "version", "installer", "games", "dependencies", "requirements", "requiredGameIds", "files"];
    internal static readonly string[] RootRequiredProperties =
        ["schemaVersion", "modId", "version", "installer", "games", "dependencies", "files"];
    internal static readonly string[] BepInExInstallerProperties = ["type"];
    internal static readonly string[] FileOverlayInstallerProperties = ["type", "root"];
    internal static readonly string[] GameProperties = ["gameId", "versionConstraint"];
    internal static readonly string[] RequirementProperties = ["id", "versionConstraint"];
    internal static readonly string[] FileProperties = ["source", "destination", "sizeBytes", "sha256"];
    internal static readonly string[] FileV2Properties = ["source", "root", "destination", "sizeBytes", "sha256"];

    public static UmodManifest Read(ReadOnlyMemory<byte> utf8Json) =>
        Read(utf8Json, PackageLimits.MaxEntries - 1, PackageLimits.MaxEntryBytes, PackageLimits.MaxTotalUncompressedBytes);

    internal static UmodManifest Read(ReadOnlyMemory<byte> utf8Json, int maxFiles, long maxFileBytes, long maxTotalBytes)
    {
        using var document = Parse(utf8Json, PackageLimits.MaxManifestBytes, PackageLimits.MaxDepth);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Error("$", "must be an object");
        }

        if (!TryGetProperty(root, "$", "schemaVersion", out var schemaElement))
        {
            throw Error("$", "is missing required property 'schemaVersion'");
        }

        var schemaVersion = (int)ReadInteger(
            schemaElement, "$.schemaVersion", PackageLimits.SchemaVersion, PackageLimits.MaxSchemaVersion);
        var properties = ReadObject(root, "$", RootProperties, RootRequiredProperties);
        var modId = ReadId(properties["modId"], "$.modId");
        var version = ReadVersion(properties["version"], "$.version");
        var installer = ReadInstaller(properties["installer"], "$.installer", schemaVersion);
        var games = ReadGames(properties["games"], "$.games");
        var dependencies = CatalogDocumentReader.ReadDependencies(
            properties["dependencies"], "$.dependencies", modId, PackageLimits.MaxDependencies);
        var requirements = properties.TryGetValue("requirements", out var requirementsElement)
            ? ReadRequirements(requirementsElement, "$.requirements")
            : [];
        var requiredGameIds = properties.TryGetValue("requiredGameIds", out var requiredGamesElement)
            ? CatalogDocumentReader.ReadRequiredGameIds(requiredGamesElement, "$.requiredGameIds", PackageLimits.MaxRequiredGames)
            : [];
        var files = ReadFiles(
            properties["files"], "$.files", maxFiles, maxFileBytes, maxTotalBytes, schemaVersion, modId, installer.Type);
        return new UmodManifest(
            schemaVersion, modId, version, installer, games, dependencies, requirements, files, requiredGameIds);
    }

    private static UmodInstaller ReadInstaller(JsonElement element, string location, int schemaVersion)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw Error(location, "must be an object");
        }

        if (!TryGetProperty(element, location, "type", out var typeElement))
        {
            throw Error(location, "is missing required property 'type'");
        }

        var typePath = Child(location, "type");
        var requestedType = ReadString(typeElement, typePath);
        if (PackageLimits.ReservedInstallerTypes.Contains(requestedType))
        {
            throw Error(typePath, $"'{requestedType}' is reserved and not supported by UMOD v{schemaVersion}");
        }

        var type = ReadOneOf(typeElement, typePath, PackageLimits.InstallerTypes);
        if (type == "bepinex-plugin")
        {
            ReadObject(element, location, BepInExInstallerProperties, BepInExInstallerProperties);
            return new UmodInstaller(UmodInstallerType.BepInExPlugin, null);
        }

        var overlay = ReadObject(element, location, FileOverlayInstallerProperties, FileOverlayInstallerProperties);
        var root = ReadOneOf(overlay["root"], Child(location, "root"), PackageLimits.FileOverlayRoots) == "game-root"
            ? FileOverlayRoot.GameRoot
            : FileOverlayRoot.ManagedProfile;
        return new UmodInstaller(UmodInstallerType.FileOverlay, root);
    }

    private static List<UmodGameTarget> ReadGames(JsonElement element, string location)
    {
        var items = ReadArray(element, location, 1, PackageLimits.MaxGames);
        var games = new List<UmodGameTarget>(items.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < items.Count; i++)
        {
            var path = Item(location, i);
            var entry = ReadObject(items[i], path, GameProperties, GameProperties);
            var gameId = ReadId(entry["gameId"], Child(path, "gameId"));
            RequireUnique(seen, gameId, Child(path, "gameId"), "another game ID");
            games.Add(new UmodGameTarget(gameId, ReadConstraint(entry["versionConstraint"], Child(path, "versionConstraint"))));
        }

        return games;
    }

    private static List<UmodRequirement> ReadRequirements(JsonElement element, string location)
    {
        var items = ReadArray(element, location, 0, PackageLimits.MaxRequirements);
        var requirements = new List<UmodRequirement>(items.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < items.Count; i++)
        {
            var path = Item(location, i);
            var entry = ReadObject(items[i], path, RequirementProperties, RequirementProperties);
            var id = ReadId(entry["id"], Child(path, "id"));
            RequireUnique(seen, id, Child(path, "id"), "another requirement");
            requirements.Add(new UmodRequirement(id, ReadConstraint(entry["versionConstraint"], Child(path, "versionConstraint"))));
        }

        return requirements;
    }

    private static List<UmodFile> ReadFiles(
        JsonElement element,
        string location,
        int maxFiles,
        long maxFileBytes,
        long maxTotalBytes,
        int schemaVersion,
        string modId,
        UmodInstallerType installerType)
    {
        var items = ReadArray(element, location, 1, maxFiles);
        var files = new List<UmodFile>(items.Count);
        var sources = new HashSet<string>(StringComparer.Ordinal) { PackagePath.CollisionKey(PackageLimits.ManifestName) };

        // Destinations are unique ignoring case within a root (ADR 0015, section 2.5): the same text
        // under plugins and under patchers names two different files.
        var destinations = new HashSet<string>(StringComparer.Ordinal);
        var patcherDestinations = new HashSet<string>(StringComparer.Ordinal);
        var allowed = schemaVersion >= PackageLimits.FileRootSchemaVersion ? FileV2Properties : FileProperties;
        var patcherFiles = 0;
        long total = 0;
        for (var i = 0; i < items.Count; i++)
        {
            var path = Item(location, i);
            var entry = ReadObject(items[i], path, allowed, FileProperties);
            var sourcePath = Child(path, "source");
            var source = ReadPackagePath(entry["source"], sourcePath);
            RequireUnique(sources, PackagePath.CollisionKey(source), sourcePath, "the manifest or another source (ignoring case)");
            var fileRoot = UmodFileRoot.Plugins;
            if (entry.TryGetValue("root", out var rootElement))
            {
                var rootPath = Child(path, "root");
                fileRoot = ReadOneOf(rootElement, rootPath, PackageLimits.FileRoots) == "patchers"
                    ? UmodFileRoot.Patchers
                    : UmodFileRoot.Plugins;
                if (installerType != UmodInstallerType.BepInExPlugin)
                {
                    throw Error(rootPath, "is allowed only with the bepinex-plugin installer");
                }

                if (fileRoot == UmodFileRoot.Patchers && ++patcherFiles > PackageLimits.MaxPatcherFiles)
                {
                    throw Error(rootPath, $"makes more than {PackageLimits.MaxPatcherFiles} files use the patchers root");
                }
            }

            var destinationPath = Child(path, "destination");
            var destination = ReadPackagePath(entry["destination"], destinationPath);
            if (fileRoot == UmodFileRoot.Patchers)
            {
                RequirePatcherDestination(destination, destinationPath, modId);
                RequireUnique(
                    patcherDestinations,
                    PackagePath.CollisionKey(destination),
                    destinationPath,
                    "another patchers destination (ignoring case)");
            }
            else
            {
                RequireUnique(destinations, PackagePath.CollisionKey(destination), destinationPath, "another destination (ignoring case)");
            }

            var size = ReadInteger(entry["sizeBytes"], Child(path, "sizeBytes"), 0, maxFileBytes);
            total += size;
            if (total > maxTotalBytes)
            {
                throw Error(Child(path, "sizeBytes"), $"makes the declared files exceed {maxTotalBytes} bytes in total");
            }

            files.Add(new UmodFile(source, destination, size, ReadSha256(entry["sha256"], Child(path, "sha256")), fileRoot));
        }

        return files;
    }

    /// <summary>
    /// ADR 0015, section 2: a patchers destination is a file inside the folder named exactly after the
    /// mod ID (so it can only be <c>BepInEx\patchers\&lt;modId&gt;\...</c>), and BepInEx scans only
    /// <c>*.dll</c> files there. The package path rules were already checked.
    /// </summary>
    private static void RequirePatcherDestination(string destination, string location, string modId)
    {
        var separator = destination.IndexOf('/', StringComparison.Ordinal);
        if (separator < 0 || !string.Equals(destination[..separator], modId, StringComparison.Ordinal))
        {
            throw Error(location, "must be a file inside the folder named exactly like the mod ID under the patchers root");
        }

        if (!destination.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            throw Error(location, "must name a .dll file under the patchers root");
        }
    }

    private static string ReadPackagePath(JsonElement element, string location)
    {
        var value = ReadString(element, location);
        var reason = PackagePath.Validate(value);
        return reason is null ? value : throw Error(location, reason);
    }
}
