using System.Globalization;
using System.Text.Json.Nodes;
using static Launcher.Catalog.Tests.JsonEdits;
using static Launcher.Catalog.Tests.Reasons;
using static Launcher.Catalog.Tests.SchemaVerdict;

namespace Launcher.Catalog.Tests;

/// <summary>
/// Manifest documents derived from <see cref="TestDocuments.Manifest"/>. Each reject case
/// states the reader's exact location and reason and how the published schema treats it.
/// </summary>
public static class ManifestCases
{
    public const long MaxFileBytes = 268_435_456;
    public const long MaxTotalBytes = 1_073_741_824;

    private const string Raw = TestDocuments.RawToken;
    private const string LoneSurrogate = "\"\\uD800\"";
    private const string Reserved = "'patcher' is reserved and not supported by UMOD v1";
    private const string DuplicateSource = "duplicates the manifest or another source (ignoring case)";
    private const string DuplicateDestination = "duplicates another destination (ignoring case)";

    internal static CaseSet All { get; } = Create();

    public static TheoryData<string> RejectNames => TestData.Names(All.Rejects.Keys);

    public static TheoryData<string> AcceptNames => TestData.Names(All.Accepts.Keys);

    public static TheoryData<string> SchemaRejectNames => WithVerdict(SchemaVerdict.Rejects);

    public static TheoryData<string> SchemaRejectWithOtherDefectsNames => WithVerdict(RejectsWithOtherDefects);

    public static TheoryData<string> ReaderOnlyNames => WithVerdict(ReaderOnly);

    internal static JsonObject File(int index, long sizeBytes = 0, string sha256 = TestDocuments.EmptySha256)
    {
        var name = index.ToString("D4", CultureInfo.InvariantCulture);
        return new JsonObject
        {
            ["source"] = $"payload/f{name}.bin",
            ["destination"] = $"Mod/f{name}.bin",
            ["sizeBytes"] = sizeBytes,
            ["sha256"] = sha256
        };
    }

    internal static JsonArray Files(int count, long sizeBytes = 0) => TestDocuments.Repeat(count, i => File(i, sizeBytes));

    private static JsonObject Game(string gameId, string constraint = "*") =>
        new() { ["gameId"] = gameId, ["versionConstraint"] = constraint };

    private static JsonObject Requirement(string id, string constraint = "*") =>
        new() { ["id"] = id, ["versionConstraint"] = constraint };

    private static JsonObject Dependency(string modId, string distribution, string constraint = "*") =>
        new() { ["modId"] = modId, ["versionConstraint"] = constraint, ["distribution"] = distribution };

    private static JsonObject Overlay(string root) => new() { ["type"] = "file-overlay", ["root"] = root };

    private static TheoryData<string> WithVerdict(SchemaVerdict verdict) =>
        TestData.Names(All.Rejects.Where(pair => pair.Value.Schema == verdict).Select(pair => pair.Key));

    private static CaseSet Create()
    {
        var set = new CaseSet(TestDocuments.Manifest);
        set.Accept("base");
        AddRoot(set);
        AddInstaller(set);
        AddGamesAndRequirements(set);
        AddDependencies(set);
        AddFiles(set);
        return set;
    }

    private static void AddRoot(CaseSet set)
    {
        set.RejectDocument("root-array", "[]", "$", MustBeObject);
        set.RejectDocument("root-string", "\"umod\"", "$", MustBeObject);
        set.Reject("schemaVersion-missing", Remove("schemaVersion"), "$", Missing("schemaVersion"));
        // Version 2 (ADR 0015) is read by the same reader; its cases are in ManifestV2Cases.
        set.Reject("schemaVersion-0", Set("schemaVersion", 0), "$.schemaVersion", Between(1, 2));
        set.Reject("schemaVersion-3", Set("schemaVersion", 3), "$.schemaVersion", Between(1, 2));
        set.Reject("schemaVersion-string", Set("schemaVersion", "1"), "$.schemaVersion", MustBeInteger);
        set.RejectRaw("schemaVersion-fraction", Set("schemaVersion", Raw), "1.0", "$.schemaVersion", MustBeInteger, ReaderOnly);
        set.Reject(
            "schemaVersion-checked-before-properties",
            Do(Set("extra", 1), Front("", "extra"), Set("schemaVersion", 3)),
            "$.schemaVersion",
            Between(1, 2),
            RejectsWithOtherDefects);
        set.Reject("root-unsupported-property", Set("extra", 1), "$", Unsupported("extra"));
        set.Reject("root-unsupported-command", Set("command", "install.bat"), "$", Unsupported("command"));
        set.RejectRaw("root-duplicate-property", Set(Raw, "mod-two"), "\"modId\"", "$.modId", Duplicated, NotApplicable);
        set.RejectRaw("root-invalid-name", Set(Raw, 1), LoneSurrogate, "$", InvalidName, NotApplicable);
        set.Accept("root-properties-reordered", Do(Front("", "files"), Front("", "installer")));

        set.Reject("modId-missing", Remove("modId"), "$", Missing("modId"));
        set.Reject("modId-number", Set("modId", 1), "$.modId", MustBeString);
        set.Reject("modId-display-name", Set("modId", "Mod One"), "$.modId", StableIdFormat);
        set.Reject("modId-too-long", Set("modId", new string('a', 65)), "$.modId", StableIdFormat);
        set.RejectRaw("modId-invalid-unicode", Set("modId", Raw), LoneSurrogate, "$.modId", InvalidUnicode, NotApplicable);
        set.Accept("modId-at-limit", Set("modId", new string('a', 64)));

        set.Reject("version-missing", Remove("version"), "$", Missing("version"));
        set.Reject("version-number", Set("version", 1), "$.version", MustBeString);
        set.Reject("version-two-parts", Set("version", "1.0"), "$.version", VersionFormat);
        set.Reject("version-leading-zero", Set("version", "01.0.0"), "$.version", VersionFormat);
        set.Reject("version-prefixed", Set("version", "v1.0.0"), "$.version", VersionFormat);
        set.Reject("version-too-long", Set("version", "1.0.0-" + new string('a', 123)), "$.version", VersionFormat);
        set.Reject("version-overflow", Set("version", "99999999999999999999.0.0"), "$.version", VersionFormat, ReaderOnly);
        set.Accept("version-at-length-limit", Set("version", "1.0.0-" + new string('a', 122)));
        set.Accept("version-prerelease", Set("version", "1.0.0-beta.1"));
        set.Accept("version-build-metadata", Set("version", "1.0.0+build.5"));
    }

    private static void AddInstaller(CaseSet set)
    {
        var types = OneOf("bepinex-plugin", "file-overlay");
        var roots = OneOf("game-root", "managed-profile");
        set.Reject("installer-missing", Remove("installer"), "$", Missing("installer"));
        set.Reject("installer-string", Set("installer", "bepinex-plugin"), "$.installer", MustBeObject);
        set.Reject("installer-type-missing", Set("installer", new JsonObject()), "$.installer", Missing("type"));
        set.Reject(
            "installer-type-checked-before-properties",
            Set("installer", new JsonObject { ["root"] = "game-root" }),
            "$.installer",
            Missing("type"));
        set.Reject("installer-type-null", Set("installer.type", null), "$.installer.type", MustBeString);
        set.Reject("installer-type-number", Set("installer.type", 1), "$.installer.type", MustBeString);
        set.Reject("installer-type-unknown", Set("installer.type", "script"), "$.installer.type", types);
        set.Reject("installer-type-case", Set("installer.type", "BepInEx-Plugin"), "$.installer.type", types);
        set.Reject("installer-type-patcher", Set("installer.type", "patcher"), "$.installer.type", Reserved);
        set.Reject(
            "installer-type-patcher-before-properties",
            Set("installer", new JsonObject { ["command"] = "patch.exe", ["type"] = "patcher" }),
            "$.installer.type",
            Reserved);
        set.Reject("installer-type-patcher-case", Set("installer.type", "Patcher"), "$.installer.type", types);
        set.Reject("installer-bepinex-root", Set("installer.root", "game-root"), "$.installer", Unsupported("root"));
        set.Reject("installer-bepinex-arguments", Set("installer.arguments", "-x"), "$.installer", Unsupported("arguments"));
        set.RejectRaw(
            "installer-duplicate-type",
            Set($"installer.{Raw}", "bepinex-plugin"),
            "\"type\"",
            "$.installer.type",
            Duplicated,
            NotApplicable);
        set.Reject(
            "installer-overlay-root-missing",
            Set("installer", new JsonObject { ["type"] = "file-overlay" }),
            "$.installer",
            Missing("root"));
        set.Reject("installer-overlay-root-unknown", Set("installer", Overlay("documents")), "$.installer.root", roots);
        set.Reject(
            "installer-overlay-root-number",
            Do(Set("installer", Overlay("game-root")), Set("installer.root", 1)),
            "$.installer.root",
            MustBeString);
        set.Reject(
            "installer-overlay-unsupported-property",
            Do(Set("installer", Overlay("game-root")), Set("installer.path", "BepInEx")),
            "$.installer",
            Unsupported("path"));
        set.Accept("installer-overlay-game-root", Set("installer", Overlay("game-root")));
        set.Accept("installer-overlay-managed-profile", Set("installer", Overlay("managed-profile")));
    }

    private static void AddGamesAndRequirements(CaseSet set)
    {
        set.Reject("games-missing", Remove("games"), "$", Missing("games"));
        set.Reject("games-not-array", Set("games", Game("game-one")), "$.games", MustBeArray);
        set.Reject("games-empty", Set("games", new JsonArray()), "$.games", Items(1, 64));
        set.Reject("games-too-many", Set("games", TestDocuments.Repeat(65, i => Game($"game-{i}"))), "$.games", Items(1, 64));
        set.Reject("game-not-object", Set("games.0", "game-one"), "$.games[0]", MustBeObject);
        set.Reject("game-constraint-missing", Remove("games.0.versionConstraint"), "$.games[0]", Missing("versionConstraint"));
        set.Reject("game-unsupported-property", Set("games.0.status", "verified"), "$.games[0]", Unsupported("status"));
        set.Reject("game-id-display-name", Set("games.0.gameId", "Game One"), "$.games[0].gameId", StableIdFormat);
        set.Reject(
            "game-id-duplicate", Set("games.1", Game("game-one", "1.0.0")), "$.games[1].gameId", "duplicates another game ID", ReaderOnly);
        set.Reject("game-constraint-invalid", Set("games.0.versionConstraint", "latest"), "$.games[0].versionConstraint", ConstraintFormat);
        set.Reject(
            "game-constraint-unsatisfiable",
            Set("games.0.versionConstraint", ">=2.0.0 <1.0.0"),
            "$.games[0].versionConstraint",
            ConstraintFormat,
            ReaderOnly);
        set.Accept("games-two", Set("games.1", Game("game-two", ">=1.0.0 <2.0.0")));
        set.Accept("games-at-limit", Set("games", TestDocuments.Repeat(64, i => Game($"game-{i}"))));

        set.Reject("requirements-not-array", Set("requirements", new JsonObject()), "$.requirements", MustBeArray);
        set.Reject("requirements-null", Set("requirements", null), "$.requirements", MustBeArray);
        set.Reject(
            "requirements-too-many",
            Set("requirements", TestDocuments.Repeat(33, i => Requirement($"requirement-{i}"))),
            "$.requirements",
            Items(0, 32));
        set.Reject("requirement-not-object", Set("requirements.0", "bepinex"), "$.requirements[0]", MustBeObject);
        set.Reject(
            "requirement-constraint-missing", Remove("requirements.0.versionConstraint"), "$.requirements[0]", Missing("versionConstraint"));
        set.Reject(
            "requirement-unsupported-property",
            Set("requirements.0.url", "https://example.com/bepinex.zip"),
            "$.requirements[0]",
            Unsupported("url"));
        set.Reject("requirement-id-display-name", Set("requirements.0.id", "BepInEx"), "$.requirements[0].id", StableIdFormat);
        set.Reject(
            "requirement-duplicate",
            Set("requirements.1", Requirement("bepinex")),
            "$.requirements[1].id",
            "duplicates another requirement",
            ReaderOnly);
        set.Reject(
            "requirement-constraint-invalid",
            Set("requirements.0.versionConstraint", "5.x"),
            "$.requirements[0].versionConstraint",
            ConstraintFormat);
        set.Accept("requirements-omitted", Remove("requirements"));
        set.Accept("requirements-empty", Set("requirements", new JsonArray()));
        set.Accept("requirements-at-limit", Set("requirements", TestDocuments.Repeat(32, i => Requirement($"requirement-{i}"))));

        set.Reject("requiredGameIds-not-array", Set("requiredGameIds", "cloverpit"), "$.requiredGameIds", MustBeArray);
        set.Reject("requiredGameIds-null", Set("requiredGameIds", null), "$.requiredGameIds", MustBeArray);
        set.Reject(
            "requiredGameIds-too-many",
            Set("requiredGameIds", TestDocuments.Repeat(9, i => $"game-{i}")),
            "$.requiredGameIds",
            Items(0, 8));
        set.Reject("requiredGameIds-item-not-string", Set("requiredGameIds", new JsonArray(1)), "$.requiredGameIds[0]", MustBeString);
        set.Reject(
            "requiredGameIds-item-display-name", Set("requiredGameIds", new JsonArray("CloverPit")), "$.requiredGameIds[0]", StableIdFormat);
        set.Reject("requiredGameIds-item-empty", Set("requiredGameIds", new JsonArray("")), "$.requiredGameIds[0]", StableIdFormat);
        set.Reject(
            "requiredGameIds-duplicate",
            Set("requiredGameIds", new JsonArray("cloverpit", "cloverpit")),
            "$.requiredGameIds[1]",
            "duplicates another required game");
        set.Accept("requiredGameIds-empty", Set("requiredGameIds", new JsonArray()));
        set.Accept("requiredGameIds-single", Set("requiredGameIds", new JsonArray("cloverpit")));
        set.Accept("requiredGameIds-target-and-prerequisite", Set("requiredGameIds", new JsonArray("game-one", "cloverpit")));
        set.Accept("requiredGameIds-at-limit", Set("requiredGameIds", TestDocuments.Repeat(8, i => $"game-{i}")));
    }

    private static void AddDependencies(CaseSet set)
    {
        set.Reject("dependencies-missing", Remove("dependencies"), "$", Missing("dependencies"));
        set.Reject("dependencies-not-array", Set("dependencies", "mod-two"), "$.dependencies", MustBeArray);
        set.Reject(
            "dependencies-too-many",
            Set("dependencies", TestDocuments.Repeat(65, i => Dependency($"library-{i}", "bundled"))),
            "$.dependencies",
            Items(0, 64));
        set.Reject("dependency-not-object", Set("dependencies.0", "mod-two"), "$.dependencies[0]", MustBeObject);
        set.Reject(
            "dependency-unsupported-property", Set("dependencies.0.optional", true), "$.dependencies[0]", Unsupported("optional"));
        set.Reject(
            "dependency-self",
            Set("dependencies.0.modId", "mod-one"),
            "$.dependencies[0].modId",
            "must not reference the mod itself",
            ReaderOnly);
        set.Reject(
            "dependency-duplicate",
            Set("dependencies.1", Dependency("mod-two", "bundled")),
            "$.dependencies[1].modId",
            "duplicates another dependency",
            ReaderOnly);
        set.Reject(
            "dependency-distribution-unknown",
            Set("dependencies.0.distribution", "optional"),
            "$.dependencies[0].distribution",
            OneOf("bundled", "separate"));
        set.Reject(
            "dependency-constraint-invalid",
            Set("dependencies.0.versionConstraint", "^1.0.0"),
            "$.dependencies[0].versionConstraint",
            ConstraintFormat);
        set.Accept("dependencies-empty", Set("dependencies", new JsonArray()));
        set.Accept("dependency-separate-outside-any-catalog", Set("dependencies.0.modId", "not-in-a-catalog"));
        set.Accept(
            "dependencies-at-limit", Set("dependencies", TestDocuments.Repeat(64, i => Dependency($"library-{i}", "bundled"))));
    }

    private static void AddFiles(CaseSet set)
    {
        set.Reject("files-missing", Remove("files"), "$", Missing("files"));
        set.Reject("files-not-array", Set("files", File(0)), "$.files", MustBeArray);
        set.Reject("files-empty", Set("files", new JsonArray()), "$.files", Items(1, 2047));
        set.Reject("files-too-many", Set("files", Files(2048)), "$.files", Items(1, 2047));
        set.Reject("file-not-object", Set("files.0", "payload/ModOne.dll"), "$.files[0]", MustBeObject);
        set.Reject("file-sha256-missing", Remove("files.0.sha256"), "$.files[0]", Missing("sha256"));
        set.Reject("file-unsupported-property", Set("files.0.mode", "0755"), "$.files[0]", Unsupported("mode"));
        set.Reject("file-unsupported-command", Set("files.0.run", true), "$.files[0]", Unsupported("run"));
        set.Accept("files-at-limit", Set("files", Files(2047)));

        const string source = "$.files[0].source";
        set.Reject("file-source-number", Set("files.0.source", 1), source, MustBeString);
        set.Reject("file-source-empty", Set("files.0.source", ""), source, PathReasons.Empty);
        set.Reject("file-source-absolute", Set("files.0.source", "/payload/ModOne.dll"), source, PathReasons.EmptyComponent);
        set.Reject("file-source-drive", Set("files.0.source", "C:/payload/ModOne.dll"), source, PathReasons.ForbiddenCharacter);
        set.Reject("file-source-backslash", Set("files.0.source", "payload\\ModOne.dll"), source, PathReasons.ForbiddenCharacter);
        set.Reject("file-source-traversal", Set("files.0.source", "../ModOne.dll"), source, PathReasons.DotComponent);
        set.Reject("file-source-manifest", Set("files.0.source", "umod.json"), source, DuplicateSource);
        set.Reject("file-source-manifest-case", Set("files.0.source", "UMOD.Json"), source, DuplicateSource);
        set.Reject(
            "file-source-duplicate", Set("files.1.source", "payload/ModOne.dll"), "$.files[1].source", DuplicateSource, ReaderOnly);
        set.Reject(
            "file-source-duplicate-case", Set("files.1.source", "PAYLOAD/modone.DLL"), "$.files[1].source", DuplicateSource, ReaderOnly);
        set.Accept("file-source-nested-manifest-name", Set("files.1.source", "payload/umod.json"));
        set.Accept("file-source-equals-destination", Set("files.0.source", "ModOne/ModOne.dll"));

        const string destination = "$.files[0].destination";
        set.Reject("file-destination-missing", Remove("files.0.destination"), "$.files[0]", Missing("destination"));
        set.Reject("file-destination-traversal", Set("files.0.destination", "../../evil.dll"), destination, PathReasons.DotComponent);
        set.Reject("file-destination-absolute", Set("files.0.destination", "/Windows/evil.dll"), destination, PathReasons.EmptyComponent);
        set.Reject("file-destination-unc", Set("files.0.destination", "\\\\server\\share"), destination, PathReasons.ForbiddenCharacter);
        set.Reject("file-destination-stream", Set("files.0.destination", "ModOne.dll:hidden"), destination, PathReasons.ForbiddenCharacter);
        set.Reject("file-destination-device", Set("files.0.destination", "ModOne/CON.txt"), destination, PathReasons.DeviceName);
        set.Reject("file-destination-trailing-dot", Set("files.0.destination", "ModOne/readme."), destination, PathReasons.ComponentEdge);
        set.Reject("file-destination-short-name", Set("files.0.destination", "MODONE~1/ModOne.dll"), destination, PathReasons.ShortName);
        set.Reject(
            "file-destination-duplicate",
            Set("files.1.destination", "ModOne/ModOne.dll"),
            "$.files[1].destination",
            DuplicateDestination,
            ReaderOnly);
        set.Reject(
            "file-destination-duplicate-case",
            Set("files.1.destination", "modone/MODONE.dll"),
            "$.files[1].destination",
            DuplicateDestination,
            ReaderOnly);
        set.Reject(
            "file-source-checked-before-destination",
            Do(Set("files.0.source", ""), Set("files.0.destination", "")),
            source,
            PathReasons.Empty,
            RejectsWithOtherDefects);
        set.Reject(
            "file-destination-checked-before-size",
            Do(Set("files.0.destination", ""), Set("files.0.sizeBytes", -1)),
            destination,
            PathReasons.Empty,
            RejectsWithOtherDefects);
        set.Accept("file-destination-named-like-manifest", Set("files.0.destination", "umod.json"));

        const string size = "$.files[0].sizeBytes";
        set.Reject("file-size-negative", Set("files.0.sizeBytes", -1), size, Between(0, MaxFileBytes));
        set.Reject("file-size-too-large", Set("files.0.sizeBytes", MaxFileBytes + 1), size, Between(0, MaxFileBytes));
        set.Reject("file-size-string", Set("files.0.sizeBytes", "3"), size, MustBeInteger);
        set.RejectRaw("file-size-fraction", Set("files.0.sizeBytes", Raw), "3.0", size, MustBeInteger, ReaderOnly);
        set.Reject(
            "file-size-checked-before-sha256",
            Do(Set("files.0.sizeBytes", -1), Set("files.0.sha256", "x")),
            size,
            Between(0, MaxFileBytes),
            RejectsWithOtherDefects);
        set.Reject(
            "file-size-total-too-large",
            Set("files", Files(5, MaxFileBytes)),
            "$.files[4].sizeBytes",
            $"makes the declared files exceed {MaxTotalBytes} bytes in total",
            ReaderOnly);
        set.Accept("file-size-at-limit", Set("files.0.sizeBytes", MaxFileBytes));
        set.Accept("file-size-total-at-limit", Set("files", Files(4, MaxFileBytes)));

        const string sha256 = "$.files[0].sha256";
        set.Reject("file-sha256-uppercase", Set("files.0.sha256", TestDocuments.HashA.ToUpperInvariant()), sha256, Sha256Format);
        set.Reject("file-sha256-short", Set("files.0.sha256", TestDocuments.HashA[1..]), sha256, Sha256Format);
        set.Reject("file-sha256-number", Set("files.0.sha256", 0), sha256, MustBeString);
    }
}
