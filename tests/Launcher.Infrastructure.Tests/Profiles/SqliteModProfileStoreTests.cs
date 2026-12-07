using System.Text;
using Launcher.Core.Profiles;
using Launcher.Infrastructure.Profiles;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Infrastructure.Tests.Profiles;

/// <summary>The profiles file of ADR 0011 in a temporary folder: rows checked on read, locks, corruption, concurrency.</summary>
public sealed class SqliteModProfileStoreTests : IDisposable
{
    private const string Game = "inscryption";
    private readonly TemporaryDirectory _temporary = new();

    public SqliteModProfileStoreTests()
    {
        SqliteConnection.ClearAllPools();
    }

    private string Folder => Path.Combine(_temporary.Path, "profiles");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temporary.Dispose();
    }

    [Fact]
    public void AProfileIsSavedReadBackAndKeepsNoPathOrMachineData()
    {
        var store = NewStore();
        var entries = new[] { Entry("b"), Entry("a", "2.0.0") };

        var created = store.Create(Game, "  Challenge run ", entries);

        Assert.True(created.Succeeded);
        var profile = created.Profile!;
        Assert.True(ProfileRules.IsValidId(profile.Id));
        Assert.Equal("Challenge run", profile.Name);
        Assert.Equal(["a", "b"], profile.Entries.Select(entry => entry.ModId));
        Assert.Equal(1, profile.Revision);
        var loaded = NewStore().Load(Game);
        Assert.Equal(ProfileStoreState.Available, loaded.State);
        Assert.Equivalent(profile, Assert.Single(loaded.Profiles), strict: true);
        Assert.Empty(NewStore().Load("skul").Profiles);

        // The file holds no folder, user or machine name.
        var bytes = File.ReadAllBytes(Path.Combine(Folder, SqliteModProfileStore.DatabaseFileName));
        foreach (var secret in new[] { _temporary.Path, Environment.UserName, Environment.MachineName, Path.GetTempPath() })
        {
            Assert.False(Contains(bytes, secret), "The profiles file contains private data.");
        }
    }

    [Fact]
    public void NamesAreUniquePerGameIgnoringCaseAndTheLimitsHold()
    {
        var store = NewStore();
        Assert.True(store.Create(Game, "Vanilla", []).Succeeded);
        Assert.Equal(ProfileWriteOutcome.NameTaken, store.Create(Game, "VANILLA", []).Outcome);
        Assert.True(store.Create("skul", "Vanilla", []).Succeeded);
        Assert.Equal(ProfileWriteOutcome.InvalidName, store.Create(Game, "bad\u200Bname", []).Outcome);
        Assert.Equal(ProfileWriteOutcome.InvalidEntries, store.Create(Game, "Dup", [Entry("a"), Entry("a", "2.0.0")]).Outcome);
        Assert.Equal(
            ProfileWriteOutcome.InvalidEntries,
            store.Create(Game, "Too many", Enumerable.Range(0, 65).Select(index => Entry("m" + index)).ToList()).Outcome);
        for (var index = 1; index < ProfileRules.MaxProfilesPerGame; index++)
        {
            Assert.True(store.Create(Game, "Profile " + index, []).Succeeded);
        }

        Assert.Equal(ProfileWriteOutcome.LimitReached, store.Create(Game, "One more", []).Outcome);
    }

    [Fact]
    public void EditsCarryTheRevisionTheyWereMadeForSoAnotherWindowsChangeIsNotOverwritten()
    {
        var first = NewStore();
        var second = NewStore();
        var profile = first.Create(Game, "Run", [Entry("a")]).Profile!;

        var renamed = second.Rename(profile.Id, profile.Revision, "Run 2");
        Assert.True(renamed.Succeeded);
        Assert.Equal(2, renamed.Profile!.Revision);

        Assert.Equal(ProfileWriteOutcome.Conflict, first.ReplaceEntries(profile.Id, profile.Revision, [Entry("b")]).Outcome);
        Assert.Equal(ProfileWriteOutcome.Conflict, first.Delete(profile.Id, profile.Revision).Outcome);
        var replaced = first.ReplaceEntries(profile.Id, 2, [Entry("b")]);
        Assert.True(replaced.Succeeded);
        Assert.Equal(["b"], replaced.Profile!.Entries.Select(entry => entry.ModId));
        Assert.True(first.Delete(profile.Id, 3).Succeeded);
        Assert.Equal(ProfileWriteOutcome.NotFound, first.Rename(profile.Id, 3, "Gone").Outcome);
        Assert.Empty(second.Load(Game).Profiles);
    }

    [Theory]
    [InlineData("UPDATE profiles SET name = 'bad\u202Ename', name_key = 'BAD\u202ENAME'")]
    [InlineData("UPDATE profiles SET name_key = 'SOMETHING ELSE'")]
    [InlineData("UPDATE profiles SET revision = 0")]
    [InlineData("UPDATE profiles SET created_utc = 'yesterday'")]
    [InlineData("UPDATE profile_entries SET package_sha256 = 'ABC'")]
    [InlineData("UPDATE profile_entries SET version = '1.0'")]
    [InlineData("UPDATE profile_entries SET mod_id = 'C:\\Windows'")]
    [InlineData("UPDATE profiles SET revision = 'x'")]
    public void ARowThatFailsItsChecksIsDamagedAndCanOnlyBeDeleted(string tamper)
    {
        var store = NewStore();
        var damaged = store.Create(Game, "Damaged", [Entry("a")]).Profile!;
        var key = tamper.Contains("profile_entries", StringComparison.Ordinal) ? "profile_id" : "id";
        Execute($"{tamper} WHERE {key} = '{damaged.Id}';");
        var good = store.Create(Game, "Good", [Entry("b")]);

        var loaded = store.Load(Game);

        Assert.Equal(ProfileStoreState.Available, loaded.State);
        if (good.Succeeded)
        {
            Assert.Equal("Good", Assert.Single(loaded.Profiles).Name);
        }

        Assert.Equal([damaged.Id], loaded.DamagedProfileIds);
        Assert.True(store.Delete(damaged.Id, null).Succeeded);
        Assert.Empty(store.Load(Game).DamagedProfileIds);
    }

    [Fact]
    public void AnUnidentifiedDamagedRowIsCounted()
    {
        var store = NewStore();
        var profile = store.Create(Game, "Run", []).Profile!;
        Execute($"UPDATE profiles SET id = 'not-an-id' WHERE id = '{profile.Id}';");

        var loaded = store.Load(Game);

        Assert.Empty(loaded.Profiles);
        Assert.Equal(1, loaded.UnidentifiedDamagedCount);
        Assert.Equal(1, loaded.DamagedCount);
    }

    [Fact]
    public void GarbageATruncatedFileAndAnUnexpectedLayoutAreUnreadableAndLeftAlone()
    {
        Directory.CreateDirectory(Folder);
        var database = Path.Combine(Folder, SqliteModProfileStore.DatabaseFileName);
        File.WriteAllBytes(database, Encoding.ASCII.GetBytes("this is not a database at all, just text that is long enough"));
        var garbage = File.ReadAllBytes(database);

        Assert.Equal(ProfileStoreState.Unreadable, NewStore().Load(Game).State);
        Assert.Equal(ProfileWriteOutcome.StoreUnavailable, NewStore().Create(Game, "Run", []).Outcome);
        Assert.Equal(garbage, File.ReadAllBytes(database));

        File.Delete(database);
        var store = NewStore();
        store.Create(Game, "Run", [Entry("a")]);
        var bytes = File.ReadAllBytes(database);
        File.WriteAllBytes(database, bytes[..(bytes.Length / 2)]);
        Assert.Equal(ProfileStoreState.Unreadable, NewStore().Load(Game).State);

        File.Delete(database);
        using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE something_else (x INTEGER); PRAGMA user_version = 1;";
            command.ExecuteNonQuery();
        }

        Assert.Equal(ProfileStoreState.Unreadable, NewStore().Load(Game).State);
    }

    [Fact]
    public void AFileFromANewerVersionIsLeftAloneAndCannotBeReset()
    {
        var store = NewStore();
        store.Create(Game, "Run", []);
        Execute("PRAGMA user_version = 4;");
        var database = Path.Combine(Folder, SqliteModProfileStore.DatabaseFileName);
        var before = File.ReadAllBytes(database);

        Assert.Equal(ProfileStoreState.NewerVersion, store.Load(Game).State);
        Assert.Equal(ProfileWriteOutcome.StoreUnavailable, store.Create(Game, "Other", []).Outcome);
        Assert.False(store.ResetUnreadable());
        Assert.Equal(before, File.ReadAllBytes(database));
    }

    [Fact]
    public void StartingWithEmptyProfilesRenamesAnUnreadableFileAsideAndKeepsIt()
    {
        Directory.CreateDirectory(Folder);
        var database = Path.Combine(Folder, SqliteModProfileStore.DatabaseFileName);
        var garbage = Encoding.ASCII.GetBytes("garbage garbage garbage garbage garbage garbage garbage garbage garbage");
        File.WriteAllBytes(database, garbage);
        var store = NewStore();

        Assert.True(store.ResetUnreadable());

        var aside = Assert.Single(Directory.GetFiles(Folder, SqliteModProfileStore.DamagedFilePrefix + "*"));
        Assert.Equal(garbage, File.ReadAllBytes(aside));
        Assert.Equal(ProfileStoreState.Available, store.Load(Game).State);
        // A readable file is never reset.
        Assert.False(store.ResetUnreadable());
    }

    [Fact]
    public void ASidecarOrALinkedFolderMakesTheFileUnreadable()
    {
        var store = NewStore();
        store.Create(Game, "Run", []);
        var wal = Path.Combine(Folder, SqliteModProfileStore.DatabaseFileName + "-wal");
        File.WriteAllText(wal, "unexpected");
        Assert.Equal(ProfileStoreState.Refused, store.Load(Game).State);
        File.Delete(wal);

        var real = Path.Combine(_temporary.Path, "real");
        Directory.CreateDirectory(real);
        var linked = Path.Combine(_temporary.Path, "linked");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(linked, real), "A junction could not be created here.");
        var linkedStore = new SqliteModProfileStore(linked, NullLogger<SqliteModProfileStore>.Instance);
        Assert.Equal(ProfileStoreState.Refused, linkedStore.Load(Game).State);
        Assert.Null(Record(linkedStore));
        Assert.Empty(Directory.GetFiles(real));
    }

    [Fact]
    public void ASwitchRecordSupersedesTheOpenOneAndIsReadBackWithItsLists()
    {
        var store = NewStore();
        var first = NewRecord();
        store.BeginSwitch(first);
        store.UpdateSwitch(first.Id, ProfileSwitchState.Failed, 1, "Conflict");
        var second = NewRecord();

        store.BeginSwitch(second);

        var open = store.Load(Game).OpenSwitch!;
        Assert.Equal(second.Id, open.Id);
        Assert.Equal(second.Before, open.Before);
        Assert.Equal(second.Target, open.Target);
        Assert.Equal("Run", open.ProfileName);
        Assert.Equal(ProfileSwitchState.Running, open.State);

        store.UpdateSwitch(second.Id, ProfileSwitchState.Stopped, 2, "Stopped");
        Assert.Equal((ProfileSwitchState.Stopped, 2, "Stopped"), (store.Load(Game).OpenSwitch!.State, store.Load(Game).OpenSwitch!.StepsDone, store.Load(Game).OpenSwitch!.LastOutcome));
        Assert.True(store.CloseOpenSwitches(Game, ProfileSwitchState.Kept));
        Assert.Null(store.Load(Game).OpenSwitch);
        Assert.Throws<ArgumentException>(() => store.UpdateSwitch(second.Id, ProfileSwitchState.Failed, 0, "has a space"));
        Assert.Throws<ArgumentException>(() => store.BeginSwitch(NewRecord() with { ProfileName = "bad\u202Ename" }));
        Assert.Throws<InvalidOperationException>(() => store.UpdateSwitch(ProfileRules.NewId(), ProfileSwitchState.Failed, 0, null));
    }

    [Theory]
    [InlineData("UPDATE profile_switches SET state = 'running'")]
    [InlineData("UPDATE profile_switches SET steps_done = 9")]
    [InlineData("UPDATE profile_switches SET last_outcome = 'C:\\Users'")]
    [InlineData("UPDATE profile_switch_entries SET package_sha256 = 'x'")]
    [InlineData("UPDATE profile_switches SET format = 3")]
    [InlineData("UPDATE profile_switches SET format = 0")]
    [InlineData("UPDATE profile_switches SET format = 2.5")]
    [InlineData("UPDATE profile_switches SET format = 'two'")]
    public void ADamagedOpenSwitchRecordIsReportedAndCanBeClosed(string tamper)
    {
        var store = NewStore();
        store.BeginSwitch(NewRecord());
        Execute(tamper + ";", tolerant: true);

        var loaded = store.Load(Game);

        if (loaded.OpenSwitch is null)
        {
            Assert.True(loaded.SwitchRecordDamaged || tamper.Contains("'running'", StringComparison.Ordinal));
        }
        else
        {
            Assert.Fail("A damaged record was read as valid.");
        }

        store.CloseOpenSwitches(Game, ProfileSwitchState.Kept);
        Assert.False(store.Load(Game).SwitchRecordDamaged);
    }

    [Fact]
    public void ARecordOfTheOneTransactionSwitchIsReadBackAsOneAndAStepByStepOneAsStepByStep()
    {
        var store = NewStore();
        var batch = NewRecord() with { IsOneTransaction = true };
        store.BeginSwitch(batch);

        Assert.True(store.Load(Game).OpenSwitch!.IsOneTransaction);
        Assert.Equal(2L, Scalar("SELECT format FROM profile_switches;"));
        Assert.Equal(3L, Scalar("PRAGMA user_version;"));

        // The new closed state "nothing was changed" closes it.
        store.UpdateSwitch(batch.Id, ProfileSwitchState.NotApplied, 0, "RolledBack");
        Assert.Null(store.Load(Game).OpenSwitch);
        Assert.False(store.Load(Game).SwitchRecordDamaged);

        store.BeginSwitch(NewRecord());
        Assert.False(store.Load(Game).OpenSwitch!.IsOneTransaction);
    }

    [Fact]
    public void AFileOfTheEarlierVersionIsMigratedOnceAndItsRecordsReadAsStepByStep()
    {
        Directory.CreateDirectory(Folder);
        var switchId = ProfileRules.NewId();
        var a = Entry("a");
        var b = Entry("b");
        Execute(
            SqliteModProfileStore.SchemaSql
            + "PRAGMA user_version = 1;"
            + "INSERT INTO profile_switches (id, game_id, profile_id, profile_name, state, steps_total, steps_done, last_outcome, started_utc, updated_utc) "
            + $"VALUES ('{switchId}', '{Game}', NULL, 'Run', 'Stopped', 2, 1, 'Succeeded', '2026-11-28T12:00:00Z', '2026-11-28T12:00:00Z');"
            + $"INSERT INTO profile_switch_entries VALUES ('{switchId}', 'before', 'a', '{a.Version}', '{a.PackageSha256}');"
            + $"INSERT INTO profile_switch_entries VALUES ('{switchId}', 'target', 'b', '{b.Version}', '{b.PackageSha256}');");

        var open = NewStore().Load(Game).OpenSwitch!;

        Assert.Equal(switchId, open.Id);
        Assert.Equal(ProfileSwitchState.Stopped, open.State);
        Assert.False(open.IsOneTransaction);
        Assert.Equal([a], open.Before);
        Assert.Equal([b], open.Target);
        Assert.Equal(3L, Scalar("PRAGMA user_version;"));
        Assert.Equal(1L, Scalar("SELECT format FROM profile_switches;"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM mod_names;"));
        // Read again as version 3: the layout check accepts exactly the migrated layout.
        Assert.Equal(ProfileStoreState.Available, NewStore().Load(Game).State);
    }

    /// <summary>
    /// Owner decision D5: a version 2 file gets the table of mod names in one write transaction;
    /// its profiles and its switch record are kept as they were, and no name is known yet (the
    /// IDs are shown until a switch or a saved profile keeps names).
    /// </summary>
    [Fact]
    public void AVersionTwoFileIsMigratedToVersionThreeAndKeepsItsProfilesAndRecords()
    {
        Directory.CreateDirectory(Folder);
        var switchId = ProfileRules.NewId();
        var a = Entry("a");
        var b = Entry("b");
        Execute(
            SqliteModProfileStore.SchemaSql
            + "PRAGMA user_version = 1;"
            + SqliteModProfileStore.MigrationToVersion2Sql
            + "INSERT INTO profile_switches (id, game_id, profile_id, profile_name, state, steps_total, steps_done, last_outcome, started_utc, updated_utc, format) "
            + $"VALUES ('{switchId}', '{Game}', NULL, 'Run', 'Running', 1, 0, NULL, '2026-11-28T12:00:00Z', '2026-11-28T12:00:00Z', 2);"
            + $"INSERT INTO profile_switch_entries VALUES ('{switchId}', 'before', 'a', '{a.Version}', '{a.PackageSha256}');"
            + $"INSERT INTO profile_switch_entries VALUES ('{switchId}', 'target', 'b', '{b.Version}', '{b.PackageSha256}');");

        var loaded = NewStore().Load(Game);

        Assert.Equal(ProfileStoreState.Available, loaded.State);
        var open = loaded.OpenSwitch!;
        Assert.Equal(switchId, open.Id);
        Assert.Equal(ProfileSwitchState.Running, open.State);
        Assert.True(open.IsOneTransaction);
        Assert.Equal([a], open.Before);
        Assert.Equal([b], open.Target);
        Assert.Empty(loaded.ModNames);
        Assert.Equal(3L, Scalar("PRAGMA user_version;"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM profile_switches;"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM mod_names;"));
        Assert.Equal(ProfileStoreState.Available, NewStore().Load(Game).State);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void TwoStoresThatBothFindTheFileUnmigratedCreateOrMigrateItOnceAndBothStayUsable(int fromVersion)
    {
        var fromVersionOne = fromVersion > 0;
        // Another launcher process (the first store) creates or migrates the file between the
        // second store's first read of the version and its write lock.
        Directory.CreateDirectory(Folder);
        var switchId = ProfileRules.NewId();
        var a = Entry("a");
        var b = Entry("b");
        if (fromVersionOne)
        {
            Execute(
                SqliteModProfileStore.SchemaSql
                + "PRAGMA user_version = 1;"
                + (fromVersion == 2 ? SqliteModProfileStore.MigrationToVersion2Sql : string.Empty)
                + "INSERT INTO profile_switches (id, game_id, profile_id, profile_name, state, steps_total, steps_done, last_outcome, started_utc, updated_utc) "
                + $"VALUES ('{switchId}', '{Game}', NULL, 'Run', 'Stopped', 2, 1, 'Succeeded', '2026-11-28T12:00:00Z', '2026-11-28T12:00:00Z');"
                + $"INSERT INTO profile_switch_entries VALUES ('{switchId}', 'before', 'a', '{a.Version}', '{a.PackageSha256}');"
                + $"INSERT INTO profile_switch_entries VALUES ('{switchId}', 'target', 'b', '{b.Version}', '{b.PackageSha256}');");
        }

        var first = NewStore();
        ProfileStoreSnapshot? firstLoad = null;
        var calls = 0;
        var second = new SqliteModProfileStore(Folder, NullLogger<SqliteModProfileStore>.Instance)
        {
            BeforeSchemaWriteLock = () =>
            {
                calls++;
                firstLoad = first.Load(Game);
            }
        };

        var secondLoad = second.Load(Game);

        Assert.Equal(1, calls);
        Assert.Equal(ProfileStoreState.Available, firstLoad!.State);
        Assert.Equal(ProfileStoreState.Available, secondLoad.State);
        Assert.Equal(3L, Scalar("PRAGMA user_version;"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM pragma_table_info('profile_switches') WHERE name = 'format';"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'mod_names';"));
        if (fromVersionOne)
        {
            foreach (var open in new[] { firstLoad.OpenSwitch!, secondLoad.OpenSwitch! })
            {
                Assert.Equal(switchId, open.Id);
                Assert.Equal(ProfileSwitchState.Stopped, open.State);
                Assert.False(open.IsOneTransaction);
                Assert.Equal([a], open.Before);
                Assert.Equal([b], open.Target);
            }

            Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM profile_switches;"));
            Assert.Equal(1L, Scalar("SELECT format FROM profile_switches;"));
        }
        else
        {
            Assert.Null(secondLoad.OpenSwitch);
        }

        // Both stay usable for writes, and each sees what the other wrote.
        Assert.True(second.Create(Game, "From the second", [a]).Succeeded);
        Assert.True(first.Create(Game, "From the first", [b]).Succeeded);
        Assert.Equal(
            ["From the first", "From the second"],
            second.Load(Game).Profiles.Select(profile => profile.Name).Order(StringComparer.Ordinal));
        Assert.Equal(ProfileStoreState.Available, NewStore().Load(Game).State);
    }

    [Fact]
    public void AVersionTwoFileWithoutTheFormatColumnOrAVersionOneFileWithItIsUnreadable()
    {
        Directory.CreateDirectory(Folder);
        Execute(SqliteModProfileStore.SchemaSql + "PRAGMA user_version = 2;");
        Assert.Equal(ProfileStoreState.Unreadable, NewStore().Load(Game).State);

        SqliteConnection.ClearAllPools();
        File.Delete(Path.Combine(Folder, SqliteModProfileStore.DatabaseFileName));
        Execute(SqliteModProfileStore.SchemaSql + SqliteModProfileStore.MigrationToVersion2Sql + "PRAGMA user_version = 1;");
        Assert.Equal(ProfileStoreState.Unreadable, NewStore().Load(Game).State);
    }

    /// <summary>
    /// Owner decision D5: the layout of each version is compared exactly. A version 3 file without
    /// the table of mod names, and a version 2 file that has it, are not files of this launcher;
    /// they are unreadable and left as they are.
    /// </summary>
    [Fact]
    public void AVersionThreeFileWithoutTheNamesTableOrAVersionTwoFileWithItIsUnreadable()
    {
        Directory.CreateDirectory(Folder);
        var database = Path.Combine(Folder, SqliteModProfileStore.DatabaseFileName);
        Execute(SqliteModProfileStore.SchemaSql + SqliteModProfileStore.MigrationToVersion2Sql + "PRAGMA user_version = 3;");
        var before = File.ReadAllBytes(database);
        Assert.Equal(ProfileStoreState.Unreadable, NewStore().Load(Game).State);
        Assert.Equal(before, File.ReadAllBytes(database));

        SqliteConnection.ClearAllPools();
        File.Delete(database);
        Execute(
            SqliteModProfileStore.SchemaSql + SqliteModProfileStore.MigrationToVersion2Sql
            + SqliteModProfileStore.MigrationToVersion3Sql + "PRAGMA user_version = 2;");
        Assert.Equal(ProfileStoreState.Unreadable, NewStore().Load(Game).State);
    }

    /// <summary>
    /// Owner decision D5: a switch record keeps the display names of its own mods in the same
    /// transaction, other names are not kept, and a name that fails the rules is skipped. Names
    /// are kept per game and replaced by a newer name of the same mod.
    /// </summary>
    [Fact]
    public void ASwitchRecordKeepsTheNamesOfItsOwnModsAndLaterNamesReplaceThem()
    {
        var store = NewStore();
        var record = NewRecord();

        store.BeginSwitch(record, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["a"] = "Alpha",
            ["b"] = "Beta",
            ["c"] = "bad\u202Ename",
            ["z"] = "Not in the record"
        });

        var loaded = store.Load(Game);
        Assert.Equal(record.Id, loaded.OpenSwitch!.Id);
        Assert.Equal(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "Alpha", ["b"] = "Beta" },
            loaded.ModNames);

        store.RememberModNames(Game, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["a"] = "Alpha Two",
            ["d"] = "Delta",
            ["C:\\Windows"] = "A path is no mod ID",
            ["e"] = new string('x', 129),
            ["f"] = " Leading space"
        });

        Assert.Equal(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "Alpha Two", ["b"] = "Beta", ["d"] = "Delta" },
            store.Load(Game).ModNames);
        Assert.Empty(store.Load("other-game").ModNames);
        Assert.Throws<ArgumentException>(() => store.RememberModNames("C:\\Games", new Dictionary<string, string>()));
    }

    /// <summary>
    /// Names are checked again when read: a row changed outside the launcher to a name with a
    /// direction override, to no text, or to an invalid mod ID is left out and the rest stay.
    /// </summary>
    [Theory]
    [InlineData("UPDATE mod_names SET display_name = 'x\u202Ey' WHERE mod_id = 'b'")]
    [InlineData("UPDATE mod_names SET display_name = x'4265' WHERE mod_id = 'b'")]
    [InlineData("UPDATE mod_names SET display_name = '' WHERE mod_id = 'b'")]
    [InlineData("UPDATE mod_names SET mod_id = '..\\b' WHERE mod_id = 'b'")]
    // Code points above U+FFFF are checked too: a tag, a musical format character, private use
    // (plane 15); and the invisible Hangul filler U+3164 (a letter by category).
    [InlineData("UPDATE mod_names SET display_name = 'Be\U000E0041ta' WHERE mod_id = 'b'")]
    [InlineData("UPDATE mod_names SET display_name = 'Be\U0001D173ta' WHERE mod_id = 'b'")]
    [InlineData("UPDATE mod_names SET display_name = 'Be\U000F0000ta' WHERE mod_id = 'b'")]
    [InlineData("UPDATE mod_names SET display_name = 'Beㅤta' WHERE mod_id = 'b'")]
    public void ANameThatFailsItsChecksWhenReadIsLeftOut(string tamper)
    {
        var store = NewStore();
        store.RememberModNames(Game, new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "Alpha", ["b"] = "Beta" });

        Execute(tamper + ";");

        var loaded = store.Load(Game);
        Assert.Equal(ProfileStoreState.Available, loaded.State);
        Assert.Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "Alpha" }, loaded.ModNames);
    }

    /// <summary>
    /// The name rule checks every code point, including those above U+FFFF: a name with a tag, a
    /// musical format character, a private-use character of plane 15 or 16, a noncharacter, or an
    /// invisible Hangul filler is not written, with a switch record or a saved profile. An
    /// assigned symbol above U+FFFF is kept.
    /// </summary>
    [Theory]
    [InlineData(0xE0041)]
    [InlineData(0xE0001)]
    [InlineData(0x1D173)]
    [InlineData(0xF0000)]
    [InlineData(0x10FFFD)]
    [InlineData(0x2FFFE)]
    [InlineData(0x3164)]
    [InlineData(0x115F)]
    public void ANameWithAnInvisibleOrUnassignedCodePointIsNotWritten(int codePoint)
    {
        var store = NewStore();
        var bad = "Be" + char.ConvertFromUtf32(codePoint) + "ta";

        store.BeginSwitch(NewRecord(), new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "Alpha \U0001F600", ["b"] = bad });
        store.RememberModNames(Game, new Dictionary<string, string>(StringComparer.Ordinal) { ["d"] = bad });

        Assert.Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "Alpha \U0001F600" }, store.Load(Game).ModNames);
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM mod_names;"));
    }

    /// <summary>
    /// A name row grown outside the launcher to millions of characters is bounded by the query
    /// itself: at most 129 characters reach the launcher, so the row fails the length check and is
    /// left out without the whole value being turned into a string.
    /// </summary>
    [Fact]
    public void AnOversizedNameRowIsLeftOutWithoutReadingItWhole()
    {
        var store = NewStore();
        store.RememberModNames(Game, new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "Alpha", ["b"] = "Beta" });
        // 16 million characters: about 32 MB as a .NET string.
        Execute("UPDATE mod_names SET display_name = replace(hex(zeroblob(8000000)), '0', 'x') WHERE mod_id = 'b';");
        Assert.Equal(16_000_000L, Scalar("SELECT length(display_name) FROM mod_names WHERE mod_id = 'b';"));
        store.Load(Game);

        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var loaded = store.Load(Game);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        Assert.Equal(ProfileStoreState.Available, loaded.State);
        Assert.Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "Alpha" }, loaded.ModNames);
        Assert.True(allocated < 8_000_000, $"Reading the names allocated {allocated} bytes.");
    }

    /// <summary>
    /// The store's read-check-write transactions (the name limit in <c>BeginSwitch</c> and
    /// <c>RememberModNames</c> counts, then inserts) rely on Microsoft.Data.Sqlite's
    /// <c>BeginTransaction()</c> without arguments starting <c>BEGIN IMMEDIATE</c>: the write lock is
    /// taken when the transaction begins, so a second writer cannot count the same rows meanwhile.
    /// If a package update made it deferred, this fails.
    /// </summary>
    [Fact]
    public void ATransactionWithoutArgumentsTakesTheWriteLockWhenItBegins()
    {
        Directory.CreateDirectory(Folder);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Folder, "begin-check.db"),
            Pooling = false,
            DefaultTimeout = 1
        };
        using var first = new SqliteConnection(builder.ToString());
        first.Open();
        using (var create = first.CreateCommand())
        {
            create.CommandText = "CREATE TABLE t (x);";
            create.ExecuteNonQuery();
        }

        using var second = new SqliteConnection(builder.ToString());
        second.Open();
        using var held = first.BeginTransaction();

        var busy = Assert.Throws<SqliteException>(() => second.BeginTransaction());
        Assert.Equal(5, busy.SqliteErrorCode); // SQLITE_BUSY
    }

    /// <summary>
    /// At most <see cref="ProfileRules.MaxModNamesPerGame"/> names are kept per game; once the limit
    /// is reached a known mod's name is still replaced, a new mod is not named.
    /// </summary>
    [Fact]
    public void TheNamesOfAGameAreLimited()
    {
        var store = NewStore();
        var many = Enumerable.Range(0, ProfileRules.MaxModNamesPerGame + 5)
            .ToDictionary(i => FormattableString.Invariant($"mod-{i:D5}"), i => FormattableString.Invariant($"Mod {i}"), StringComparer.Ordinal);

        store.RememberModNames(Game, many);
        store.RememberModNames(Game, new Dictionary<string, string>(StringComparer.Ordinal) { ["mod-00000"] = "Renamed", ["zzz"] = "New" });

        var names = store.Load(Game).ModNames;
        Assert.Equal(ProfileRules.MaxModNamesPerGame, names.Count);
        Assert.Equal("Renamed", names["mod-00000"]);
        Assert.False(names.ContainsKey("zzz"));
        Assert.Equal((long)ProfileRules.MaxModNamesPerGame, Scalar("SELECT COUNT(*) FROM mod_names;"));
    }

    [Fact]
    public void TheSwitchLockIsExclusiveAcrossStoresAndOwnLocksAreNotElsewhere()
    {
        var mine = NewStore();
        var other = NewStore();

        using (var held = mine.TryAcquireSwitchLock(Game))
        {
            Assert.NotNull(held);
            Assert.Null(mine.TryAcquireSwitchLock(Game));
            Assert.Null(other.TryAcquireSwitchLock(Game));
            Assert.False(mine.IsSwitchRunningElsewhere(Game));
            Assert.True(other.IsSwitchRunningElsewhere(Game));
            Assert.False(other.IsSwitchRunningElsewhere("skul"));
        }

        Assert.False(other.IsSwitchRunningElsewhere(Game));
        using var again = other.TryAcquireSwitchLock(Game);
        Assert.NotNull(again);
        // The lock file name is a hash of the game ID, not the ID or a path.
        Assert.All(Directory.GetFiles(Path.Combine(Folder, SqliteModProfileStore.LockDirectoryName)), file =>
            Assert.Matches("^[0-9a-f]{64}\\.lock$", Path.GetFileName(file)));
    }

    [Fact]
    public void StartingEmptyIsRefusedForAJunctionedFolderAndNothingIsRenamedInItsTarget()
    {
        var real = Path.Combine(_temporary.Path, "real");
        Directory.CreateDirectory(real);
        var garbage = Encoding.ASCII.GetBytes(new string('x', 200));
        File.WriteAllBytes(Path.Combine(real, SqliteModProfileStore.DatabaseFileName), garbage);
        var linked = Path.Combine(_temporary.Path, "linked");
        Assert.True(FileSystemLinks.TryCreateDirectoryLink(linked, real), "A junction could not be created here.");
        var store = new SqliteModProfileStore(linked, NullLogger<SqliteModProfileStore>.Instance);

        Assert.Equal(ProfileStoreState.Refused, store.Load(Game).State);
        Assert.False(store.ResetUnreadable());

        Assert.Equal([SqliteModProfileStore.DatabaseFileName], Directory.GetFiles(real).Select(Path.GetFileName));
        Assert.Equal(garbage, File.ReadAllBytes(Path.Combine(real, SqliteModProfileStore.DatabaseFileName)));
    }

    [Fact]
    public void StartingEmptyIsRefusedWhileASidecarExists()
    {
        Directory.CreateDirectory(Folder);
        var database = Path.Combine(Folder, SqliteModProfileStore.DatabaseFileName);
        var garbage = Encoding.ASCII.GetBytes(new string('x', 200));
        File.WriteAllBytes(database, garbage);
        File.WriteAllText(database + "-wal", "leftover");
        var store = NewStore();

        Assert.Equal(ProfileStoreState.Refused, store.Load(Game).State);
        Assert.False(store.ResetUnreadable());

        Assert.Equal(garbage, File.ReadAllBytes(database));
        Assert.Empty(Directory.GetFiles(Folder, SqliteModProfileStore.DamagedFilePrefix + "*"));
    }

    [Fact]
    public void AFileHeldByAnotherProgramIsInUseAndNotMoved()
    {
        Directory.CreateDirectory(Folder);
        var database = Path.Combine(Folder, SqliteModProfileStore.DatabaseFileName);
        File.WriteAllBytes(database, Encoding.ASCII.GetBytes(new string('x', 200)));
        var store = NewStore();

        using (new FileStream(database, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(ProfileStoreState.InUse, store.Load(Game).State);
            Assert.False(store.ResetUnreadable());
        }

        Assert.True(File.Exists(database));
        Assert.Empty(Directory.GetFiles(Folder, SqliteModProfileStore.DamagedFilePrefix + "*"));
        // Once it is free, damaged content can be renamed aside.
        Assert.Equal(ProfileStoreState.Unreadable, store.Load(Game).State);
        Assert.True(store.ResetUnreadable());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AJournalThatIsALinkIsRefusedAndItsTargetIsUnchanged(bool hardLink)
    {
        var store = NewStore();
        store.Create(Game, "Run", []);
        var journal = Path.Combine(Folder, SqliteModProfileStore.DatabaseFileName + "-journal");
        File.Delete(journal);
        var target = Path.Combine(_temporary.Path, "outside.txt");
        File.WriteAllText(target, "outside the profiles folder");
        var created = hardLink ? FileSystemLinks.TryCreateHardLink(journal, target) : FileSystemLinks.TryCreateFileLink(journal, target);
        Assert.True(created, "The link could not be created here.");

        Assert.Equal(ProfileStoreState.Refused, store.Load(Game).State);
        Assert.Equal(ProfileWriteOutcome.StoreUnavailable, store.Create(Game, "Other", []).Outcome);
        Assert.False(store.ResetUnreadable());

        Assert.Equal("outside the profiles folder", File.ReadAllText(target));
    }

    [Fact]
    public void AHardLinkedDatabaseIsRefused()
    {
        var store = NewStore();
        store.Create(Game, "Run", []);
        var second = Path.Combine(_temporary.Path, "second-name.db");
        Assert.True(FileSystemLinks.TryCreateHardLink(second, Path.Combine(Folder, SqliteModProfileStore.DatabaseFileName)));

        Assert.Equal(ProfileStoreState.Refused, store.Load(Game).State);
    }

    [Theory]
    [InlineData("CREATE TRIGGER sneaky AFTER INSERT ON profiles BEGIN DELETE FROM profile_entries; END;")]
    [InlineData("CREATE VIEW everything AS SELECT * FROM profiles;")]
    [InlineData("CREATE INDEX extra ON profiles (name);")]
    [InlineData("CREATE TABLE extra (x INTEGER);")]
    public void AnyObjectBeyondTheExpectedSchemaMakesTheFileUnreadable(string sql)
    {
        var store = NewStore();
        store.Create(Game, "Run", [Entry("a")]);
        Execute(sql);

        Assert.Equal(ProfileStoreState.Unreadable, store.Load(Game).State);
        Assert.Equal(ProfileWriteOutcome.StoreUnavailable, store.Create(Game, "Other", []).Outcome);
    }

    [Fact]
    public void ANewerFileInWalModeIsLeftByteForByteAndNoSidecarOrJournalIsCreated()
    {
        Directory.CreateDirectory(Folder);
        var database = Path.Combine(Folder, SqliteModProfileStore.DatabaseFileName);
        using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = WAL; CREATE TABLE future (x INTEGER); PRAGMA user_version = 7;";
            command.ExecuteNonQuery();
        }

        var bytes = File.ReadAllBytes(database);
        var files = Directory.GetFiles(Folder).Order().ToList();
        var store = NewStore();

        Assert.Equal(ProfileStoreState.NewerVersion, store.Load(Game).State);
        Assert.Equal(ProfileWriteOutcome.StoreUnavailable, store.Create(Game, "Run", []).Outcome);
        Assert.False(store.ResetUnreadable());

        Assert.Equal(bytes, File.ReadAllBytes(database));
        Assert.Equal(files, Directory.GetFiles(Folder).Order().ToList());
    }

    [Fact]
    public void ClosingAnUnfinishedSwitchIsRefusedWhileASwitchHoldsTheLock()
    {
        var store = NewStore();
        var record = NewRecord();
        store.BeginSwitch(record);
        store.UpdateSwitch(record.Id, ProfileSwitchState.Failed, 1, "Conflict");
        var other = NewStore();

        using (other.TryAcquireSwitchLock(Game))
        {
            Assert.False(store.CloseOpenSwitches(Game, ProfileSwitchState.Kept));
            Assert.NotNull(store.Load(Game).OpenSwitch);
        }

        Assert.True(store.CloseOpenSwitches(Game, ProfileSwitchState.Kept));
        Assert.Null(store.Load(Game).OpenSwitch);
    }

    [Fact]
    public void OnlyARunningRecordAdvances()
    {
        var store = NewStore();
        var record = NewRecord();
        store.BeginSwitch(record);
        store.UpdateSwitch(record.Id, ProfileSwitchState.Stopped, 1, "Stopped");

        Assert.Throws<InvalidOperationException>(() => store.UpdateSwitch(record.Id, ProfileSwitchState.Running, 2, "Succeeded"));
        var open = store.Load(Game).OpenSwitch!;
        Assert.Equal((ProfileSwitchState.Stopped, 1), (open.State, open.StepsDone));

        // A record superseded by another window's switch is not advanced either.
        var next = NewRecord();
        store.BeginSwitch(next);
        Assert.Throws<InvalidOperationException>(() => store.UpdateSwitch(record.Id, ProfileSwitchState.Failed, 1, "Conflict"));
        store.UpdateSwitch(next.Id, ProfileSwitchState.Cancelled, 0, "Cancelled");
        Assert.Null(store.Load(Game).OpenSwitch);
    }

    [Fact]
    public void TheProbeNeitherCreatesNorTakesTheLockAndFailsClosedOnAFolderInItsPlace()
    {
        var store = NewStore();
        Assert.False(store.IsSwitchRunningElsewhere(Game));
        Assert.False(Directory.Exists(Path.Combine(Folder, SqliteModProfileStore.LockDirectoryName)));

        using (var held = store.TryAcquireSwitchLock(Game))
        {
            // Two probes of another window never see each other; the lock is still free for the holder.
            var other = NewStore();
            Assert.True(other.IsSwitchRunningElsewhere(Game));
            Assert.True(other.IsSwitchRunningElsewhere(Game));
        }

        var probing = NewStore();
        Assert.False(probing.IsSwitchRunningElsewhere(Game));
        using (var lockFile = probing.TryAcquireSwitchLock(Game))
        {
            Assert.NotNull(lockFile);
        }

        var lockPath = Assert.Single(Directory.GetFiles(Path.Combine(Folder, SqliteModProfileStore.LockDirectoryName)));
        File.Delete(lockPath);
        Directory.CreateDirectory(lockPath);
        Assert.True(NewStore().IsSwitchRunningElsewhere(Game));
        Assert.Throws<UnauthorizedAccessException>(() => NewStore().TryAcquireSwitchLock(Game));
    }

    private static ProfileSwitchRecord? Record(SqliteModProfileStore store)
    {
        try
        {
            store.BeginSwitch(NewRecord());
            return store.Load(Game).OpenSwitch;
        }
        catch (Exception exception) when (exception is ProfileStoreUnreadableException or Launcher.Core.Installations.InstallationFileSystemException)
        {
            return null;
        }
    }

    private static ProfileSwitchRecord NewRecord() => new(
        ProfileRules.NewId(),
        Game,
        ProfileRules.NewId(),
        "Run",
        ProfileSwitchState.Running,
        3,
        0,
        null,
        [Entry("a")],
        [Entry("b"), Entry("c")],
        new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));

    /// <summary>
    /// A damaged file beside a planted journal that carries the SQLite journal magic but cannot be
    /// replayed: the header verdict is deferred, SQLite cannot repair the file, and the result is
    /// "refused". The file is never renamed aside while such a journal is present, and SQLite
    /// leaves both files exactly as they were.
    /// </summary>
    [Fact]
    public void ADamagedFileWithAnInvalidJournalCarryingTheMagicIsRefusedAndNeverReset()
    {
        Assert.True(NewStore().Create(Game, "Run", [Entry("a")]).Succeeded);
        SqliteConnection.ClearAllPools();
        var database = Path.Combine(Folder, SqliteModProfileStore.DatabaseFileName);
        var bytes = File.ReadAllBytes(database);
        Array.Clear(bytes, 0, 16);
        File.WriteAllBytes(database, bytes);
        var journal = new byte[128];
        new byte[] { 0xD9, 0xD5, 0x05, 0xF9, 0x20, 0xA1, 0x63, 0xD7 }.CopyTo(journal, 0);
        for (var index = 8; index < journal.Length; index++)
        {
            journal[index] = (byte)(index * 37);
        }

        File.WriteAllBytes(database + "-journal", journal);

        var store = NewStore();
        Assert.Equal(ProfileStoreState.Refused, store.Load(Game).State);
        Assert.False(store.ResetUnreadable());
        Assert.Equal(ProfileStoreState.Refused, NewStore().Load(Game).State);
        SqliteConnection.ClearAllPools();
        Assert.Equal(bytes, File.ReadAllBytes(database));
        Assert.Equal(journal, File.ReadAllBytes(database + "-journal"));
        Assert.Empty(Directory.EnumerateFiles(Folder, SqliteModProfileStore.DamagedFilePrefix + "*"));

        // Without the journal the same file is damaged content, which may be reset.
        File.Delete(database + "-journal");
        Assert.Equal(ProfileStoreState.Unreadable, NewStore().Load(Game).State);
    }

    [Fact]
    public void AJournalModeOtherThanTruncateIsRefusedNeverTreatedAsDamagedContent()
    {
        SqliteModProfileStore.RequireTruncateJournal("truncate");
        SqliteModProfileStore.RequireTruncateJournal("TRUNCATE");
        foreach (var mode in new string?[] { "delete", "wal", "memory", "off", null })
        {
            var exception = Assert.Throws<ProfileStoreUnreadableException>(() => SqliteModProfileStore.RequireTruncateJournal(mode));
            Assert.Equal(ProfileStoreState.Refused, SqliteModProfileStore.Classify(exception));
        }
    }

    private static ProfileEntry Entry(string modId, string version = "1.0.0") =>
        new(modId, version, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(modId + version))));

    private SqliteModProfileStore NewStore() => new(Folder, NullLogger<SqliteModProfileStore>.Instance);

    private void Execute(string sql, bool tolerant = false)
    {
        using var connection = new SqliteConnection($"Data Source={Path.Combine(Folder, SqliteModProfileStore.DatabaseFileName)};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = TRUNCATE; " + sql;
        try
        {
            command.ExecuteNonQuery();
        }
        catch (SqliteException) when (tolerant)
        {
        }
    }

    private object? Scalar(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={Path.Combine(Folder, SqliteModProfileStore.DatabaseFileName)};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static bool Contains(byte[] haystack, string needle) =>
        !string.IsNullOrEmpty(needle)
        && (IndexOf(haystack, Encoding.UTF8.GetBytes(needle)) >= 0 || IndexOf(haystack, Encoding.Unicode.GetBytes(needle)) >= 0);

    private static int IndexOf(byte[] haystack, byte[] needle) => haystack.AsSpan().IndexOf(needle);
}
