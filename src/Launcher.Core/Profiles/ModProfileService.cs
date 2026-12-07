using Launcher.Core.Catalog;

namespace Launcher.Core.Profiles;

/// <summary>The profiles of one game together with what is installed now.</summary>
/// <param name="CurrentEntries">The releases the ownership records list for the game now, or null when they cannot be read.</param>
/// <param name="Matching">The profile whose entries equal the current releases exactly, if any.</param>
/// <param name="SwitchRunningElsewhere">True when another launcher window holds this game's switch lock.</param>
/// <param name="IsInterrupted">True when the open switch is recorded as running but nobody holds its lock.</param>
public sealed record GameProfiles(
    ProfileStoreState State,
    IReadOnlyList<ModProfile> Profiles,
    IReadOnlyList<string> DamagedProfileIds,
    int DamagedCount,
    IReadOnlyList<ProfileEntry>? CurrentEntries,
    ModProfile? Matching,
    ProfileSwitchRecord? OpenSwitch,
    bool SwitchRecordDamaged,
    bool SwitchRunningElsewhere,
    bool IsInterrupted)
{
    public bool RecordsAvailable => CurrentEntries is not null;

    /// <summary>
    /// Display names the profiles file keeps for the game's mods, by mod ID (owner decision D5):
    /// shown when the catalog does not name a mod. Display text only, never used for matching.
    /// </summary>
    public IReadOnlyDictionary<string, string> ModNames { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>Create, rename, save-current and delete (decision D7), and the switch-record actions that change no game file.</summary>
public interface IModProfileService
{
    GameProfiles Load(string gameId);

    ProfileWriteResult CreateFromCurrent(string gameId, string name);

    ProfileWriteResult Rename(string profileId, long expectedRevision, string name);

    /// <summary>"Save current mods": replaces the entries with what the records list now (decision D6).</summary>
    ProfileWriteResult SaveCurrent(string gameId, string profileId, long expectedRevision);

    ProfileWriteResult Delete(string profileId, long? expectedRevision);

    /// <summary>
    /// "Keep current mods": closes the game's unfinished switch without changing anything. False
    /// when a switch holds the game's lock (in this or another window); nothing is closed then.
    /// </summary>
    bool KeepCurrentMods(string gameId);

    /// <summary>"Start with empty profiles" for an unreadable file; the old file is kept beside it.</summary>
    bool ResetUnreadable();

    bool IsSwitchRunningElsewhere(string gameId);
}

/// <summary>
/// Profile management over the profiles store and the launcher's own ownership records. It
/// changes no game file and grants nothing.
/// </summary>
/// <param name="catalog">
/// The session's catalog, or null. When this session has loaded a signed catalog, the display
/// names of a saved profile's mods are kept with the profiles (owner decision D5); the catalog is
/// only read, never loaded from here.
/// </param>
public sealed class ModProfileService(IModProfileStore store, IInstalledReleasesSource releases, ICatalogService? catalog = null) : IModProfileService
{
    private readonly IModProfileStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly IInstalledReleasesSource _releases = releases ?? throw new ArgumentNullException(nameof(releases));

    public GameProfiles Load(string gameId)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        var current = CurrentEntries(gameId);
        var snapshot = _store.Load(gameId);
        if (!snapshot.IsAvailable)
        {
            return new GameProfiles(snapshot.State, [], [], 0, current, null, null, false, false, false);
        }

        var matching = current is null
            ? null
            : snapshot.Profiles.FirstOrDefault(profile => ProfileRules.SameReleases(profile.Entries, current));
        var elsewhere = _store.IsSwitchRunningElsewhere(gameId);
        var interrupted = false;
        if (snapshot.OpenSwitch is { State: ProfileSwitchState.Running } && !elsewhere)
        {
            // Recorded as running: interrupted when nobody holds its lock, not even this process.
            using var probe = _store.TryAcquireSwitchLock(gameId);
            interrupted = probe is not null;
        }

        return new GameProfiles(
            ProfileStoreState.Available,
            snapshot.Profiles,
            snapshot.DamagedProfileIds,
            snapshot.DamagedCount,
            current,
            matching,
            snapshot.OpenSwitch,
            snapshot.SwitchRecordDamaged,
            elsewhere,
            interrupted)
        {
            ModNames = snapshot.ModNames
        };
    }

    public ProfileWriteResult CreateFromCurrent(string gameId, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        var nameError = ProfileRules.ValidateName(name, out _);
        if (nameError != ProfileNameError.None)
        {
            return new ProfileWriteResult(ProfileWriteOutcome.InvalidName, NameError: nameError);
        }

        if (CurrentEntries(gameId) is not { } current)
        {
            return new ProfileWriteResult(ProfileWriteOutcome.RecordsUnavailable);
        }

        var result = _store.Create(gameId, name, current);
        RememberNames(result, gameId, current);
        return result;
    }

    public ProfileWriteResult Rename(string profileId, long expectedRevision, string name)
    {
        var nameError = ProfileRules.ValidateName(name, out _);
        return nameError != ProfileNameError.None
            ? new ProfileWriteResult(ProfileWriteOutcome.InvalidName, NameError: nameError)
            : _store.Rename(profileId, expectedRevision, name);
    }

    public ProfileWriteResult SaveCurrent(string gameId, string profileId, long expectedRevision)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        if (CurrentEntries(gameId) is not { } current)
        {
            return new ProfileWriteResult(ProfileWriteOutcome.RecordsUnavailable);
        }

        var result = _store.ReplaceEntries(profileId, expectedRevision, current);
        RememberNames(result, gameId, current);
        return result;
    }

    public ProfileWriteResult Delete(string profileId, long? expectedRevision) => _store.Delete(profileId, expectedRevision);

    public bool KeepCurrentMods(string gameId) => _store.CloseOpenSwitches(gameId, ProfileSwitchState.Kept);

    public bool ResetUnreadable() => _store.ResetUnreadable();

    public bool IsSwitchRunningElsewhere(string gameId) => _store.IsSwitchRunningElsewhere(gameId);

    /// <summary>
    /// After a profile was saved: keeps the display names that the signed catalog of this session
    /// gives for its mods (owner decision D5). Best effort: names are display text, so a catalog
    /// that is not loaded or not signed, or a write that fails, changes nothing and the saved
    /// profile stays saved.
    /// </summary>
    private void RememberNames(ProfileWriteResult result, string gameId, IReadOnlyList<ProfileEntry> entries)
    {
        if (!result.Succeeded || catalog is null)
        {
            return;
        }

        try
        {
            if (catalog.LoadedResult is not { Snapshot: { } snapshot } loaded || !loaded.Trust.GrantsInstallAuthority())
            {
                return;
            }

            var names = ProfileRules.ModNamesFrom(snapshot, entries.Select(entry => entry.ModId));
            if (names.Count > 0)
            {
                _store.RememberModNames(gameId, names);
            }
        }
#pragma warning disable CA1031 // A display name that cannot be kept is not an error of the saved profile.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private IReadOnlyList<ProfileEntry>? CurrentEntries(string gameId)
    {
        var snapshot = _releases.GetReleases();
        if (!snapshot.IsAvailable)
        {
            return null;
        }

        // A game without an available registered folder has no records here: nothing is installed that is known.
        return snapshot.ForGame(gameId) is { } game
            ? ProfileRules.Sorted(game.Releases.Select(release => release.ToEntry()))
            : null;
    }
}
