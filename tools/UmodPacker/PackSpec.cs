using System.Text.Json;
using Launcher.Catalog;

namespace Launcher.UmodPacker;

/// <summary>A pack spec or package that the packer refuses. The message is meant for the mod author.</summary>
internal sealed class PackingException : Exception
{
    public PackingException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

internal sealed record PackSpecGame(string GameId, string VersionConstraint);

internal sealed record PackSpecRequirement(string Id, string VersionConstraint);

internal sealed record PackSpecDependency(string ModId, string VersionConstraint, string Distribution);

/// <summary>
/// One payload file. <see cref="SourcePath"/> is the full local path of the file to pack; it is never
/// written into the package. <see cref="Destination"/> is relative to <see cref="Root"/>.
/// <see cref="Location"/> names the spec entry (<c>$.files[i].path</c>) in messages.
/// </summary>
internal sealed record PackSpecFile(string Location, string SourcePath, UmodFileRoot Root, string Destination)
{
    /// <summary>The archive entry name: the root folder name followed by the destination.</summary>
    public string EntryName => (Root == UmodFileRoot.Patchers ? "patchers/" : "plugins/") + Destination;
}

/// <summary>
/// What to pack. Only the <c>bepinex-plugin</c> installer is supported, because it is the only adapter
/// the launcher implements. The manifest values are copied as written; the launcher's
/// <see cref="UmodManifestReader"/> validates them. <see cref="BaseDirectory"/> is the full path of the
/// spec's folder, against which relative input paths were resolved.
/// </summary>
internal sealed record PackSpec(
    string ModId,
    string Version,
    IReadOnlyList<PackSpecGame> Games,
    IReadOnlyList<PackSpecDependency> Dependencies,
    IReadOnlyList<PackSpecRequirement> Requirements,
    IReadOnlyList<string> RequiredGameIds,
    IReadOnlyList<PackSpecFile> Files,
    string BaseDirectory);

/// <summary>
/// Reads a pack spec: strict UTF-8 JSON (no comments, trailing commas, duplicate or unknown
/// properties) of at most 1 MiB. A relative file <c>path</c> is resolved against the spec's folder.
/// </summary>
internal static class PackSpecReader
{
    internal const int MaxSpecBytes = 1024 * 1024;
    private const int MaxDepth = 16;

    private static readonly string[] RootProperties =
        ["modId", "version", "games", "dependencies", "requirements", "requiredGameIds", "files"];
    private static readonly string[] RootRequired = ["modId", "version", "games", "files"];
    private static readonly string[] GameProperties = ["gameId", "versionConstraint"];
    private static readonly string[] RequirementProperties = ["id", "versionConstraint"];
    private static readonly string[] DependencyProperties = ["modId", "versionConstraint", "distribution"];
    private static readonly string[] FileProperties = ["path", "root", "destination"];
    private static readonly string[] FileRequired = ["path", "destination"];

    public static PackSpec Read(string specPath)
    {
        var fullPath = Path.GetFullPath(specPath);
        var info = new FileInfo(fullPath);
        if (!info.Exists)
        {
            throw new PackingException("The pack spec file does not exist.");
        }

        if (info.Length > MaxSpecBytes)
        {
            throw new PackingException($"The pack spec exceeds {MaxSpecBytes} bytes.");
        }

        var baseDirectory = info.DirectoryName ?? throw new PackingException("The pack spec has no parent folder.");
        return Parse(File.ReadAllBytes(fullPath), baseDirectory);
    }

    internal static PackSpec Parse(ReadOnlyMemory<byte> utf8Json, string baseDirectory)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(
                utf8Json,
                new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = MaxDepth });
        }
        catch (JsonException exception)
        {
            throw new PackingException("The pack spec is not valid JSON.", exception);
        }

        using (document)
        {
            var root = ReadObject(document.RootElement, "$", RootProperties, RootRequired);
            var files = ReadArray(root["files"], "$.files").Select((item, index) => ReadFile(item, $"$.files[{index}]", baseDirectory)).ToList();
            return new PackSpec(
                ReadString(root["modId"], "$.modId"),
                ReadString(root["version"], "$.version"),
                ReadArray(root["games"], "$.games").Select((item, index) =>
                {
                    var game = ReadObject(item, $"$.games[{index}]", GameProperties, GameProperties);
                    return new PackSpecGame(
                        ReadString(game["gameId"], $"$.games[{index}].gameId"),
                        ReadString(game["versionConstraint"], $"$.games[{index}].versionConstraint"));
                }).ToList(),
                root.TryGetValue("dependencies", out var dependencies)
                    ? ReadArray(dependencies, "$.dependencies").Select((item, index) =>
                    {
                        var dependency = ReadObject(item, $"$.dependencies[{index}]", DependencyProperties, DependencyProperties);
                        return new PackSpecDependency(
                            ReadString(dependency["modId"], $"$.dependencies[{index}].modId"),
                            ReadString(dependency["versionConstraint"], $"$.dependencies[{index}].versionConstraint"),
                            ReadString(dependency["distribution"], $"$.dependencies[{index}].distribution"));
                    }).ToList()
                    : [],
                root.TryGetValue("requirements", out var requirements)
                    ? ReadArray(requirements, "$.requirements").Select((item, index) =>
                    {
                        var requirement = ReadObject(item, $"$.requirements[{index}]", RequirementProperties, RequirementProperties);
                        return new PackSpecRequirement(
                            ReadString(requirement["id"], $"$.requirements[{index}].id"),
                            ReadString(requirement["versionConstraint"], $"$.requirements[{index}].versionConstraint"));
                    }).ToList()
                    : [],
                root.TryGetValue("requiredGameIds", out var requiredGames)
                    ? ReadArray(requiredGames, "$.requiredGameIds").Select((item, index) => ReadString(item, $"$.requiredGameIds[{index}]")).ToList()
                    : [],
                files,
                baseDirectory);
        }
    }

    private static PackSpecFile ReadFile(JsonElement element, string location, string baseDirectory)
    {
        var file = ReadObject(element, location, FileProperties, FileRequired);
        var path = ReadString(file["path"], location + ".path");
        if (path.Length == 0 || path.IndexOf('\0', StringComparison.Ordinal) >= 0)
        {
            throw new PackingException($"{location}.path must name a file.");
        }

        // UNC, device, drive-relative and alternate-data-stream paths are refused before the path is
        // combined with the spec's folder, and the combined path is checked again (the folder itself could be
        // on a network share). Containment in the spec's folder is checked when the inputs are opened.
        var writtenRefusal = InputLocation.WrittenPathRefusal(path);
        if (writtenRefusal is not null)
        {
            throw new PackingException($"{location}.path {writtenRefusal}.");
        }

        var fullPath = Path.GetFullPath(path, baseDirectory);
        var fullRefusal = InputLocation.FullPathRefusal(fullPath);
        if (fullRefusal is not null)
        {
            throw new PackingException($"{location}.path {fullRefusal}.");
        }

        var root = UmodFileRoot.Plugins;
        if (file.TryGetValue("root", out var rootElement))
        {
            root = ReadString(rootElement, location + ".root") switch
            {
                "plugins" => UmodFileRoot.Plugins,
                "patchers" => UmodFileRoot.Patchers,
                _ => throw new PackingException($"{location}.root must be \"plugins\" or \"patchers\".")
            };
        }

        // The package path rules are checked here only for a clear message; the manifest reader and the
        // inspector check them again and stay authoritative.
        var destination = ReadString(file["destination"], location + ".destination");
        var reason = PackagePath.Validate(destination);
        if (reason is not null)
        {
            throw new PackingException($"{location}.destination {reason}.");
        }

        return new PackSpecFile(location + ".path", fullPath, root, destination);
    }

    private static Dictionary<string, JsonElement> ReadObject(
        JsonElement element, string location, string[] allowed, string[] required)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new PackingException($"{location} must be an object.");
        }

        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
            {
                throw new PackingException($"{location} has an unknown property '{property.Name}'.");
            }

            if (!properties.TryAdd(property.Name, property.Value))
            {
                throw new PackingException($"{location} has a duplicate property '{property.Name}'.");
            }
        }

        foreach (var name in required)
        {
            if (!properties.ContainsKey(name))
            {
                throw new PackingException($"{location} is missing the property '{name}'.");
            }
        }

        return properties;
    }

    private static List<JsonElement> ReadArray(JsonElement element, string location) =>
        element.ValueKind == JsonValueKind.Array
            ? element.EnumerateArray().ToList()
            : throw new PackingException($"{location} must be an array.");

    private static string ReadString(JsonElement element, string location) =>
        element.ValueKind == JsonValueKind.String
            ? element.GetString()!
            : throw new PackingException($"{location} must be a string.");
}
