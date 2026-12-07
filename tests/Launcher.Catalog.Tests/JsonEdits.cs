using System.Globalization;
using System.Text.Json.Nodes;

namespace Launcher.Catalog.Tests;

/// <summary>
/// Composable edits of a parsed test document. Paths are dot-separated property names
/// and array indexes, such as <c>mods.0.releases.1.version</c>; an empty path is the root.
/// Values are deep-cloned on every application, so one case can be built repeatedly.
/// </summary>
internal static class JsonEdits
{
    public static JsonNode Node(JsonObject root, string path)
    {
        JsonNode node = root;
        if (path.Length == 0)
        {
            return node;
        }

        foreach (var segment in path.Split('.'))
        {
            node = Child(node, segment) ?? throw new InvalidOperationException($"The test path '{path}' does not exist.");
        }

        return node;
    }

    /// <summary>Sets a property or array item; an index equal to the array length appends.</summary>
    public static Action<JsonObject> Set(string path, JsonNode? value) => root =>
    {
        var (parent, key) = Split(root, path);
        var clone = value?.DeepClone();
        if (parent is JsonArray array)
        {
            var index = int.Parse(key, CultureInfo.InvariantCulture);
            if (index == array.Count)
            {
                array.Add(clone);
            }
            else
            {
                array[index] = clone;
            }
        }
        else
        {
            parent.AsObject()[key] = clone;
        }
    };

    public static Action<JsonObject> Remove(string path) => root =>
    {
        var (parent, key) = Split(root, path);
        if (parent is JsonArray array)
        {
            array.RemoveAt(int.Parse(key, CultureInfo.InvariantCulture));
        }
        else if (!parent.AsObject().Remove(key))
        {
            throw new InvalidOperationException($"The test path '{path}' does not exist.");
        }
    };

    /// <summary>Moves a property of the object at <paramref name="path"/> to its front.</summary>
    public static Action<JsonObject> Front(string path, string name) => root => Node(root, path).AsObject().MoveToFront(name);

    public static Action<JsonObject> Do(params Action<JsonObject>[] edits) => root =>
    {
        foreach (var edit in edits)
        {
            edit(root);
        }
    };

    private static (JsonNode Parent, string Key) Split(JsonObject root, string path)
    {
        var dot = path.LastIndexOf('.');
        return dot < 0 ? (root, path) : (Node(root, path[..dot]), path[(dot + 1)..]);
    }

    private static JsonNode? Child(JsonNode node, string segment) =>
        node is JsonArray array ? array[int.Parse(segment, CultureInfo.InvariantCulture)] : node.AsObject()[segment];
}
