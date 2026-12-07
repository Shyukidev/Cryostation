using System.Text;
using System.Text.Json.Nodes;

namespace Launcher.Catalog.Tests;

/// <summary>
/// Builds test documents from a valid base. A mutation edits the parsed tree; raw bytes
/// then replace the quoted <see cref="RawToken"/> (as a property name or a value) so a
/// test can inject text that a JSON writer would never produce.
/// </summary>
internal static class TestDocuments
{
    public const string RawToken = "__raw__";

    public const string HashA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    public const string HashB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    public const string EmptySha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    public const string Catalog = """
        {
          "schemaVersion": 1,
          "revision": 7,
          "publishedAt": "2026-05-01T00:00:00Z",
          "games": [
            {
              "id": "game-one",
              "displayName": "Game One",
              "supportedPlatforms": ["windows"],
              "detectionMethods": [{ "type": "steam", "appId": 100 }, { "type": "manual" }],
              "launch": { "mode": "steam", "appId": 100, "arguments": ["-windowed"] }
            },
            {
              "id": "game-two",
              "displayName": "Game Two",
              "supportedPlatforms": ["windows", "linux"],
              "detectionMethods": [{ "type": "manual" }],
              "launch": { "mode": "direct", "executable": "bin/Game Two.exe", "arguments": [] }
            }
          ],
          "mods": [
            {
              "id": "mod-one",
              "displayName": "Mod One",
              "description": "First line.\nSecond line.",
              "publisher": "Owner",
              "supportedGameIds": ["game-one", "game-two"],
              "latestVersion": "1.0.0",
              "releases": [
                {
                  "version": "1.0.0",
                  "publishedAt": "2026-04-01T00:00:00Z",
                  "packageUrl": "https://example.com/packages/mod-one-1.0.0.umod?channel=stable",
                  "packageSha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                  "packageSizeBytes": 1234,
                  "changelog": "",
                  "compatibility": [
                    { "gameId": "game-one", "status": "verified", "gameVersionConstraint": ">=1.0.0 <2.0.0" }
                  ],
                  "dependencies": [
                    { "modId": "mod-two", "versionConstraint": "*", "distribution": "separate" },
                    { "modId": "bundled-library", "versionConstraint": "1.2.3", "distribution": "bundled" }
                  ]
                },
                {
                  "version": "0.9.0-beta.1",
                  "publishedAt": "2026-03-01T00:00:00Z",
                  "packageUrl": "https://example.com/packages/mod-one-0.9.0-beta.1.umod",
                  "packageSha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                  "packageSizeBytes": 1,
                  "changelog": "- Beta.",
                  "compatibility": [],
                  "dependencies": []
                }
              ]
            },
            {
              "id": "mod-two",
              "displayName": "Mod Two",
              "description": "Library.",
              "publisher": "Owner",
              "supportedGameIds": ["game-one"],
              "latestVersion": null,
              "releases": []
            }
          ]
        }
        """;

    public const string Manifest = """
        {
          "schemaVersion": 1,
          "modId": "mod-one",
          "version": "1.0.0",
          "installer": { "type": "bepinex-plugin" },
          "games": [{ "gameId": "game-one", "versionConstraint": "*" }],
          "dependencies": [{ "modId": "mod-two", "versionConstraint": ">=1.0.0", "distribution": "separate" }],
          "requirements": [{ "id": "bepinex", "versionConstraint": ">=5.4.0 <6.0.0" }],
          "files": [
            {
              "source": "payload/ModOne.dll",
              "destination": "ModOne/ModOne.dll",
              "sizeBytes": 3,
              "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
            },
            {
              "source": "payload/readme.txt",
              "destination": "ModOne/readme.txt",
              "sizeBytes": 0,
              "sha256": "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
            }
          ]
        }
        """;

    public static byte[] Build(string baseJson, Action<JsonObject>? mutate = null, byte[]? raw = null)
    {
        var root = JsonNode.Parse(baseJson)!.AsObject();
        mutate?.Invoke(root);
        var text = root.ToJsonString();
        if (raw is null)
        {
            return Encoding.UTF8.GetBytes(text);
        }

        var token = $"\"{RawToken}\"";
        var index = text.IndexOf(token, StringComparison.Ordinal);
        Assert.True(index >= 0, "The mutation must place the raw token.");
        return
        [
            .. Encoding.UTF8.GetBytes(text[..index]),
            .. raw,
            .. Encoding.UTF8.GetBytes(text[(index + token.Length)..])
        ];
    }

    public static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    public static JsonObject At(this JsonObject root, string path)
    {
        JsonNode node = root;
        foreach (var segment in path.Split('.'))
        {
            node = int.TryParse(segment, out var index) ? node[index]! : node[segment]!;
        }

        return node.AsObject();
    }

    public static JsonArray Repeat(int count, Func<int, JsonNode?> item) =>
        new(Enumerable.Range(0, count).Select(item).ToArray());

    /// <summary>Moves a property to the front so a reader encounters it first.</summary>
    public static JsonObject MoveToFront(this JsonObject node, string name)
    {
        var entries = node.Select(pair => (pair.Key, Value: pair.Value?.DeepClone())).ToList();
        node.Clear();
        foreach (var (key, value) in entries.Where(entry => entry.Key == name).Concat(entries.Where(entry => entry.Key != name)))
        {
            node[key] = value;
        }

        return node;
    }
}
