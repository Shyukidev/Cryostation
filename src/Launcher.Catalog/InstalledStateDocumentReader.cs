using System.Text.Json;
using Launcher.Core.Mods;
using static Launcher.Catalog.StrictJson;

namespace Launcher.Catalog;

/// <summary>
/// Reads and fully validates the development-only installed-state preview document that
/// <c>--dev-installed-state</c> supplies. It lists mods to show as installed so that the update
/// and installed-mod views can be reviewed; nothing is installed, and the production launcher
/// reports no installed mods. It is strict like the catalog reader: a single object with
/// <c>schemaVersion</c> 1 and <c>installedMods</c>, each entry a <c>gameId</c>, <c>modId</c>, and
/// SemVer <c>version</c>, unique per game and mod.
/// </summary>
public static class InstalledStateDocumentReader
{
    internal static readonly string[] RootProperties = ["schemaVersion", "installedMods"];
    internal static readonly string[] ModProperties = ["gameId", "modId", "version"];

    public static IReadOnlyList<InstalledModInfo> Read(ReadOnlyMemory<byte> utf8Json)
    {
        using var document = Parse(utf8Json, InstalledStateLimits.MaxDocumentBytes, InstalledStateLimits.MaxDepth);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Error("$", "must be an object");
        }

        if (!TryGetProperty(root, "$", "schemaVersion", out var schemaElement))
        {
            throw Error("$", "is missing required property 'schemaVersion'");
        }

        ReadInteger(schemaElement, "$.schemaVersion", InstalledStateLimits.SchemaVersion, InstalledStateLimits.SchemaVersion);
        var properties = ReadObject(root, "$", RootProperties, RootProperties);
        var items = ReadArray(properties["installedMods"], "$.installedMods", 0, InstalledStateLimits.MaxMods);
        var mods = new List<InstalledModInfo>(items.Count);
        var seen = new HashSet<(string GameId, string ModId)>();
        for (var i = 0; i < items.Count; i++)
        {
            var path = Item("$.installedMods", i);
            var mod = ReadObject(items[i], path, ModProperties, ModProperties);
            var gameId = ReadId(mod["gameId"], Child(path, "gameId"));
            var modId = ReadId(mod["modId"], Child(path, "modId"));
            var version = ReadVersion(mod["version"], Child(path, "version"));
            RequireUnique(seen, (gameId, modId), path, "another entry for the same game and mod");
            mods.Add(new InstalledModInfo(gameId, modId, version));
        }

        return mods;
    }
}
