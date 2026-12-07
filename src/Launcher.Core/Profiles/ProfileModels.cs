using System.Globalization;
using System.Text;
using Launcher.Core.Catalog;
using Launcher.Core.Installations;

namespace Launcher.Core.Profiles;

/// <summary>
/// One pinned release in a profile: a mod, the exact version and the SHA-256 of the package.
/// It carries no path, no display text and no authority; a switch still needs the signed catalog
/// to list exactly this release.
/// </summary>
public sealed record ProfileEntry(string ModId, string Version, string PackageSha256);

/// <summary>
/// A named, per-game list of pinned releases (ADR 0011). A profile is a wish list, not ownership
/// evidence: it never stores paths, folder identities, user or machine data, or catalog text.
/// </summary>
/// <param name="Id">A random identifier generated locally; used in logs instead of the name.</param>
/// <param name="Revision">Incremented on every change; edits carry the revision they were made for.</param>
public sealed record ModProfile(
    string Id,
    string GameId,
    string Name,
    IReadOnlyList<ProfileEntry> Entries,
    long Revision,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc);

public enum ProfileNameError
{
    None,
    Empty,
    TooLong,
    InvalidCharacter,
    DoubleSpace,

    /// <summary>The name has no letter or digit (only punctuation, or only marks).</summary>
    NeedsLetterOrDigit
}

/// <summary>The limits and character rules of ADR 0011 (owner decision D8), applied on save and on read.</summary>
public static class ProfileRules
{
    public const int MaxNameLength = 40;
    public const int MaxProfilesPerGame = 20;
    public const int MaxEntriesPerProfile = 64;

    /// <summary>
    /// The most mod display names the profiles file keeps for one game (owner decision D5): every
    /// mod of every profile and of a switch record fits several times over.
    /// </summary>
    public const int MaxModNamesPerGame = 2048;

    /// <summary>The punctuation a name may contain besides letters, digits, combining marks and the space.</summary>
    public const string AllowedPunctuation = "-_.,'()&+!#";

    /// <summary>
    /// Normalises a typed name (NFC, surrounding spaces removed) and checks it. Control and format
    /// characters (bidirectional overrides, zero-width characters), line breaks, symbols and two
    /// spaces in a row are refused, so two names cannot look alike in a confirmation.
    /// </summary>
    public static ProfileNameError ValidateName(string? name, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrEmpty(name))
        {
            return ProfileNameError.Empty;
        }

        string composed;
        try
        {
            composed = name.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // An unpaired surrogate cannot be normalised.
            return ProfileNameError.InvalidCharacter;
        }

        var trimmed = composed.Trim(' ');
        if (trimmed.Length == 0)
        {
            return ProfileNameError.Empty;
        }

        if (trimmed.Length > MaxNameLength)
        {
            return ProfileNameError.TooLong;
        }

        var previousWasSpace = false;
        var first = true;
        var hasLetterOrDigit = false;
        foreach (var rune in trimmed.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (first && category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                // A mark that combines with nothing visible before it.
                return ProfileNameError.InvalidCharacter;
            }

            first = false;
            if (IsDefaultIgnorable(rune.Value))
            {
                // Invisible characters (variation selectors, fillers, tags) could make two names look alike.
                return ProfileNameError.InvalidCharacter;
            }

            if (rune.Value == ' ')
            {
                if (previousWasSpace)
                {
                    return ProfileNameError.DoubleSpace;
                }

                previousWasSpace = true;
                continue;
            }

            previousWasSpace = false;
            if (!IsAllowed(rune))
            {
                return ProfileNameError.InvalidCharacter;
            }

            hasLetterOrDigit |= category is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter
                or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
                or UnicodeCategory.DecimalDigitNumber;
        }

        if (!hasLetterOrDigit)
        {
            return ProfileNameError.NeedsLetterOrDigit;
        }

        normalized = trimmed;
        return ProfileNameError.None;
    }

    /// <summary>The key under which names are unique per game: case-insensitive after NFC.</summary>
    public static string NameKey(string normalizedName)
    {
        ArgumentNullException.ThrowIfNull(normalizedName);
        return normalizedName.ToUpperInvariant();
    }

    /// <summary>True for a locally generated profile or switch identifier: a lowercase UUID in the "D" format.</summary>
    public static bool IsValidId(string? id) =>
        id is { Length: 36 }
        && Guid.TryParseExact(id, "D", out var parsed)
        && string.Equals(parsed.ToString("D"), id, StringComparison.Ordinal);

    public static string NewId() => Guid.NewGuid().ToString("D");

    /// <summary>A stable mod ID, a canonical SemVer version and a 64-character lowercase hex SHA-256.</summary>
    public static bool IsValidEntry(ProfileEntry? entry) =>
        entry is not null
        && StableId.IsValid(entry.ModId)
        && SemanticVersion.TryParse(entry.Version, out var version)
        && string.Equals(version.ToString(), entry.Version, StringComparison.Ordinal)
        && IsSha256(entry.PackageSha256);

    /// <summary>At most <see cref="MaxEntriesPerProfile"/> valid entries with unique mod IDs.</summary>
    public static bool AreValidEntries(IReadOnlyList<ProfileEntry>? entries) =>
        entries is not null
        && entries.Count <= MaxEntriesPerProfile
        && entries.All(IsValidEntry)
        && entries.Select(entry => entry.ModId).Distinct(StringComparer.Ordinal).Count() == entries.Count;

    public static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>
    /// A mod display name that may be kept and shown (owner decision D5): the rules of a repair
    /// note's mod name (1 to 128 characters, no control, formatting or direction characters, no
    /// unpaired surrogate, no leading or trailing white space). Display text only: never a path,
    /// never compared to decide anything.
    /// </summary>
    public static bool IsValidModName(string? name) => RepairRecordRules.IsValidModName(name);

    /// <summary>
    /// The display names that a signed catalog gives for the named mods, by mod ID; names that
    /// fail <see cref="IsValidModName"/> and mods the catalog does not list are left out. Null or
    /// an empty catalog gives none.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ModNamesFrom(CatalogSnapshot? catalog, IEnumerable<string> modIds)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        if (catalog is null)
        {
            return names;
        }

        foreach (var modId in modIds.Distinct(StringComparer.Ordinal))
        {
            if (StableId.IsValid(modId)
                && catalog.Mods.FirstOrDefault(mod => string.Equals(mod.Id, modId, StringComparison.Ordinal)) is { } mod
                && IsValidModName(mod.DisplayName))
            {
                names[modId] = mod.DisplayName;
            }
        }

        return names;
    }

    /// <summary>The entries in the order they are stored and shown: by mod ID.</summary>
    public static IReadOnlyList<ProfileEntry> Sorted(IEnumerable<ProfileEntry> entries) =>
        entries.OrderBy(entry => entry.ModId, StringComparer.Ordinal).ToList();

    /// <summary>True when two entry lists name exactly the same releases, in any order.</summary>
    public static bool SameReleases(IReadOnlyList<ProfileEntry> left, IReadOnlyList<ProfileEntry> right) =>
        left.Count == right.Count && Sorted(left).SequenceEqual(Sorted(right));

    /// <summary>
    /// The Unicode Default_Ignorable_Code_Point set (DerivedCoreProperties): code points that are
    /// normally invisible. Some of them are letters or marks by category, so the category check
    /// alone would let them through.
    /// </summary>
    public static bool IsDefaultIgnorable(int value) => value switch
    {
        0x00AD or 0x034F or 0x061C or 0x3164 or 0xFEFF or 0xFFA0 => true,
        >= 0x115F and <= 0x1160 => true,
        >= 0x17B4 and <= 0x17B5 => true,
        >= 0x180B and <= 0x180F => true,
        >= 0x200B and <= 0x200F => true,
        >= 0x202A and <= 0x202E => true,
        >= 0x2060 and <= 0x206F => true,
        >= 0xFE00 and <= 0xFE0F => true,
        >= 0xFFF0 and <= 0xFFF8 => true,
        >= 0x1BCA0 and <= 0x1BCA3 => true,
        >= 0x1D173 and <= 0x1D17A => true,
        >= 0xE0000 and <= 0xE0FFF => true,
        _ => false
    };

    private static bool IsAllowed(Rune rune)
    {
        switch (Rune.GetUnicodeCategory(rune))
        {
            case UnicodeCategory.UppercaseLetter:
            case UnicodeCategory.LowercaseLetter:
            case UnicodeCategory.TitlecaseLetter:
            case UnicodeCategory.ModifierLetter:
            case UnicodeCategory.OtherLetter:
            case UnicodeCategory.DecimalDigitNumber:
            case UnicodeCategory.NonSpacingMark:
            case UnicodeCategory.SpacingCombiningMark:
            case UnicodeCategory.EnclosingMark:
                return true;
            default:
                return rune.IsAscii && AllowedPunctuation.Contains((char)rune.Value, StringComparison.Ordinal);
        }
    }
}

/// <summary>Where a switch record stands. Running, Stopped and Failed are open; the others are closed.</summary>
public enum ProfileSwitchState
{
    Running,
    Stopped,
    Failed,
    Completed,
    Kept,
    Superseded,

    /// <summary>Cancelled after the record was written and before the first step: nothing was changed.</summary>
    Cancelled,

    /// <summary>
    /// A one-transaction switch (ADR 0013, phase 3) whose transaction did not commit and changed
    /// nothing: it was refused before its first change or rolled back. Closed.
    /// </summary>
    NotApplied
}

/// <summary>
/// The durable note of a switch, written before its first change. It is not the source of truth:
/// what is installed is always read from the ownership records. It references no folder.
/// </summary>
/// <param name="ProfileId">The profile switched to, or null for an undo.</param>
/// <param name="ProfileName">The name shown when the switch started; never logged.</param>
/// <param name="LastOutcome">A code for the last step's outcome (an enum name), never a message or a path.</param>
/// <param name="IsOneTransaction">
/// True for a record written by the one-transaction switch (ADR 0013, phase 3, owner decision O6):
/// the switch is one journaled batch, so it never stays half done; after an interruption the
/// installer undoes or finishes it at the next change of the game, and the record offers only
/// Dismiss. False for a record of the earlier step-by-step switch, which keeps Finish, Undo and Keep.
/// </param>
public sealed record ProfileSwitchRecord(
    string Id,
    string GameId,
    string? ProfileId,
    string? ProfileName,
    ProfileSwitchState State,
    int StepsTotal,
    int StepsDone,
    string? LastOutcome,
    IReadOnlyList<ProfileEntry> Before,
    IReadOnlyList<ProfileEntry> Target,
    DateTimeOffset StartedUtc,
    DateTimeOffset UpdatedUtc,
    bool IsOneTransaction = false)
{
    public bool IsOpen => State is ProfileSwitchState.Running or ProfileSwitchState.Stopped or ProfileSwitchState.Failed;
}

public enum ProfileStoreState
{
    /// <summary>The profiles could be read.</summary>
    Available,

    /// <summary>
    /// The content is damaged: the integrity check failed, the layout is unexpected or SQLite
    /// does not see a database. Only this state can be reset ("Start with empty profiles").
    /// </summary>
    Unreadable,

    /// <summary>Another program or window holds the file or a lock on it; try again later.</summary>
    InUse,

    /// <summary>
    /// The location is not a plain folder and file (a link, a junction, a second hard link, an
    /// unexpected SQLite sidecar) or cannot be checked. Nothing there is changed.
    /// </summary>
    Refused,

    /// <summary>The file was written by a newer Cryostation; it is left alone.</summary>
    NewerVersion
}

/// <summary>What the profiles file holds for one game, every row checked when read.</summary>
/// <param name="DamagedProfileIds">Profiles whose rows failed the checks; they can only be deleted.</param>
/// <param name="UnidentifiedDamagedCount">Damaged rows without a usable identifier.</param>
/// <param name="OpenSwitch">The unfinished switch of this game, if one is recorded.</param>
/// <param name="SwitchRecordDamaged">True when an open switch record of this game failed the checks.</param>
public sealed record ProfileStoreSnapshot(
    ProfileStoreState State,
    IReadOnlyList<ModProfile> Profiles,
    IReadOnlyList<string> DamagedProfileIds,
    int UnidentifiedDamagedCount,
    ProfileSwitchRecord? OpenSwitch,
    bool SwitchRecordDamaged)
{
    public static ProfileStoreSnapshot Unreadable { get; } = new(ProfileStoreState.Unreadable, [], [], 0, null, false);

    public static ProfileStoreSnapshot Newer { get; } = new(ProfileStoreState.NewerVersion, [], [], 0, null, false);

    public static ProfileStoreSnapshot Busy { get; } = new(ProfileStoreState.InUse, [], [], 0, null, false);

    public static ProfileStoreSnapshot RefusedLocation { get; } = new(ProfileStoreState.Refused, [], [], 0, null, false);

    /// <summary>
    /// The display names the file keeps for the game's mods, by mod ID (owner decision D5), each
    /// checked when read; a name that fails the checks is left out and the ID is shown instead.
    /// Display text only.
    /// </summary>
    public IReadOnlyDictionary<string, string> ModNames { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public bool IsAvailable => State == ProfileStoreState.Available;

    public int DamagedCount => DamagedProfileIds.Count + UnidentifiedDamagedCount;
}

public enum ProfileWriteOutcome
{
    Saved,
    InvalidName,
    NameTaken,
    LimitReached,
    InvalidEntries,

    /// <summary>The profile was changed or deleted in another window since it was read.</summary>
    Conflict,
    NotFound,
    StoreUnavailable,

    /// <summary>The installation records could not be read, so the current mods are not known.</summary>
    RecordsUnavailable
}

public sealed record ProfileWriteResult(ProfileWriteOutcome Outcome, ModProfile? Profile = null, ProfileNameError NameError = ProfileNameError.None)
{
    public bool Succeeded => Outcome == ProfileWriteOutcome.Saved;
}

/// <summary>
/// The local profiles file (ADR 0011, decision D1): profiles, switch records and one lock file per
/// game. It is local data the user can edit, so every row is checked when read, and it grants
/// nothing: a switch still needs the signed catalog for every release it installs.
/// </summary>
public interface IModProfileStore
{
    ProfileStoreSnapshot Load(string gameId);

    ProfileWriteResult Create(string gameId, string name, IReadOnlyList<ProfileEntry> entries);

    ProfileWriteResult Rename(string profileId, long expectedRevision, string name);

    ProfileWriteResult ReplaceEntries(string profileId, long expectedRevision, IReadOnlyList<ProfileEntry> entries);

    /// <param name="expectedRevision">Null deletes a damaged profile, whose revision cannot be trusted.</param>
    ProfileWriteResult Delete(string profileId, long? expectedRevision);

    /// <summary>
    /// Records a switch before its first change and closes any other open switch of the game as
    /// superseded, in one transaction. Throws when it cannot be written.
    /// </summary>
    /// <param name="modNames">
    /// Display names of the record's mods (owner decision D5), kept in the same transaction so the
    /// note after an interruption can name them without a catalog. Names of other mods and names
    /// that fail <see cref="ProfileRules.IsValidModName"/> are not kept; display text only.
    /// </param>
    void BeginSwitch(ProfileSwitchRecord record, IReadOnlyDictionary<string, string>? modNames = null);

    /// <summary>
    /// Keeps display names of a game's mods (owner decision D5), replacing older names of the same
    /// mods. Names that fail <see cref="ProfileRules.IsValidModName"/> are not kept; once
    /// <see cref="ProfileRules.MaxModNamesPerGame"/> names are kept for the game, only names of mods
    /// already named are replaced. Display text only. Throws when it cannot be written.
    /// </summary>
    void RememberModNames(string gameId, IReadOnlyDictionary<string, string> modNames);

    /// <summary>
    /// Records progress or the end of a switch. Only a record that is still running is changed;
    /// a record that was closed or superseded meanwhile, or one that cannot be written, throws.
    /// </summary>
    void UpdateSwitch(string switchId, ProfileSwitchState state, int stepsDone, string? lastOutcome);

    /// <summary>
    /// Closes every open switch record of the game ("Keep current mods"), including a damaged one,
    /// while holding the game's switch lock. Returns false, closing nothing, when a switch holds
    /// the lock. Throws when it cannot be written.
    /// </summary>
    bool CloseOpenSwitches(string gameId, ProfileSwitchState state);

    /// <summary>
    /// Takes the game's switch lock for the life of the returned handle, or returns null when it is
    /// held (by another launcher window, or by a switch of this process).
    /// </summary>
    IDisposable? TryAcquireSwitchLock(string gameId);

    /// <summary>True when another launcher process holds the game's switch lock. A lock of this process does not count.</summary>
    bool IsSwitchRunningElsewhere(string gameId);

    /// <summary>
    /// "Start with empty profiles" (decision D9): renames an unreadable file aside, keeps it, and
    /// starts an empty one. Refuses for a readable file or one written by a newer version.
    /// </summary>
    bool ResetUnreadable();
}

/// <summary>One release recorded as installed by the launcher, with its package hash.</summary>
public sealed record InstalledRelease(string ModId, string Version, string PackageSha256)
{
    public ProfileEntry ToEntry() => new(ModId, Version, PackageSha256);
}

/// <summary>The recorded releases of one registered game folder. The path stays in memory only.</summary>
public sealed record GameReleases(string GameId, string RootPath, IReadOnlyList<InstalledRelease> Releases);

/// <param name="IsAvailable">False when the ownership records could not be read.</param>
public sealed record InstalledReleasesSnapshot(bool IsAvailable, IReadOnlyList<GameReleases> Games)
{
    public static InstalledReleasesSnapshot Unavailable { get; } = new(false, []);

    public GameReleases? ForGame(string gameId) =>
        Games.FirstOrDefault(game => string.Equals(game.GameId, gameId, StringComparison.Ordinal));
}

/// <summary>
/// The launcher's own ownership records with package hashes, per registered and available game
/// folder. Never a development preview. Read-only; grants nothing.
/// </summary>
public interface IInstalledReleasesSource
{
    InstalledReleasesSnapshot GetReleases();
}
