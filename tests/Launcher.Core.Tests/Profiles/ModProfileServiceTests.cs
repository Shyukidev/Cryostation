using Launcher.Core.Catalog;
using Launcher.Core.Profiles;

namespace Launcher.Core.Tests.Profiles;

public sealed class ModProfileServiceTests
{
    private const string ProfileId = "7f0c9b0e-0f4a-4d5e-9a51-3b9e3c7a1d20";

    [Fact]
    public void AProfileIsCreatedFromWhatTheRecordsListNow()
    {
        var world = new SwitchWorld();
        world.Install("b", "1.0.0");
        world.Install("a", "2.0.0");
        var store = new CapturingStore();
        var service = new ModProfileService(store, world.Releases);

        var result = service.CreateFromCurrent(SwitchWorld.Game, " Vanilla+ ");

        Assert.True(result.Succeeded);
        Assert.Equal(" Vanilla+ ", store.CreatedName);
        Assert.Equal(["a", "b"], store.CreatedEntries!.Select(entry => entry.ModId));
        Assert.Equal(world.Recorded["a"], store.CreatedEntries![0]);
    }

    /// <summary>
    /// Owner decision D5: a saved profile keeps the signed catalog's display names of its mods, so
    /// it can be named later without a catalog; saving the current mods into a profile does too.
    /// </summary>
    [Fact]
    public void ASavedProfileKeepsTheSignedCatalogsNamesOfItsMods()
    {
        var world = new SwitchWorld();
        world.Install("a", "1.0.0");
        world.Install("b", "1.0.0");
        world.List(SwitchWorld.Entry("unrelated", "1.0.0"));
        var store = new CapturingStore();
        var service = new ModProfileService(store, world.Releases, world.Catalog);

        Assert.True(service.CreateFromCurrent(SwitchWorld.Game, "Run").Succeeded);
        Assert.True(service.SaveCurrent(SwitchWorld.Game, ProfileId, 1).Succeeded);

        var expected = new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "Mod a", ["b"] = "Mod b" };
        Assert.Equal(2, store.Remembered.Count);
        Assert.All(store.Remembered, remembered =>
        {
            Assert.Equal(SwitchWorld.Game, remembered.GameId);
            Assert.Equal(expected, remembered.Names);
        });
    }

    /// <summary>
    /// Names are kept only from a signed catalog this session already loaded, and only for a
    /// profile that was saved; the service never loads the catalog itself.
    /// </summary>
    [Theory]
    [InlineData("unsigned")]
    [InlineData("fixture")]
    [InlineData("not-loaded")]
    [InlineData("not-saved")]
    public void NoNamesAreKeptWithoutASignedCatalogOrASavedProfile(string variant)
    {
        var world = new SwitchWorld();
        world.Install("a", "1.0.0");
        world.Catalog.Trust = variant switch
        {
            "unsigned" => CatalogTrust.Unsigned,
            "fixture" => CatalogTrust.DevelopmentFixture,
            _ => CatalogTrust.Signed
        };
        world.Catalog.Loaded = variant != "not-loaded";
        var store = new CapturingStore
        {
            NextOutcome = variant == "not-saved" ? ProfileWriteOutcome.NameTaken : ProfileWriteOutcome.Saved
        };
        var service = new ModProfileService(store, world.Releases, world.Catalog);

        service.CreateFromCurrent(SwitchWorld.Game, "Run");
        service.SaveCurrent(SwitchWorld.Game, ProfileId, 1);

        Assert.Empty(store.Remembered);
        Assert.Equal(0, world.Catalog.LoadCalls);
    }

    /// <summary>A name that cannot be kept is display text only: the saved profile stays saved.</summary>
    [Fact]
    public void ANameThatCannotBeKeptDoesNotFailTheSavedProfile()
    {
        var world = new SwitchWorld();
        world.Install("a", "1.0.0");
        var store = new CapturingStore { RememberFailure = new IOException("The profiles file cannot be written.") };
        var service = new ModProfileService(store, world.Releases, world.Catalog);

        Assert.True(service.CreateFromCurrent(SwitchWorld.Game, "Run").Succeeded);
        Assert.True(service.SaveCurrent(SwitchWorld.Game, ProfileId, 1).Succeeded);
        Assert.Equal("Run", store.CreatedName);
    }

    /// <summary>The names the profiles file keeps are passed on with the game's profiles.</summary>
    [Fact]
    public void TheKeptNamesArePassedOnWithTheProfiles()
    {
        var world = new SwitchWorld();
        var store = new CapturingStore { Names = new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "Alpha" } };

        var loaded = new ModProfileService(store, world.Releases).Load(SwitchWorld.Game);

        Assert.Equal("Alpha", loaded.ModNames["a"]);
    }

    [Fact]
    public void NothingIsSavedWhenTheRecordsOrTheNameCannotBeUsed()
    {
        var world = new SwitchWorld();
        var store = new CapturingStore();
        var service = new ModProfileService(store, world.Releases);

        Assert.Equal(ProfileWriteOutcome.InvalidName, service.CreateFromCurrent(SwitchWorld.Game, "bad‮name").Outcome);
        world.Releases.Available = false;
        Assert.Equal(ProfileWriteOutcome.RecordsUnavailable, service.CreateFromCurrent(SwitchWorld.Game, "Fine").Outcome);
        Assert.Equal(ProfileWriteOutcome.RecordsUnavailable, service.SaveCurrent(SwitchWorld.Game, ProfileId, 1).Outcome);
        // A game without a registered folder has no known current mods either.
        world.Releases.Available = true;
        Assert.Equal(ProfileWriteOutcome.RecordsUnavailable, service.CreateFromCurrent("skul", "Fine").Outcome);
        Assert.Null(store.CreatedName);
    }

    [Fact]
    public void TheMatchingProfileIsTheOneWhoseEntriesEqualTheRecordsExactly()
    {
        var world = new SwitchWorld();
        var a = world.Install("a", "1.0.0");
        var store = new CapturingStore
        {
            Profiles =
            [
                Profile("10000000-0000-4000-8000-000000000001", "Other package", a with { PackageSha256 = SwitchWorld.Hash("a", "1.0.0", 3) }),
                Profile("10000000-0000-4000-8000-000000000002", "Exact", a),
                Profile("10000000-0000-4000-8000-000000000003", "Superset", a, SwitchWorld.Entry("b", "1.0.0"))
            ]
        };

        var loaded = new ModProfileService(store, world.Releases).Load(SwitchWorld.Game);

        Assert.Equal("Exact", loaded.Matching!.Name);
        Assert.Equal([a], loaded.CurrentEntries);
    }

    [Fact]
    public void ARunningRecordWhoseLockIsFreeIsInterruptedAndOneHeldElsewhereIsNot()
    {
        var world = new SwitchWorld();
        var store = new CapturingStore { Open = Record(ProfileSwitchState.Running) };
        var service = new ModProfileService(store, world.Releases);

        var interrupted = service.Load(SwitchWorld.Game);
        Assert.True(interrupted.IsInterrupted);
        Assert.False(interrupted.SwitchRunningElsewhere);
        Assert.False(store.LockHeld);

        store.HeldElsewhere = true;
        var elsewhere = service.Load(SwitchWorld.Game);
        Assert.False(elsewhere.IsInterrupted);
        Assert.True(elsewhere.SwitchRunningElsewhere);

        // A switch of this process holds the lock: running here, neither interrupted nor elsewhere.
        store.HeldElsewhere = false;
        using (store.TryAcquireSwitchLock(SwitchWorld.Game))
        {
            var here = service.Load(SwitchWorld.Game);
            Assert.False(here.IsInterrupted);
            Assert.False(here.SwitchRunningElsewhere);
        }

        store.Open = Record(ProfileSwitchState.Stopped);
        Assert.False(service.Load(SwitchWorld.Game).IsInterrupted);
    }

    [Fact]
    public void KeepClosesTheOpenSwitchAsKept()
    {
        var store = new CapturingStore { Open = Record(ProfileSwitchState.Failed), HeldElsewhere = true };
        var service = new ModProfileService(store, new SwitchWorld().Releases);
        Assert.False(service.KeepCurrentMods(SwitchWorld.Game));
        Assert.Null(store.ClosedAs);

        store.HeldElsewhere = false;
        Assert.True(service.KeepCurrentMods(SwitchWorld.Game));
        Assert.Equal(ProfileSwitchState.Kept, store.ClosedAs);
    }

    private static ModProfile Profile(string id, string name, params ProfileEntry[] entries) =>
        new(id, SwitchWorld.Game, name, entries, 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private static ProfileSwitchRecord Record(ProfileSwitchState state) => new(
        ProfileId, SwitchWorld.Game, null, "Run", state, 2, 1, null, [], [], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private sealed class CapturingStore : IModProfileStore
    {
        public List<ModProfile> Profiles { get; init; } = [];

        public ProfileSwitchRecord? Open { get; set; }

        public bool HeldElsewhere { get; set; }

        public bool LockHeld { get; private set; }

        public string? CreatedName { get; private set; }

        public IReadOnlyList<ProfileEntry>? CreatedEntries { get; private set; }

        public ProfileSwitchState? ClosedAs { get; private set; }

        public IReadOnlyDictionary<string, string> Names { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);

        public List<(string GameId, IReadOnlyDictionary<string, string> Names)> Remembered { get; } = [];

        public Exception? RememberFailure { get; set; }

        public ProfileWriteOutcome NextOutcome { get; set; } = ProfileWriteOutcome.Saved;

        public ProfileStoreSnapshot Load(string gameId) => new(ProfileStoreState.Available, Profiles, [], 0, Open, false) { ModNames = Names };

        public ProfileWriteResult Create(string gameId, string name, IReadOnlyList<ProfileEntry> entries)
        {
            CreatedName = name;
            CreatedEntries = entries;
            return new ProfileWriteResult(NextOutcome);
        }

        public ProfileWriteResult Rename(string profileId, long expectedRevision, string name) => new(ProfileWriteOutcome.Saved);

        public ProfileWriteResult ReplaceEntries(string profileId, long expectedRevision, IReadOnlyList<ProfileEntry> entries) => new(NextOutcome);

        public ProfileWriteResult Delete(string profileId, long? expectedRevision) => new(ProfileWriteOutcome.Saved);

        public void BeginSwitch(ProfileSwitchRecord record, IReadOnlyDictionary<string, string>? modNames = null) => throw new NotSupportedException();

        public void RememberModNames(string gameId, IReadOnlyDictionary<string, string> modNames)
        {
            if (RememberFailure is not null)
            {
                throw RememberFailure;
            }

            Remembered.Add((gameId, modNames));
        }

        public void UpdateSwitch(string switchId, ProfileSwitchState state, int stepsDone, string? lastOutcome) => throw new NotSupportedException();

        public bool CloseOpenSwitches(string gameId, ProfileSwitchState state)
        {
            if (HeldElsewhere || LockHeld)
            {
                return false;
            }

            ClosedAs = state;
            return true;
        }

        public IDisposable? TryAcquireSwitchLock(string gameId)
        {
            if (HeldElsewhere || LockHeld)
            {
                return null;
            }

            LockHeld = true;
            return new Release(this);
        }

        public bool IsSwitchRunningElsewhere(string gameId) => HeldElsewhere;

        public bool ResetUnreadable() => false;

        private sealed class Release(CapturingStore owner) : IDisposable
        {
            public void Dispose() => owner.LockHeld = false;
        }
    }
}
