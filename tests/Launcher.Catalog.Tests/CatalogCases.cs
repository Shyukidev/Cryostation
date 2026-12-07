using System.Globalization;
using System.Text.Json.Nodes;
using static Launcher.Catalog.Tests.JsonEdits;
using static Launcher.Catalog.Tests.Reasons;
using static Launcher.Catalog.Tests.SchemaVerdict;

namespace Launcher.Catalog.Tests;

/// <summary>
/// Catalog documents derived from <see cref="TestDocuments.Catalog"/>. Each reject case
/// states the reader's exact location and reason and how the published schema treats it.
/// </summary>
public static class CatalogCases
{
    private const string Raw = TestDocuments.RawToken;
    private const string LoneSurrogate = "\"\\uD800\"";
    private const string Release0 = "mods.0.releases.0";
    private const string Release1 = "mods.0.releases.1";
    private const string Release0Path = "$.mods[0].releases[0]";
    private const string Release1Path = "$.mods[0].releases[1]";
    private const string SteamMismatch = "must match a Steam detection method of the same game";
    private const string LatestMismatch = "must exactly match the version of a listed release";
    private const string UnsupportedGame = "must be one of the mod's supportedGameIds";

    private static readonly byte[] InvalidUtf8 = [0x22, 0xFF, 0x22];

    internal static CaseSet All { get; } = Create();

    public static TheoryData<string> RejectNames => TestData.Names(All.Rejects.Keys);

    public static TheoryData<string> AcceptNames => TestData.Names(All.Accepts.Keys);

    public static TheoryData<string> SchemaRejectNames => WithVerdict(SchemaVerdict.Rejects);

    public static TheoryData<string> SchemaRejectWithOtherDefectsNames => WithVerdict(RejectsWithOtherDefects);

    public static TheoryData<string> ReaderOnlyNames => WithVerdict(ReaderOnly);

    internal static JsonObject MinimalGame(string id) => new()
    {
        ["id"] = id,
        ["displayName"] = "Game",
        ["supportedPlatforms"] = new JsonArray("windows"),
        ["detectionMethods"] = new JsonArray(Manual())
    };

    internal static JsonObject MinimalMod(string id) => new()
    {
        ["id"] = id,
        ["displayName"] = "Mod",
        ["description"] = "Mod.",
        ["publisher"] = "Owner",
        ["supportedGameIds"] = new JsonArray("game-one"),
        ["latestVersion"] = null,
        ["releases"] = new JsonArray()
    };

    internal static JsonObject MinimalRelease(string version, string sha256) => new()
    {
        ["version"] = version,
        ["publishedAt"] = "2026-01-01T00:00:00Z",
        ["packageUrl"] = $"https://example.com/{version}.umod",
        ["packageSha256"] = sha256,
        ["packageSizeBytes"] = 1,
        ["changelog"] = "",
        ["compatibility"] = new JsonArray(),
        ["dependencies"] = new JsonArray()
    };

    internal static string Hash(int value) => value.ToString("x64", CultureInfo.InvariantCulture);

    private static JsonObject Manual() => new() { ["type"] = "manual" };

    private static JsonObject Steam(long appId) => new() { ["type"] = "steam", ["appId"] = appId };

    private static JsonObject Compat(string gameId, string status = "unknown", string constraint = "*") => new()
    {
        ["gameId"] = gameId,
        ["status"] = status,
        ["gameVersionConstraint"] = constraint
    };

    private static JsonObject Dep(string modId, string distribution, string constraint = "*") => new()
    {
        ["modId"] = modId,
        ["versionConstraint"] = constraint,
        ["distribution"] = distribution
    };

    private static TheoryData<string> WithVerdict(SchemaVerdict verdict) =>
        TestData.Names(All.Rejects.Where(pair => pair.Value.Schema == verdict).Select(pair => pair.Key));

    private static CaseSet Create()
    {
        var set = new CaseSet(TestDocuments.Catalog);
        set.Accept("base");
        AddRoot(set);
        AddGames(set);
        AddLaunch(set);
        AddMods(set);
        AddReleases(set);
        AddCompatibilityAndDependencies(set);
        AddRequiredGames(set);
        return set;
    }

    private static void AddRoot(CaseSet set)
    {
        set.RejectDocument("root-array", "[]", "$", MustBeObject);
        set.RejectDocument("root-null", "null", "$", MustBeObject);
        set.Reject("schemaVersion-missing", Remove("schemaVersion"), "$", Missing("schemaVersion"));
        set.Reject("schemaVersion-2", Set("schemaVersion", 2), "$.schemaVersion", Between(1, 1));
        set.Reject("schemaVersion-0", Set("schemaVersion", 0), "$.schemaVersion", Between(1, 1));
        set.Reject("schemaVersion-string", Set("schemaVersion", "1"), "$.schemaVersion", MustBeInteger);
        set.RejectRaw("schemaVersion-fraction", Set("schemaVersion", Raw), "1.0", "$.schemaVersion", MustBeInteger, ReaderOnly);
        set.RejectRaw("schemaVersion-exponent", Set("schemaVersion", Raw), "1e0", "$.schemaVersion", MustBeInteger, ReaderOnly);
        set.Reject(
            "schemaVersion-checked-before-properties",
            Do(Set("extra", 1), Front("", "extra"), Set("schemaVersion", 2)),
            "$.schemaVersion",
            Between(1, 1),
            RejectsWithOtherDefects);
        set.Reject(
            "schemaVersion-missing-before-properties",
            Do(Remove("schemaVersion"), Set("extra", 1), Front("", "extra")),
            "$",
            Missing("schemaVersion"));
        set.Reject("root-unsupported-property", Set("extra", 1), "$", Unsupported("extra"));
        set.Reject("root-unprintable-property", Set("bad name", 1), "$", UnprintableName);
        set.Reject("root-long-property", Set(new string('a', 65), 1), "$", UnprintableName);
        set.RejectRaw("root-duplicate-property", Set(Raw, 8), "\"revision\"", "$.revision", Duplicated, NotApplicable);
        set.RejectRaw("root-duplicate-schemaVersion", Set(Raw, 2), "\"schemaVersion\"", "$.schemaVersion", Duplicated, NotApplicable);
        set.RejectRaw(
            "root-invalid-name-first", Do(Set(Raw, 1), Front("", Raw)), LoneSurrogate, "$", InvalidName, NotApplicable);
        set.RejectRaw("root-invalid-name-last", Set(Raw, 1), LoneSurrogate, "$", InvalidName, NotApplicable);
        set.Accept("root-properties-reordered", Do(Front("", "mods"), Front("", "games")));

        const long maxRevision = CatalogLimits.MaxRevision;
        set.Reject("revision-missing", Remove("revision"), "$", Missing("revision"));
        set.Reject("revision-zero", Set("revision", 0), "$.revision", Between(1, maxRevision));
        set.Reject("revision-negative", Set("revision", -1), "$.revision", Between(1, maxRevision));
        set.Reject("revision-too-large", Set("revision", maxRevision + 1), "$.revision", Between(1, maxRevision));
        set.Reject("revision-string", Set("revision", "7"), "$.revision", MustBeInteger);
        set.RejectRaw("revision-fraction", Set("revision", Raw), "7.0", "$.revision", MustBeInteger, ReaderOnly);
        set.Accept("revision-at-limit", Set("revision", maxRevision));

        set.Reject("publishedAt-missing", Remove("publishedAt"), "$", Missing("publishedAt"));
        set.Reject("publishedAt-number", Set("publishedAt", 1), "$.publishedAt", MustBeString);
        set.Reject("publishedAt-offset", Set("publishedAt", "2026-05-01T00:00:00+00:00"), "$.publishedAt", TimestampFormat);
        set.Reject("publishedAt-fractional-seconds", Set("publishedAt", "2026-05-01T00:00:00.5Z"), "$.publishedAt", TimestampFormat);
        set.Reject("publishedAt-date-only", Set("publishedAt", "2026-05-01"), "$.publishedAt", TimestampFormat);
        set.Reject("publishedAt-space-separator", Set("publishedAt", "2026-05-01 00:00:00Z"), "$.publishedAt", TimestampFormat);
        set.Reject("publishedAt-hour-24", Set("publishedAt", "2026-05-01T24:00:00Z"), "$.publishedAt", TimestampFormat);
        set.Reject("publishedAt-february-30", Set("publishedAt", "2026-02-30T00:00:00Z"), "$.publishedAt", TimestampFormat, ReaderOnly);
        set.Reject("publishedAt-non-leap-day", Set("publishedAt", "2025-02-29T00:00:00Z"), "$.publishedAt", TimestampFormat, ReaderOnly);
        set.Reject("publishedAt-april-31", Set("publishedAt", "2026-04-31T00:00:00Z"), "$.publishedAt", TimestampFormat, ReaderOnly);
        set.Reject("publishedAt-year-zero", Set("publishedAt", "0000-01-01T00:00:00Z"), "$.publishedAt", TimestampFormat, ReaderOnly);
        set.Accept("publishedAt-leap-day", Set("publishedAt", "2028-02-29T00:00:00Z"));
    }

    private static void AddGames(CaseSet set)
    {
        set.Reject("games-missing", Remove("games"), "$", Missing("games"));
        set.Reject("games-not-array", Set("games", new JsonObject()), "$.games", MustBeArray);
        set.Reject("games-too-many", Set("games", TestDocuments.Repeat(65, i => MinimalGame($"game-{i}"))), "$.games", Items(0, 64));
        set.Accept("games-at-limit", root =>
        {
            var games = root["games"]!.AsArray();
            for (var i = games.Count; i < CatalogLimits.MaxGames; i++)
            {
                games.Add(MinimalGame($"extra-{i}"));
            }
        });
        set.Accept("empty-catalog", Do(Set("games", new JsonArray()), Set("mods", new JsonArray())));

        set.Reject("game-not-object", Set("games.0", "game-one"), "$.games[0]", MustBeObject);
        set.Reject("game-id-missing", Remove("games.0.id"), "$.games[0]", Missing("id"));
        set.Reject("game-detection-missing", Remove("games.1.detectionMethods"), "$.games[1]", Missing("detectionMethods"));
        set.Reject("game-unsupported-property", Set("games.0.artwork", "art.png"), "$.games[0]", Unsupported("artwork"));
        set.Reject("game-id-uppercase", Set("games.0.id", "Game-One"), "$.games[0].id", StableIdFormat);
        set.Reject("game-id-trailing-hyphen", Set("games.0.id", "game-"), "$.games[0].id", StableIdFormat);
        set.Reject("game-id-double-hyphen", Set("games.0.id", "game--one"), "$.games[0].id", StableIdFormat);
        set.Reject("game-id-too-long", Set("games.0.id", new string('a', 65)), "$.games[0].id", StableIdFormat);
        set.Reject("game-id-number", Set("games.0.id", 1), "$.games[0].id", MustBeString);
        set.Reject("game-id-duplicate", Set("games.1.id", "game-one"), "$.games[1].id", "duplicates another game ID", ReaderOnly);
        set.Accept("game-id-at-limit", Set("games.2", MinimalGame(new string('a', 64))));

        const string name = "games.0.displayName";
        const string nameAt = "$.games[0].displayName";
        var emoji41 = string.Concat(Enumerable.Repeat("\U0001F600", 41));
        set.Reject("game-displayName-empty", Set(name, ""), nameAt, Length(80));
        set.Reject("game-displayName-too-long", Set(name, new string('x', 81)), nameAt, Length(80));
        set.Reject("game-displayName-leading-space", Set(name, " Game"), nameAt, Whitespace);
        set.Reject("game-displayName-trailing-tab", Set(name, "Game\t"), nameAt, Whitespace);
        set.Reject("game-displayName-trailing-no-break-space", Set(name, "Game\u00A0"), nameAt, Whitespace);
        set.Reject("game-displayName-line-feed", Set(name, "Game\nOne"), nameAt, SingleLineCharacters);
        set.Reject("game-displayName-zero-width-space", Set(name, "Game\u200BOne"), nameAt, SingleLineCharacters);
        set.Reject("game-displayName-line-separator", Set(name, "Game\u2028One"), nameAt, SingleLineCharacters);
        set.Reject("game-displayName-bidi-override", Set(name, "Game\u202EOne"), nameAt, SingleLineCharacters);
        set.Reject("game-displayName-supplementary-format", Set(name, "Game\U000E0001One"), nameAt, SingleLineCharacters, ReaderOnly);
        set.Reject("game-displayName-utf16-length", Set(name, emoji41), nameAt, Length(80), ReaderOnly);
        set.Reject("game-displayName-number", Set(name, 1), nameAt, MustBeString);
        set.RejectRaw("game-displayName-lone-surrogate", Set(name, Raw), LoneSurrogate, nameAt, InvalidUnicode, NotApplicable);
        set.RejectRaw("game-displayName-invalid-utf8", Set(name, Raw), InvalidUtf8, nameAt, InvalidUnicode, NotApplicable);
        set.Accept("game-displayName-at-limit", Set(name, new string('x', 80)));
        set.Accept("game-displayName-emoji-at-limit", Set(name, string.Concat(Enumerable.Repeat("\U0001F600", 40))));
        set.Accept("game-displayName-inner-spaces", Set(name, "Game  One \u00A0Two"));

        const string platforms = "games.1.supportedPlatforms";
        const string platformsAt = "$.games[1].supportedPlatforms";
        var platformValues = OneOf("windows", "linux", "macos");
        set.Reject("platforms-not-array", Set(platforms, "windows"), platformsAt, MustBeArray);
        set.Reject("platforms-empty", Set(platforms, new JsonArray()), platformsAt, Items(1, 3));
        set.Reject(
            "platforms-too-many", Set(platforms, new JsonArray("windows", "linux", "macos", "windows")), platformsAt, Items(1, 3));
        set.Reject("platforms-duplicate", Set($"{platforms}.1", "windows"), $"{platformsAt}[1]", "duplicates another platform");
        set.Reject("platforms-unknown", Set($"{platforms}.1", "android"), $"{platformsAt}[1]", platformValues);
        set.Reject("platforms-wrong-case", Set($"{platforms}.0", "Windows"), $"{platformsAt}[0]", platformValues);
        set.Reject("platforms-not-string", Set($"{platforms}.0", 1), $"{platformsAt}[0]", MustBeString);
        set.Accept("platforms-all", Set(platforms, new JsonArray("macos", "linux", "windows")));

        const string detection = "games.0.detectionMethods";
        const string detectionAt = "$.games[0].detectionMethods";
        const string duplicateMethod = "duplicates another detection method";
        set.Reject("detection-not-array", Set(detection, Manual()), detectionAt, MustBeArray);
        set.Reject("detection-empty", Set(detection, new JsonArray()), detectionAt, Items(1, 8));
        set.Reject("detection-too-many", Set(detection, TestDocuments.Repeat(9, i => Steam(100 + i))), detectionAt, Items(1, 8));
        set.Reject("detection-not-object", Set($"{detection}.1", "manual"), $"{detectionAt}[1]", MustBeObject);
        set.Reject("detection-type-missing", Remove($"{detection}.0.type"), $"{detectionAt}[0]", Missing("type"));
        set.Reject(
            "detection-type-unknown", Set($"{detection}.1.type", "epic"), $"{detectionAt}[1].type", OneOf("manual", "steam"));
        set.Reject("detection-type-not-string", Set($"{detection}.1.type", 1), $"{detectionAt}[1].type", MustBeString);
        set.Reject("detection-steam-appId-missing", Remove($"{detection}.0.appId"), $"{detectionAt}[0]", Missing("appId"));
        set.Reject("detection-manual-appId", Set($"{detection}.1.appId", 100), $"{detectionAt}[1]", Unsupported("appId"));
        set.Reject("detection-steam-unsupported-property", Set($"{detection}.0.path", "x"), $"{detectionAt}[0]", Unsupported("path"));
        set.Reject(
            "detection-steam-appId-zero", Set($"{detection}.0.appId", 0), $"{detectionAt}[0].appId", Between(1, uint.MaxValue));
        set.Reject(
            "detection-steam-appId-too-large",
            Set($"{detection}.0.appId", 4_294_967_296L),
            $"{detectionAt}[0].appId",
            Between(1, uint.MaxValue));
        set.Reject("detection-steam-appId-string", Set($"{detection}.0.appId", "100"), $"{detectionAt}[0].appId", MustBeInteger);
        set.Reject("detection-duplicate-manual", Set($"{detection}.2", Manual()), $"{detectionAt}[2]", duplicateMethod);
        set.Reject(
            "detection-duplicate-steam-reordered",
            Set($"{detection}.2", new JsonObject { ["appId"] = 100, ["type"] = "steam" }),
            $"{detectionAt}[2]",
            duplicateMethod);
        set.RejectRaw(
            "detection-duplicate-type",
            Set($"{detection}.1.{Raw}", "steam"),
            "\"type\"",
            $"{detectionAt}[1].type",
            Duplicated,
            NotApplicable);
        set.Accept("detection-several-steam", Set($"{detection}.2", Steam(uint.MaxValue)));
        set.Accept("detection-type-not-first", Front($"{detection}.0", "appId"));
    }

    private static void AddLaunch(CaseSet set)
    {
        const string steam = "games.0.launch";
        const string steamAt = "$.games[0].launch";
        const string direct = "games.1.launch";
        const string directAt = "$.games[1].launch";
        set.Reject("launch-not-object", Set(steam, "steam"), steamAt, MustBeObject);
        set.Reject("launch-mode-missing", Remove($"{steam}.mode"), steamAt, Missing("mode"));
        set.Reject("launch-mode-unknown", Set($"{steam}.mode", "shell"), $"{steamAt}.mode", OneOf("direct", "steam"));
        set.Reject("launch-steam-appId-missing", Remove($"{steam}.appId"), steamAt, Missing("appId"));
        set.Reject("launch-steam-arguments-missing", Remove($"{steam}.arguments"), steamAt, Missing("arguments"));
        set.Reject("launch-steam-executable", Set($"{steam}.executable", "Game.exe"), steamAt, Unsupported("executable"));
        set.Reject("launch-steam-appId-zero", Set($"{steam}.appId", 0), $"{steamAt}.appId", Between(1, uint.MaxValue));
        set.Reject("launch-steam-appId-unmatched", Set($"{steam}.appId", 200), $"{steamAt}.appId", SteamMismatch, ReaderOnly);
        set.Reject(
            "launch-steam-without-steam-detection",
            Set(direct, new JsonObject { ["mode"] = "steam", ["appId"] = 100, ["arguments"] = new JsonArray() }),
            $"{directAt}.appId",
            SteamMismatch,
            ReaderOnly);
        set.Reject("launch-direct-executable-missing", Remove($"{direct}.executable"), directAt, Missing("executable"));
        set.Reject("launch-direct-appId", Set($"{direct}.appId", 100), directAt, Unsupported("appId"));
        set.Reject("launch-direct-executable-number", Set($"{direct}.executable", 1), $"{directAt}.executable", MustBeString);
        set.Reject(
            "launch-direct-executable-parent",
            Set($"{direct}.executable", "../Game.exe"),
            $"{directAt}.executable",
            "must not contain '.' or '..' components");
        set.Reject(
            "launch-direct-executable-drive",
            Set($"{direct}.executable", "C:/Game/Game.exe"),
            $"{directAt}.executable",
            "must not contain backslashes, colons, or Windows wildcard characters");
        set.Reject(
            "launch-direct-executable-rooted",
            Set($"{direct}.executable", "/Game.exe"),
            $"{directAt}.executable",
            "must be relative and must not contain empty components");
        set.Reject(
            "launch-direct-executable-device",
            Set($"{direct}.executable", "bin/nul.exe"),
            $"{directAt}.executable",
            "must not use a reserved Windows device name");
        set.Reject("launch-arguments-not-array", Set($"{steam}.arguments", "-windowed"), $"{steamAt}.arguments", MustBeArray);
        set.Reject(
            "launch-arguments-too-many",
            Set($"{steam}.arguments", TestDocuments.Repeat(33, i => $"-a{i}")),
            $"{steamAt}.arguments",
            Items(0, 32));
        set.Reject("launch-argument-empty", Set($"{steam}.arguments.0", ""), $"{steamAt}.arguments[0]", Length(256));
        set.Reject(
            "launch-argument-too-long", Set($"{steam}.arguments.0", new string('a', 257)), $"{steamAt}.arguments[0]", Length(256));
        set.Reject(
            "launch-argument-line-feed", Set($"{steam}.arguments.0", "-a\n-b"), $"{steamAt}.arguments[0]", SingleLineCharacters);
        set.Reject("launch-argument-number", Set($"{steam}.arguments.0", 1), $"{steamAt}.arguments[0]", MustBeString);
        set.Accept("launch-absent", Remove(steam));
        set.Accept("launch-mode-not-first", Front(steam, "arguments"));
        set.Accept("launch-arguments-at-limit", Set($"{steam}.arguments", TestDocuments.Repeat(32, i => $"-a{i}")));
        set.Accept("launch-argument-at-limit", Set($"{steam}.arguments.0", new string('a', 256)));
        set.Accept("launch-direct-nested-executable", Set($"{direct}.executable", "bin/x64/Game Two.exe"));
    }

    private static void AddMods(CaseSet set)
    {
        set.Reject("mods-missing", Remove("mods"), "$", Missing("mods"));
        set.Reject("mods-not-array", Set("mods", new JsonObject()), "$.mods", MustBeArray);
        set.Reject("mods-too-many", Set("mods", TestDocuments.Repeat(1001, i => MinimalMod($"mod-{i}"))), "$.mods", Items(0, 1000));
        set.Accept("mods-at-limit", Set("mods", TestDocuments.Repeat(1000, i => MinimalMod($"mod-{i}"))));
        set.Reject("mod-not-object", Set("mods.1", "mod-two"), "$.mods[1]", MustBeObject);
        set.Reject("mod-description-missing", Remove("mods.1.description"), "$.mods[1]", Missing("description"));
        set.Reject("mod-latestVersion-missing", Remove("mods.1.latestVersion"), "$.mods[1]", Missing("latestVersion"));
        set.Reject("mod-releases-missing", Remove("mods.1.releases"), "$.mods[1]", Missing("releases"));
        set.Reject("mod-unsupported-property", Set("mods.0.homepage", "https://example.com"), "$.mods[0]", Unsupported("homepage"));
        set.Reject("mod-id-invalid", Set("mods.0.id", "Mod One"), "$.mods[0].id", StableIdFormat);
        set.Reject("mod-id-duplicate", Set("mods.1.id", "mod-one"), "$.mods[1].id", "duplicates another mod ID", ReaderOnly);

        set.Reject("mod-displayName-empty", Set("mods.0.displayName", ""), "$.mods[0].displayName", Length(80));
        set.Reject("mod-displayName-trailing-space", Set("mods.0.displayName", "Mod One "), "$.mods[0].displayName", Whitespace);
        set.Reject("mod-publisher-empty", Set("mods.0.publisher", ""), "$.mods[0].publisher", Length(80));
        set.Reject("mod-publisher-too-long", Set("mods.0.publisher", new string('p', 81)), "$.mods[0].publisher", Length(80));
        set.Reject("mod-publisher-bell", Set("mods.0.publisher", "Own\u0007er"), "$.mods[0].publisher", SingleLineCharacters);
        set.Accept("mod-publisher-at-limit", Set("mods.0.publisher", new string('p', 80)));

        const string description = "mods.0.description";
        const string descriptionAt = "$.mods[0].description";
        set.Reject("mod-description-empty", Set(description, ""), descriptionAt, Blank);
        set.Reject("mod-description-whitespace", Set(description, " \r\n\t "), descriptionAt, Blank);
        set.Reject("mod-description-too-long", Set(description, new string('d', 2001)), descriptionAt, NotExceed(2000));
        set.Reject("mod-description-nul", Set(description, "Text\u0000"), descriptionAt, MultiLineCharacters);
        set.Reject("mod-description-c1-control", Set(description, "Text\u0085"), descriptionAt, MultiLineCharacters);
        set.Reject("mod-description-bidi-override", Set(description, "Text\u202E"), descriptionAt, MultiLineCharacters);
        set.Reject("mod-description-bidi-isolate", Set(description, "Text\u2069"), descriptionAt, MultiLineCharacters);
        set.Reject("mod-description-byte-order-mark", Set(description, "\uFEFFText"), descriptionAt, MultiLineCharacters);
        set.Reject("mod-description-number", Set(description, 1), descriptionAt, MustBeString);
        set.RejectRaw(
            "mod-description-lone-surrogate", Set(description, Raw), LoneSurrogate, descriptionAt, InvalidUnicode, NotApplicable);
        set.Accept("mod-description-at-limit", Set(description, new string('d', 2000)));
        set.Accept("mod-description-line-breaks-and-tabs", Set(description, "\tLine one.\r\nLine two.\n"));
        set.Accept("mod-description-zero-width-space", Set(description, "Text\u200B"));

        const string supported = "mods.1.supportedGameIds";
        const string supportedAt = "$.mods[1].supportedGameIds";
        set.Reject("supportedGameIds-not-array", Set(supported, "game-one"), supportedAt, MustBeArray);
        set.Reject("supportedGameIds-empty", Set(supported, new JsonArray()), supportedAt, Items(1, 64));
        set.Reject("supportedGameIds-too-many", Set(supported, TestDocuments.Repeat(65, i => $"game-{i}")), supportedAt, Items(1, 64));
        set.Reject("supportedGameIds-invalid", Set($"{supported}.0", "Game One"), $"{supportedAt}[0]", StableIdFormat);
        set.Reject(
            "supportedGameIds-unknown-game",
            Set($"{supported}.0", "game-three"),
            $"{supportedAt}[0]",
            "must reference a game in this catalog",
            ReaderOnly);
        set.Reject("supportedGameIds-duplicate", Set($"{supported}.1", "game-one"), $"{supportedAt}[1]", "duplicates another game ID");
        set.Accept("supportedGameIds-all-games", Set($"{supported}.1", "game-two"));

        const string latest = "mods.0.latestVersion";
        const string latestAt = "$.mods[0].latestVersion";
        set.Reject("latestVersion-invalid", Set(latest, "v1.0.0"), latestAt, VersionFormat);
        set.Reject("latestVersion-number", Set(latest, 1), latestAt, MustBeString);
        set.Reject("latestVersion-unlisted", Set(latest, "2.0.0"), latestAt, LatestMismatch, ReaderOnly);
        set.Reject("latestVersion-build-metadata-differs", Set(latest, "1.0.0+build"), latestAt, LatestMismatch, ReaderOnly);
        set.Reject(
            "latestVersion-without-releases", Set("mods.1.latestVersion", "1.0.0"), "$.mods[1].latestVersion", LatestMismatch, ReaderOnly);
        set.Accept("latestVersion-null", Set(latest, null));
        set.Accept("latestVersion-prerelease", Set(latest, "0.9.0-beta.1"));
    }

    private static void AddReleases(CaseSet set)
    {
        set.Reject("releases-not-array", Set("mods.1.releases", new JsonObject()), "$.mods[1].releases", MustBeArray);
        set.Reject(
            "releases-too-many",
            Set("mods.1.releases", TestDocuments.Repeat(201, i => MinimalRelease($"1.0.{i}", Hash(i)))),
            "$.mods[1].releases",
            Items(0, 200));
        set.Accept("releases-at-limit", Set("mods.1.releases", TestDocuments.Repeat(200, i => MinimalRelease($"1.0.{i}", Hash(i)))));
        set.Reject("release-not-object", Set(Release1, "0.9.0"), Release1Path, MustBeObject);
        set.Reject("release-changelog-missing", Remove($"{Release1}.changelog"), Release1Path, Missing("changelog"));
        set.Reject("release-unsupported-property", Set($"{Release1}.notes", "x"), Release1Path, Unsupported("notes"));
        set.Reject(
            "release-fields-checked-in-order",
            Do(Set($"{Release1}.packageSha256", "x"), Set($"{Release1}.version", "x")),
            $"{Release1Path}.version",
            VersionFormat,
            RejectsWithOtherDefects);

        const string version = $"{Release1}.version";
        const string versionAt = $"{Release1Path}.version";
        const string duplicateVersion = "duplicates the SemVer precedence of another release";
        set.Reject("release-version-invalid", Set(version, "0.9"), versionAt, VersionFormat);
        set.Reject("release-version-leading-zero", Set(version, "0.09.0"), versionAt, VersionFormat);
        set.Reject("release-version-too-long", Set(version, "1.0.0-" + new string('a', 123)), versionAt, VersionFormat);
        set.Reject("release-version-overflow", Set(version, "99999999999999999999.0.0"), versionAt, VersionFormat, ReaderOnly);
        set.Reject("release-version-duplicate", Set(version, "1.0.0"), versionAt, duplicateVersion, ReaderOnly);
        set.Reject("release-version-duplicate-precedence", Set(version, "1.0.0+build.5"), versionAt, duplicateVersion, ReaderOnly);
        set.Accept("release-version-at-limit", Set(version, "1.0.0-" + new string('a', 122)));

        set.Reject(
            "release-publishedAt-later-than-catalog",
            Set($"{Release0}.publishedAt", "2026-05-01T00:00:01Z"),
            $"{Release0Path}.publishedAt",
            "must not be later than the catalog's publishedAt",
            ReaderOnly);
        set.Reject(
            "release-publishedAt-invalid", Set($"{Release0}.publishedAt", "2026-04-01"), $"{Release0Path}.publishedAt", TimestampFormat);
        set.Accept("release-publishedAt-equal-to-catalog", Set($"{Release0}.publishedAt", "2026-05-01T00:00:00Z"));

        const string url = $"{Release0}.packageUrl";
        const string urlAt = $"{Release0Path}.packageUrl";
        set.Reject("url-number", Set(url, 1), urlAt, MustBeString);
        foreach (var (name, value) in new (string, string)[]
        {
            ("url-http", "http://example.com/a.umod"),
            ("url-uppercase-scheme", "HTTPS://example.com/a.umod"),
            ("url-fragment", "https://example.com/a.umod#top"),
            ("url-credentials", "https://user:secret@example.com/a.umod"),
            ("url-empty-user-information", "https://@example.com/a.umod"),
            ("url-space", "https://example.com/a b.umod"),
            ("url-non-ascii", "https://example.com/\u00E4.umod"),
            ("url-backslash", "https://example.com\\a.umod"),
            ("url-relative", "/packages/a.umod"),
            ("url-host-missing", "https://"),
            ("url-too-long", "https://example.com/" + new string('a', 2029))
        })
        {
            set.Reject(name, Set(url, value), urlAt, UrlFormat);
        }

        foreach (var (name, value) in new (string, string)[]
        {
            ("url-port-out-of-range", "https://example.com:99999/a.umod"),
            ("url-unclosed-ipv6", "https://[::1/a.umod"),
            ("url-leading-hyphen-host", "https://-example.com/a.umod"),
            ("url-empty-host-label", "https://example..com/a.umod"),
            ("url-percent-encoded-host", "https://%41.com/a.umod")
        })
        {
            set.Reject(name, Set(url, value), urlAt, UrlFormat, ReaderOnly);
        }

        foreach (var (name, value) in new (string, string)[]
        {
            ("url-at-limit", "https://example.com/" + new string('a', 2028)),
            ("url-at-sign-in-path", "https://example.com/a@b.umod"),
            ("url-ipv4", "https://127.0.0.1/a.umod"),
            ("url-ipv6", "https://[::1]/a.umod"),
            ("url-port", "https://example.com:8443/a.umod"),
            ("url-query-without-path", "https://example.com?file=a.umod"),
            ("url-underscore-host", "https://my_host.example.com/a.umod")
        })
        {
            set.Accept(name, Set(url, value));
        }

        const string sha = $"{Release0}.packageSha256";
        const string shaAt = $"{Release0Path}.packageSha256";
        const string duplicateHash = "duplicates another package hash";
        set.Reject("sha-uppercase", Set(sha, TestDocuments.HashA.ToUpperInvariant()), shaAt, Sha256Format);
        set.Reject("sha-too-short", Set(sha, new string('a', 63)), shaAt, Sha256Format);
        set.Reject("sha-too-long", Set(sha, new string('a', 65)), shaAt, Sha256Format);
        set.Reject("sha-non-hex", Set(sha, new string('a', 63) + "g"), shaAt, Sha256Format);
        set.Reject("sha-number", Set(sha, 1), shaAt, MustBeString);
        set.Reject(
            "sha-duplicate-in-mod",
            Set($"{Release1}.packageSha256", TestDocuments.HashA),
            $"{Release1Path}.packageSha256",
            duplicateHash,
            ReaderOnly);
        set.Reject(
            "sha-duplicate-across-mods",
            Set("mods.1.releases.0", MinimalRelease("1.0.0", TestDocuments.HashA)),
            "$.mods[1].releases[0].packageSha256",
            duplicateHash,
            ReaderOnly);

        const string size = $"{Release0}.packageSizeBytes";
        const string sizeAt = $"{Release0Path}.packageSizeBytes";
        var sizeRange = Between(1, PackageLimits.MaxPackageBytes);
        set.Reject("size-zero", Set(size, 0), sizeAt, sizeRange);
        set.Reject("size-negative", Set(size, -1), sizeAt, sizeRange);
        set.Reject("size-too-large", Set(size, PackageLimits.MaxPackageBytes + 1), sizeAt, sizeRange);
        set.Reject("size-string", Set(size, "1234"), sizeAt, MustBeInteger);
        set.RejectRaw("size-fraction", Set(size, Raw), "1234.0", sizeAt, MustBeInteger, ReaderOnly);
        set.RejectRaw("size-exponent", Set(size, Raw), "1.234e3", sizeAt, MustBeInteger, ReaderOnly);
        set.Accept("size-at-limit", Set(size, PackageLimits.MaxPackageBytes));

        const string changelog = $"{Release1}.changelog";
        const string changelogAt = $"{Release1Path}.changelog";
        set.Reject("changelog-too-long", Set(changelog, new string('c', 10_001)), changelogAt, NotExceed(10_000));
        set.Reject("changelog-null", Set(changelog, null), changelogAt, MustBeString);
        set.Reject("changelog-bidi-embedding", Set(changelog, "\u202AText"), changelogAt, MultiLineCharacters);
        set.Reject("changelog-escape-character", Set(changelog, "\u001B[31mText"), changelogAt, MultiLineCharacters);
        set.Accept("changelog-at-limit", Set(changelog, new string('c', 10_000)));
        set.Accept("changelog-whitespace", Set(changelog, "  \n  "));
    }

    private static void AddCompatibilityAndDependencies(CaseSet set)
    {
        const string compatibility = $"{Release0}.compatibility";
        const string compatibilityAt = $"{Release0Path}.compatibility";
        set.Reject("compatibility-not-array", Set(compatibility, new JsonObject()), compatibilityAt, MustBeArray);
        set.Reject(
            "compatibility-too-many",
            Set(compatibility, TestDocuments.Repeat(65, _ => Compat("game-one"))),
            compatibilityAt,
            Items(0, 64));
        set.Reject("compatibility-not-object", Set($"{compatibility}.0", "game-one"), $"{compatibilityAt}[0]", MustBeObject);
        set.Reject("compatibility-status-missing", Remove($"{compatibility}.0.status"), $"{compatibilityAt}[0]", Missing("status"));
        set.Reject(
            "compatibility-unsupported-property", Set($"{compatibility}.0.note", "x"), $"{compatibilityAt}[0]", Unsupported("note"));
        set.Reject(
            "compatibility-gameId-invalid", Set($"{compatibility}.0.gameId", "Game One"), $"{compatibilityAt}[0].gameId", StableIdFormat);
        set.Reject(
            "compatibility-gameId-unknown",
            Set($"{compatibility}.0.gameId", "game-three"),
            $"{compatibilityAt}[0].gameId",
            UnsupportedGame,
            ReaderOnly);
        set.Reject(
            "compatibility-gameId-not-supported-by-mod",
            Set("mods.0.supportedGameIds", new JsonArray("game-two")),
            $"{compatibilityAt}[0].gameId",
            UnsupportedGame,
            ReaderOnly);
        set.Reject(
            "compatibility-gameId-duplicate",
            Set($"{compatibility}.1", Compat("game-one")),
            $"{compatibilityAt}[1].gameId",
            "duplicates another compatibility entry",
            ReaderOnly);
        set.Reject(
            "compatibility-status-unknown-value",
            Set($"{compatibility}.0.status", "broken"),
            $"{compatibilityAt}[0].status",
            OneOf("unknown", "verified", "incompatible"));

        const string constraint = $"{compatibility}.0.gameVersionConstraint";
        const string constraintAt = $"{compatibilityAt}[0].gameVersionConstraint";
        set.Reject("compatibility-constraint-invalid", Set(constraint, "latest"), constraintAt, ConstraintFormat);
        set.Reject("compatibility-constraint-build-metadata", Set(constraint, ">=1.0.0+build"), constraintAt, ConstraintFormat);
        set.Reject("compatibility-constraint-double-space", Set(constraint, ">=1.0.0  <2.0.0"), constraintAt, ConstraintFormat);
        set.Reject("compatibility-constraint-unsatisfiable", Set(constraint, ">=2.0.0 <1.0.0"), constraintAt, ConstraintFormat, ReaderOnly);
        set.Reject("compatibility-constraint-two-lower-bounds", Set(constraint, ">=1.0.0 >=1.5.0"), constraintAt, ConstraintFormat, ReaderOnly);
        set.Reject("compatibility-constraint-empty-range", Set(constraint, ">1.0.0 <=1.0.0"), constraintAt, ConstraintFormat, ReaderOnly);
        set.Reject(
            "compatibility-constraint-overflow", Set(constraint, ">=99999999999999999999.0.0"), constraintAt, ConstraintFormat, ReaderOnly);
        set.Accept("compatibility-exact-version", Set(constraint, "1.2.3"));
        set.Accept("compatibility-any-version", Set(constraint, "*"));
        set.Accept("compatibility-incompatible", Set($"{compatibility}.0.status", "incompatible"));
        set.Accept("compatibility-all-supported-games", Set($"{compatibility}.1", Compat("game-two", "unknown", "<3.0.0")));

        const string dependencies = $"{Release0}.dependencies";
        const string dependenciesAt = $"{Release0Path}.dependencies";
        var distributions = OneOf("bundled", "separate");
        set.Reject("dependencies-not-array", Set(dependencies, new JsonObject()), dependenciesAt, MustBeArray);
        set.Reject(
            "dependencies-too-many",
            Set(dependencies, TestDocuments.Repeat(65, i => Dep($"library-{i}", "bundled"))),
            dependenciesAt,
            Items(0, 64));
        set.Reject("dependency-not-object", Set($"{dependencies}.0", "mod-two"), $"{dependenciesAt}[0]", MustBeObject);
        set.Reject(
            "dependency-distribution-missing", Remove($"{dependencies}.0.distribution"), $"{dependenciesAt}[0]", Missing("distribution"));
        set.Reject(
            "dependency-unsupported-property", Set($"{dependencies}.0.optional", true), $"{dependenciesAt}[0]", Unsupported("optional"));
        set.Reject(
            "dependency-modId-invalid", Set($"{dependencies}.0.modId", "Mod Two"), $"{dependenciesAt}[0].modId", StableIdFormat);
        set.Reject(
            "dependency-self",
            Set($"{dependencies}.1.modId", "mod-one"),
            $"{dependenciesAt}[1].modId",
            "must not reference the mod itself",
            ReaderOnly);
        set.Reject(
            "dependency-duplicate",
            Set($"{dependencies}.1.modId", "mod-two"),
            $"{dependenciesAt}[1].modId",
            "duplicates another dependency",
            ReaderOnly);
        set.Reject(
            "dependency-distribution-unknown",
            Set($"{dependencies}.0.distribution", "optional"),
            $"{dependenciesAt}[0].distribution",
            distributions);
        set.Reject(
            "dependency-distribution-checked-before-constraint",
            Do(Set($"{dependencies}.0.distribution", "optional"), Set($"{dependencies}.0.versionConstraint", "latest")),
            $"{dependenciesAt}[0].distribution",
            distributions,
            RejectsWithOtherDefects);
        set.Reject(
            "dependency-constraint-invalid",
            Set($"{dependencies}.0.versionConstraint", "latest"),
            $"{dependenciesAt}[0].versionConstraint",
            ConstraintFormat);
        set.Reject(
            "dependency-constraint-unsatisfiable",
            Set($"{dependencies}.0.versionConstraint", ">2.0.0 <1.0.0"),
            $"{dependenciesAt}[0].versionConstraint",
            ConstraintFormat,
            ReaderOnly);
        set.Reject(
            "dependency-separate-unknown-mod",
            Set($"{dependencies}.0.modId", "mod-three"),
            $"{dependenciesAt}[0].modId",
            "must reference a mod in this catalog when distribution is 'separate'",
            ReaderOnly);
        set.Reject(
            "dependency-separate-checked-after-all-mods",
            Do(Set($"{dependencies}.0.modId", "mod-three"), Set("mods.1.displayName", "")),
            "$.mods[1].displayName",
            Length(80));
        set.Accept("dependency-bundled-unknown-mod", Set($"{dependencies}.1.modId", "not-in-catalog"));
        set.Accept(
            "dependency-separate-backward-reference",
            Set("mods.1.releases.0", DependentRelease()));
    }

    private static JsonObject DependentRelease()
    {
        var release = MinimalRelease("2.0.0", Hash(1));
        release["dependencies"] = new JsonArray(Dep("mod-one", "separate", ">=1.0.0"));
        return release;
    }

    private static void AddRequiredGames(CaseSet set)
    {
        const string required = $"{Release0}.requiredGameIds";
        const string requiredAt = $"{Release0Path}.requiredGameIds";
        set.Reject("requiredGameIds-not-array", Set(required, "cloverpit"), requiredAt, MustBeArray);
        set.Reject("requiredGameIds-null", Set(required, null), requiredAt, MustBeArray);
        set.Reject(
            "requiredGameIds-too-many",
            Set(required, TestDocuments.Repeat(9, i => $"game-{i}")),
            requiredAt,
            Items(0, 8));
        set.Reject("requiredGameIds-item-not-string", Set(required, new JsonArray(1)), $"{requiredAt}[0]", MustBeString);
        set.Reject(
            "requiredGameIds-item-null", Set(required, new JsonArray((JsonNode?)null)), $"{requiredAt}[0]", MustBeString);
        set.Reject("requiredGameIds-item-display-name", Set(required, new JsonArray("CloverPit")), $"{requiredAt}[0]", StableIdFormat);
        set.Reject("requiredGameIds-item-empty", Set(required, new JsonArray("")), $"{requiredAt}[0]", StableIdFormat);
        set.Reject("requiredGameIds-item-too-long", Set(required, new JsonArray(new string('a', 65))), $"{requiredAt}[0]", StableIdFormat);
        set.Reject(
            "requiredGameIds-duplicate",
            Set(required, new JsonArray("cloverpit", "game-one", "cloverpit")),
            $"{requiredAt}[2]",
            "duplicates another required game");
        set.Reject(
            "requiredGameIds-second-release-invalid",
            Set($"{Release1}.requiredGameIds", new JsonArray("Game One")),
            $"{Release1Path}.requiredGameIds[0]",
            StableIdFormat);
        set.Reject(
            "requiredGameIds-property-name-case",
            Set($"{Release0}.RequiredGameIds", new JsonArray("cloverpit")),
            Release0Path,
            Unsupported("RequiredGameIds"));

        set.Accept("requiredGameIds-empty", Set(required, new JsonArray()));
        set.Accept("requiredGameIds-single", Set(required, new JsonArray("cloverpit")));
        set.Accept("requiredGameIds-target-and-prerequisite", Set(required, new JsonArray("game-one", "cloverpit")));
        // A required game need not be in the catalog's games: the launcher alone decides what it can detect.
        set.Accept("requiredGameIds-game-outside-catalog", Set(required, new JsonArray("not-in-this-catalog")));
        set.Accept("requiredGameIds-at-limit", Set(required, TestDocuments.Repeat(8, i => $"game-{i}")));
        set.Accept("requiredGameIds-per-release", Set($"{Release1}.requiredGameIds", new JsonArray("cloverpit")));
        set.Accept("requiredGameIds-id-at-limit", Set(required, new JsonArray(new string('a', 64))));
    }
}
