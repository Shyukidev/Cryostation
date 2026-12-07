using System.Globalization;
using System.Text.Json.Nodes;
using static Launcher.Catalog.Tests.JsonEdits;
using static Launcher.Catalog.Tests.Reasons;
using static Launcher.Catalog.Tests.SchemaVerdict;

namespace Launcher.Catalog.Tests;

/// <summary>
/// UMOD v2 manifests (ADR 0015): v1 plus the optional per-file <c>root</c>. Each reject case states
/// the reader's exact location and reason and how <c>catalog/umod.v2.schema.json</c> treats it.
/// </summary>
public static class ManifestV2Cases
{
    public const string Base = """
        {
          "schemaVersion": 2,
          "modId": "mod-one",
          "version": "1.0.0",
          "installer": { "type": "bepinex-plugin" },
          "games": [{ "gameId": "game-one", "versionConstraint": "*" }],
          "dependencies": [],
          "requirements": [{ "id": "bepinex", "versionConstraint": ">=5.4.21 <6.0.0" }],
          "files": [
            {
              "source": "payload/ModOne.dll",
              "destination": "ModOne/ModOne.dll",
              "sizeBytes": 3,
              "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
            },
            {
              "source": "payload/readme.txt",
              "root": "plugins",
              "destination": "ModOne/readme.txt",
              "sizeBytes": 0,
              "sha256": "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
            },
            {
              "source": "patchers/ModOne.Preloader.dll",
              "root": "patchers",
              "destination": "mod-one/ModOne.Preloader.dll",
              "sizeBytes": 3,
              "sha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
            }
          ]
        }
        """;

    public const string PatcherFolder = "must be a file inside the folder named exactly like the mod ID under the patchers root";
    public const string PatcherDll = "must name a .dll file under the patchers root";
    public const string RootInstaller = "is allowed only with the bepinex-plugin installer";
    public const string DuplicatePatcher = "duplicates another patchers destination (ignoring case)";
    public const string DuplicateDestination = "duplicates another destination (ignoring case)";

    internal static CaseSet All { get; } = Create();

    public static TheoryData<string> RejectNames => TestData.Names(All.Rejects.Keys);

    public static TheoryData<string> AcceptNames => TestData.Names(All.Accepts.Keys);

    public static TheoryData<string> SchemaRejectNames => WithVerdict(SchemaVerdict.Rejects);

    public static TheoryData<string> SchemaRejectWithOtherDefectsNames => WithVerdict(RejectsWithOtherDefects);

    public static TheoryData<string> ReaderOnlyNames => WithVerdict(ReaderOnly);

    internal static JsonObject Patcher(int index, string? destination = null)
    {
        var name = index.ToString("D4", CultureInfo.InvariantCulture);
        return new JsonObject
        {
            ["source"] = $"patchers/p{name}.dll",
            ["root"] = "patchers",
            ["destination"] = destination ?? $"mod-one/p{name}.dll",
            ["sizeBytes"] = 0,
            ["sha256"] = TestDocuments.EmptySha256
        };
    }

    /// <summary>The two plugin files of <see cref="Base"/> followed by <paramref name="count"/> patcher files.</summary>
    private static Action<JsonObject> WithPatchers(int count) => root =>
    {
        var files = root["files"]!.AsArray();
        files.RemoveAt(2);
        for (var i = 0; i < count; i++)
        {
            files.Add(Patcher(i));
        }
    };

    private static Action<JsonObject> AddFile(JsonObject file) => root => root["files"]!.AsArray().Add(file.DeepClone());

    private static TheoryData<string> WithVerdict(SchemaVerdict verdict) =>
        TestData.Names(All.Rejects.Where(pair => pair.Value.Schema == verdict).Select(pair => pair.Key));

    private static CaseSet Create()
    {
        var set = new CaseSet(Base);
        set.Accept("base");
        set.Accept("without-patchers", Remove("files.2"));
        set.Accept("without-any-root", Do(Remove("files.2"), Remove("files.1.root")));
        set.Accept("patchers-dll-uppercase", Set("files.2.destination", "mod-one/ModOne.Preloader.DLL"));
        set.Accept("patchers-dll-mixed-case", Set("files.2.destination", "mod-one/ModOne.Preloader.Dll"));
        set.Accept("patchers-nested-helper", AddFile(Patcher(1, "mod-one/lib/Helper.dll")));
        set.Accept("patchers-at-limit", WithPatchers(PackageLimits.MaxPatcherFiles));
        set.Accept(
            "same-destination-in-both-roots",
            Set("files.1", new JsonObject
            {
                ["source"] = "payload/copy.dll",
                ["destination"] = "mod-one/ModOne.Preloader.dll",
                ["sizeBytes"] = 0,
                ["sha256"] = TestDocuments.EmptySha256
            }));
        set.Accept("plugins-folder-named-patchers", Set("files.0.destination", "patchers/ModOne.dll"));
        set.Accept("root-before-source", Front("files.2", "root"));

        AddVersionAndInstaller(set);
        AddRoot(set);
        AddPatcherDestination(set);
        return set;
    }

    private static void AddVersionAndInstaller(CaseSet set)
    {
        set.Reject("schemaVersion-3", Set("schemaVersion", 3), "$.schemaVersion", Between(1, 2));
        set.Reject(
            "installer-type-patcher",
            Set("installer.type", "patcher"),
            "$.installer.type",
            "'patcher' is reserved and not supported by UMOD v2");
        set.Reject("file-unsupported-property", Set("files.2.mode", "0755"), "$.files[2]", Unsupported("mode"));
        set.Reject(
            "root-with-file-overlay",
            Set("installer", new JsonObject { ["type"] = "file-overlay", ["root"] = "game-root" }),
            "$.files[1].root",
            RootInstaller,
            ReaderOnly);
        set.Reject(
            "plugins-root-with-file-overlay",
            Do(Remove("files.2"), Set("installer", new JsonObject { ["type"] = "file-overlay", ["root"] = "managed-profile" })),
            "$.files[1].root",
            RootInstaller,
            ReaderOnly);
        set.Accept(
            "file-overlay-without-root",
            Do(Remove("files.2"), Remove("files.1.root"), Set("installer", new JsonObject { ["type"] = "file-overlay", ["root"] = "game-root" })));
    }

    private static void AddRoot(CaseSet set)
    {
        var roots = OneOf("plugins", "patchers");
        set.Reject("root-unknown", Set("files.2.root", "game-root"), "$.files[2].root", roots);
        set.Reject("root-bepinex", Set("files.2.root", "bepinex"), "$.files[2].root", roots);
        set.Reject("root-case", Set("files.2.root", "Patchers"), "$.files[2].root", roots);
        set.Reject("root-number", Set("files.2.root", 1), "$.files[2].root", MustBeString);
        set.Reject("root-null", Set("files.2.root", null), "$.files[2].root", MustBeString);
        set.Reject(
            "root-checked-before-destination",
            Do(Set("files.2.root", "core"), Set("files.2.destination", "")),
            "$.files[2].root",
            roots,
            RejectsWithOtherDefects);
        set.Reject(
            "source-checked-before-root",
            Do(Set("files.2.source", ""), Set("files.2.root", "core")),
            "$.files[2].source",
            PathReasons.Empty,
            RejectsWithOtherDefects);
        set.Reject(
            "patchers-too-many",
            WithPatchers(PackageLimits.MaxPatcherFiles + 1),
            $"$.files[{PackageLimits.MaxPatcherFiles + 2}].root",
            $"makes more than {PackageLimits.MaxPatcherFiles} files use the patchers root",
            ReaderOnly);
    }

    private static void AddPatcherDestination(CaseSet set)
    {
        const string destination = "$.files[2].destination";
        set.Reject("patchers-directly-in-root", Set("files.2.destination", "ModOne.Preloader.dll"), destination, PatcherFolder);
        set.Reject("patchers-mod-id-only", Set("files.2.destination", "mod-one"), destination, PatcherFolder);
        set.Reject("patchers-other-mod", Set("files.2.destination", "mod-two/ModOne.Preloader.dll"), destination, PatcherFolder, ReaderOnly);
        set.Reject("patchers-mod-id-case", Set("files.2.destination", "Mod-One/ModOne.Preloader.dll"), destination, PatcherFolder, ReaderOnly);
        set.Reject("patchers-mod-id-prefix", Set("files.2.destination", "mod-onex/ModOne.Preloader.dll"), destination, PatcherFolder, ReaderOnly);
        set.Reject("patchers-mod-id-stem", Set("files.2.destination", "mod/ModOne.Preloader.dll"), destination, PatcherFolder, ReaderOnly);
        set.Reject("patchers-other-folder", Set("files.2.destination", "lib/mod-one/ModOne.Preloader.dll"), destination, PatcherFolder, ReaderOnly);
        set.Reject("patchers-not-dll", Set("files.2.destination", "mod-one/readme.txt"), destination, PatcherDll);
        set.Reject("patchers-dll-folder", Set("files.2.destination", "mod-one/x.dll/readme.txt"), destination, PatcherDll);
        set.Reject("patchers-dll-suffix", Set("files.2.destination", "mod-one/ModOne.dll.bak"), destination, PatcherDll);
        set.Reject("patchers-traversal", Set("files.2.destination", "mod-one/../evil.dll"), destination, PathReasons.DotComponent);
        set.Reject("patchers-backslash", Set("files.2.destination", "mod-one\\evil.dll"), destination, PathReasons.ForbiddenCharacter);
        set.Reject("patchers-absolute", Set("files.2.destination", "/mod-one/evil.dll"), destination, PathReasons.EmptyComponent);
        set.Reject(
            "patchers-duplicate-case",
            AddFile(Patcher(1, "mod-one/MODONE.PRELOADER.dll")),
            "$.files[3].destination",
            DuplicatePatcher,
            ReaderOnly);
        set.Reject(
            "plugins-duplicate-case",
            Set("files.1.destination", "modone/MODONE.dll"),
            "$.files[1].destination",
            DuplicateDestination,
            ReaderOnly);
    }
}
