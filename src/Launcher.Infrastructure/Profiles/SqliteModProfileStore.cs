using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Launcher.Core.Catalog;
using Launcher.Core.Installations;
using Launcher.Core.Profiles;
using Launcher.Infrastructure.Installations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Profiles;

/// <summary>
/// The profiles file of ADR 0011 (decision D1): <c>profiles.db</c> with a <c>locks</c> folder
/// beside it, separate from the ownership store and from the launcher database, so that a damaged
/// or newer file disables only profiles. Every row is checked when read; nothing here grants an
/// installation. Every write is one fully synchronous SQLite transaction. Logs carry types and
/// counts, never a profile name or a path.
/// </summary>
public sealed partial class SqliteModProfileStore : IModProfileStore
{
    public const string DatabaseFileName = "profiles.db";
    public const string LockDirectoryName = "locks";
    public const string DamagedFilePrefix = "profiles.db.damaged-";
    /// <summary>
    /// Version 2 (ADR 0013, phase 3) adds <c>profile_switches.format</c>: 1 for a record of the
    /// step-by-step switch, 2 for a record of the one-transaction switch (owner decision O6).
    /// Version 3 (owner decision D5) adds the table <c>mod_names</c>: the display names of the
    /// mods of a game's profiles and switch records, so they can be shown without a catalog.
    /// </summary>
    private const int CurrentSchemaVersion = 3;
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);
    private const string TimeFormat = "yyyy-MM-ddTHH:mm:ssZ";

    /// <summary>The first eight bytes of a SQLite rollback journal header.</summary>
    private static ReadOnlySpan<byte> JournalMagic => [0xD9, 0xD5, 0x05, 0xF9, 0x20, 0xA1, 0x63, 0xD7];

    private readonly string _directory;
    private readonly ILogger<SqliteModProfileStore> _logger;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ConcurrentDictionary<string, byte> _heldLocks = new(StringComparer.Ordinal);
    private readonly Lock _sync = new();

    public SqliteModProfileStore(string directory, ILogger<SqliteModProfileStore> logger, Func<DateTimeOffset>? clock = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(logger);
        if (!Path.IsPathFullyQualified(directory))
        {
            throw new ArgumentException("The profiles directory must be a fully qualified path.", nameof(directory));
        }

        _directory = Path.GetFullPath(directory);
        _logger = logger;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public string DatabasePath => Path.Combine(_directory, DatabaseFileName);

    public ProfileStoreSnapshot Load(string gameId)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        try
        {
            lock (_sync)
            {
                using var session = Open();
                return Read(session.Connection, gameId);
            }
        }
        catch (Exception exception) when (exception is ProfileStoreNewerException || IsStoreFailure(exception))
        {
            var state = Classify(exception);
            _logger.LogWarning(
                "Reading the profiles file failed with {ExceptionType} ({State})",
                exception.GetType().FullName,
                state);
            return state switch
            {
                ProfileStoreState.NewerVersion => ProfileStoreSnapshot.Newer,
                ProfileStoreState.InUse => ProfileStoreSnapshot.Busy,
                ProfileStoreState.Refused => ProfileStoreSnapshot.RefusedLocation,
                _ => ProfileStoreSnapshot.Unreadable
            };
        }
    }

    public ProfileWriteResult Create(string gameId, string name, IReadOnlyList<ProfileEntry> entries)
    {
        if (!StableId.IsValid(gameId))
        {
            return new ProfileWriteResult(ProfileWriteOutcome.InvalidEntries);
        }

        var nameError = ProfileRules.ValidateName(name, out var normalized);
        if (nameError != ProfileNameError.None)
        {
            return new ProfileWriteResult(ProfileWriteOutcome.InvalidName, NameError: nameError);
        }

        if (!ProfileRules.AreValidEntries(entries))
        {
            return new ProfileWriteResult(ProfileWriteOutcome.InvalidEntries);
        }

        return Write(connection =>
        {
            using var transaction = connection.BeginTransaction();
            var count = Convert.ToInt32(
                Scalar(connection, transaction, "SELECT COUNT(*) FROM profiles WHERE game_id = $game;", ("$game", gameId)),
                CultureInfo.InvariantCulture);
            if (count >= ProfileRules.MaxProfilesPerGame)
            {
                return new ProfileWriteResult(ProfileWriteOutcome.LimitReached);
            }

            if (NameTaken(connection, transaction, gameId, normalized, exceptId: null))
            {
                return new ProfileWriteResult(ProfileWriteOutcome.NameTaken);
            }

            var now = Now();
            var profile = new ModProfile(ProfileRules.NewId(), gameId, normalized, ProfileRules.Sorted(entries), 1, now, now);
            Execute(
                connection,
                transaction,
                "INSERT INTO profiles (id, game_id, name, name_key, revision, created_utc, updated_utc) VALUES ($id, $game, $name, $key, 1, $now, $now);",
                ("$id", profile.Id),
                ("$game", gameId),
                ("$name", normalized),
                ("$key", ProfileRules.NameKey(normalized)),
                ("$now", Format(now)));
            InsertEntries(connection, transaction, profile.Id, profile.Entries);
            transaction.Commit();
            return new ProfileWriteResult(ProfileWriteOutcome.Saved, profile);
        });
    }

    public ProfileWriteResult Rename(string profileId, long expectedRevision, string name)
    {
        var nameError = ProfileRules.ValidateName(name, out var normalized);
        if (nameError != ProfileNameError.None)
        {
            return new ProfileWriteResult(ProfileWriteOutcome.InvalidName, NameError: nameError);
        }

        return Change(profileId, expectedRevision, (connection, transaction, gameId) =>
        {
            if (NameTaken(connection, transaction, gameId, normalized, exceptId: profileId))
            {
                return ProfileWriteOutcome.NameTaken;
            }

            Execute(
                connection,
                transaction,
                "UPDATE profiles SET name = $name, name_key = $key, revision = revision + 1, updated_utc = $now WHERE id = $id;",
                ("$name", normalized),
                ("$key", ProfileRules.NameKey(normalized)),
                ("$now", Format(Now())),
                ("$id", profileId));
            return ProfileWriteOutcome.Saved;
        });
    }

    public ProfileWriteResult ReplaceEntries(string profileId, long expectedRevision, IReadOnlyList<ProfileEntry> entries)
    {
        if (!ProfileRules.AreValidEntries(entries))
        {
            return new ProfileWriteResult(ProfileWriteOutcome.InvalidEntries);
        }

        return Change(profileId, expectedRevision, (connection, transaction, _) =>
        {
            Execute(connection, transaction, "DELETE FROM profile_entries WHERE profile_id = $id;", ("$id", profileId));
            InsertEntries(connection, transaction, profileId, ProfileRules.Sorted(entries));
            Execute(
                connection,
                transaction,
                "UPDATE profiles SET revision = revision + 1, updated_utc = $now WHERE id = $id;",
                ("$now", Format(Now())),
                ("$id", profileId));
            return ProfileWriteOutcome.Saved;
        });
    }

    public ProfileWriteResult Delete(string profileId, long? expectedRevision)
    {
        if (!ProfileRules.IsValidId(profileId))
        {
            return new ProfileWriteResult(ProfileWriteOutcome.NotFound);
        }

        return Write(connection =>
        {
            using var transaction = connection.BeginTransaction();
            var revision = Scalar(connection, transaction, "SELECT revision FROM profiles WHERE id = $id;", ("$id", profileId));
            if (revision is null)
            {
                return new ProfileWriteResult(ProfileWriteOutcome.NotFound);
            }

            if (expectedRevision is { } expected
                && (revision is not long stored || stored != expected))
            {
                return new ProfileWriteResult(ProfileWriteOutcome.Conflict);
            }

            Execute(connection, transaction, "DELETE FROM profile_entries WHERE profile_id = $id;", ("$id", profileId));
            Execute(connection, transaction, "DELETE FROM profiles WHERE id = $id;", ("$id", profileId));
            transaction.Commit();
            return new ProfileWriteResult(ProfileWriteOutcome.Saved);
        });
    }

    public void BeginSwitch(ProfileSwitchRecord record, IReadOnlyDictionary<string, string>? modNames = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!IsValidRecord(record) || record.State != ProfileSwitchState.Running)
        {
            throw new ArgumentException("The switch record is not valid.", nameof(record));
        }

        lock (_sync)
        {
            using var session = Open();
            var connection = session.Connection;
            using var transaction = connection.BeginTransaction();
            Execute(
                connection,
                transaction,
                "UPDATE profile_switches SET state = 'Superseded', updated_utc = $now WHERE game_id = $game AND state IN ('Running', 'Stopped', 'Failed');",
                ("$now", Format(record.StartedUtc)),
                ("$game", record.GameId));
            Execute(
                connection,
                transaction,
                """
                INSERT INTO profile_switches (id, game_id, profile_id, profile_name, state, steps_total, steps_done, last_outcome, started_utc, updated_utc, format)
                VALUES ($id, $game, $profile, $name, $state, $total, 0, NULL, $started, $started, $format);
                """,
                ("$id", record.Id),
                ("$game", record.GameId),
                ("$profile", record.ProfileId),
                ("$name", record.ProfileName),
                ("$state", record.State.ToString()),
                ("$total", record.StepsTotal),
                ("$started", Format(record.StartedUtc)),
                ("$format", record.IsOneTransaction ? OneTransactionFormat : StepByStepFormat));
            InsertSwitchEntries(connection, transaction, record.Id, "before", record.Before);
            InsertSwitchEntries(connection, transaction, record.Id, "target", record.Target);
            if (modNames is not null)
            {
                // Only the record's own mods are named with it (owner decision D5).
                var ids = record.Before.Concat(record.Target).Select(entry => entry.ModId).ToHashSet(StringComparer.Ordinal);
                KeepModNames(connection, transaction, record.GameId, modNames.Where(pair => ids.Contains(pair.Key)));
            }

            transaction.Commit();
        }
    }

    public void RememberModNames(string gameId, IReadOnlyDictionary<string, string> modNames)
    {
        ArgumentNullException.ThrowIfNull(modNames);
        if (!StableId.IsValid(gameId))
        {
            throw new ArgumentException("The game ID is not valid.", nameof(gameId));
        }

        lock (_sync)
        {
            using var session = Open();
            var connection = session.Connection;
            using var transaction = connection.BeginTransaction();
            KeepModNames(connection, transaction, gameId, modNames);
            transaction.Commit();
        }
    }

    public void UpdateSwitch(string switchId, ProfileSwitchState state, int stepsDone, string? lastOutcome)
    {
        if (!ProfileRules.IsValidId(switchId) || !Enum.IsDefined(state) || stepsDone < 0
            || (lastOutcome is not null && !OutcomeCode().IsMatch(lastOutcome)))
        {
            throw new ArgumentException("The switch update is not valid.");
        }

        lock (_sync)
        {
            using var session = Open();
            var connection = session.Connection;
            using var transaction = connection.BeginTransaction();
            var changed = Execute(
                connection,
                transaction,
                "UPDATE profile_switches SET state = $state, steps_done = $done, last_outcome = $outcome, updated_utc = $now WHERE id = $id AND state = 'Running' AND steps_total >= $done;",
                ("$state", state.ToString()),
                ("$done", stepsDone),
                ("$outcome", lastOutcome),
                ("$now", Format(Now())),
                ("$id", switchId));
            if (changed != 1)
            {
                throw new InvalidOperationException("The switch record was not found or is no longer running.");
            }

            transaction.Commit();
        }
    }

    public bool CloseOpenSwitches(string gameId, ProfileSwitchState state)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        if (state is not (ProfileSwitchState.Kept or ProfileSwitchState.Superseded or ProfileSwitchState.Completed or ProfileSwitchState.Cancelled))
        {
            throw new ArgumentException("Only a closing state can close a switch.", nameof(state));
        }

        // A running switch (in this or another window) holds the lock; its record is not closed under it.
        using var switchLock = TryAcquireSwitchLock(gameId);
        if (switchLock is null)
        {
            return false;
        }

        lock (_sync)
        {
            using var session = Open();
            var connection = session.Connection;
            using var transaction = connection.BeginTransaction();
            Execute(
                connection,
                transaction,
                "UPDATE profile_switches SET state = $state, updated_utc = $now WHERE game_id = $game AND state IN ('Running', 'Stopped', 'Failed');",
                ("$state", state.ToString()),
                ("$now", Format(Now())),
                ("$game", gameId));
            transaction.Commit();
        }

        return true;
    }

    public IDisposable? TryAcquireSwitchLock(string gameId)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        if (!_heldLocks.TryAdd(gameId, 0))
        {
            return null;
        }

        try
        {
            var stream = OpenLockFile(gameId);
            if (stream is null)
            {
                _heldLocks.TryRemove(gameId, out _);
                return null;
            }

            return new SwitchLock(this, gameId, stream);
        }
        catch
        {
            _heldLocks.TryRemove(gameId, out _);
            throw;
        }
    }

    /// <summary>
    /// Probes the game's lock file without taking it: it is opened for reading, shared with other
    /// probes, and closed at once. A switch holds the file unshared, so the probe fails with a
    /// sharing violation while a switch runs. A missing file means no switch ever ran. Anything
    /// else that prevents the check (a folder at the lock path, a link, access denied) counts as
    /// running: it fails closed and blocks only this game's actions.
    /// </summary>
    public bool IsSwitchRunningElsewhere(string gameId)
    {
        ArgumentException.ThrowIfNullOrEmpty(gameId);
        if (_heldLocks.ContainsKey(gameId))
        {
            return false;
        }

        try
        {
            var path = LockPath(gameId, create: false);
            if (path is null)
            {
                return false;
            }

            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.None);
            return false;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
#pragma warning disable CA1031 // A lock that cannot be checked is treated as held (fail closed).
        catch (Exception)
#pragma warning restore CA1031
        {
            return true;
        }
    }

    public bool ResetUnreadable()
    {
        lock (_sync)
        {
            ProfileStoreState state;
            try
            {
                using (Open())
                {
                    return false;
                }
            }
            catch (Exception exception) when (exception is ProfileStoreNewerException || IsStoreFailure(exception))
            {
                state = Classify(exception);
            }

            // Only damaged content is renamed aside; a link, a sidecar, a file in use or a newer
            // file is left exactly as it is.
            if (state != ProfileStoreState.Unreadable)
            {
                _logger.LogWarning("Starting with empty profiles was refused ({State})", state);
                return false;
            }

            try
            {
                var stamp = _clock().UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
                var aside = Path.Combine(_directory, DamagedFilePrefix + stamp);
                if (File.Exists(aside))
                {
                    aside += "-" + RandomNumberGenerator.GetHexString(8, lowercase: true);
                }

                var journal = DatabasePath + "-journal";
                if (File.Exists(DatabasePath + "-wal") || File.Exists(DatabasePath + "-shm"))
                {
                    return false;
                }

                RejectLink(_directory);
                RejectLink(DatabasePath);
                File.Move(DatabasePath, aside);
                if (File.Exists(journal))
                {
                    RejectLink(journal);
                    File.Move(journal, aside + "-journal");
                }

                _logger.LogWarning("The damaged profiles file was renamed aside; profiles start empty");
                using (Open())
                {
                    return true;
                }
            }
            catch (Exception exception) when (exception is ProfileStoreNewerException || IsStoreFailure(exception))
            {
                _logger.LogError("Starting with empty profiles failed with {ExceptionType}", exception.GetType().FullName);
                return false;
            }
        }
    }

    private ProfileWriteResult Change(
        string profileId,
        long expectedRevision,
        Func<SqliteConnection, SqliteTransaction, string, ProfileWriteOutcome> change)
    {
        if (!ProfileRules.IsValidId(profileId))
        {
            return new ProfileWriteResult(ProfileWriteOutcome.NotFound);
        }

        return Write(connection =>
        {
            using var transaction = connection.BeginTransaction();
            string gameId;
            using (var command = Command(connection, transaction, "SELECT game_id, revision FROM profiles WHERE id = $id;", ("$id", profileId)))
            using (var reader = command.ExecuteReader())
            {
                if (!reader.Read())
                {
                    return new ProfileWriteResult(ProfileWriteOutcome.NotFound);
                }

                if (reader.GetValue(1) is not long revision || revision != expectedRevision)
                {
                    return new ProfileWriteResult(ProfileWriteOutcome.Conflict);
                }

                gameId = reader.GetValue(0) as string ?? string.Empty;
            }

            var outcome = change(connection, transaction, gameId);
            if (outcome != ProfileWriteOutcome.Saved)
            {
                return new ProfileWriteResult(outcome);
            }

            var snapshot = Read(connection, gameId, transaction);
            transaction.Commit();
            return snapshot.Profiles.FirstOrDefault(profile => profile.Id == profileId) is { } saved
                ? new ProfileWriteResult(ProfileWriteOutcome.Saved, saved)
                : new ProfileWriteResult(ProfileWriteOutcome.Saved);
        });
    }

    private ProfileWriteResult Write(Func<SqliteConnection, ProfileWriteResult> write)
    {
        try
        {
            lock (_sync)
            {
                using var session = Open();
                return write(session.Connection);
            }
        }
        catch (Exception exception) when (exception is ProfileStoreNewerException || IsStoreFailure(exception))
        {
            _logger.LogError("Writing the profiles file failed with {ExceptionType}", exception.GetType().FullName);
            return new ProfileWriteResult(ProfileWriteOutcome.StoreUnavailable);
        }
    }

    private static bool NameTaken(SqliteConnection connection, SqliteTransaction transaction, string gameId, string name, string? exceptId) =>
        Scalar(
            connection,
            transaction,
            "SELECT 1 FROM profiles WHERE game_id = $game AND name_key = $key AND ($except IS NULL OR id <> $except) LIMIT 1;",
            ("$game", gameId),
            ("$key", ProfileRules.NameKey(name)),
            ("$except", exceptId)) is not null;

    private static void InsertEntries(SqliteConnection connection, SqliteTransaction transaction, string profileId, IReadOnlyList<ProfileEntry> entries)
    {
        foreach (var entry in entries)
        {
            Execute(
                connection,
                transaction,
                "INSERT INTO profile_entries (profile_id, mod_id, version, package_sha256) VALUES ($id, $mod, $version, $sha);",
                ("$id", profileId),
                ("$mod", entry.ModId),
                ("$version", entry.Version),
                ("$sha", entry.PackageSha256));
        }
    }

    private static void InsertSwitchEntries(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string switchId,
        string side,
        IReadOnlyList<ProfileEntry> entries)
    {
        foreach (var entry in entries)
        {
            Execute(
                connection,
                transaction,
                "INSERT INTO profile_switch_entries (switch_id, side, mod_id, version, package_sha256) VALUES ($id, $side, $mod, $version, $sha);",
                ("$id", switchId),
                ("$side", side),
                ("$mod", entry.ModId),
                ("$version", entry.Version),
                ("$sha", entry.PackageSha256));
        }
    }

    /// <summary>
    /// Inserts or replaces display names of a game's mods (owner decision D5). A pair whose mod ID
    /// is not a stable ID or whose name fails <see cref="ProfileRules.IsValidModName"/> is skipped;
    /// a new mod is named only while the game has fewer than
    /// <see cref="ProfileRules.MaxModNamesPerGame"/> names.
    /// </summary>
    private static void KeepModNames(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string gameId,
        IEnumerable<KeyValuePair<string, string>> modNames)
    {
        var count = Convert.ToInt32(
            Scalar(connection, transaction, "SELECT COUNT(*) FROM mod_names WHERE game_id = $game;", ("$game", gameId)),
            CultureInfo.InvariantCulture);
        foreach (var (modId, name) in modNames)
        {
            if (!StableId.IsValid(modId) || !ProfileRules.IsValidModName(name))
            {
                continue;
            }

            var replaced = Execute(
                connection,
                transaction,
                "UPDATE mod_names SET display_name = $name WHERE game_id = $game AND mod_id = $mod;",
                ("$name", name),
                ("$game", gameId),
                ("$mod", modId));
            if (replaced == 0 && count < ProfileRules.MaxModNamesPerGame)
            {
                Execute(
                    connection,
                    transaction,
                    "INSERT INTO mod_names (game_id, mod_id, display_name) VALUES ($game, $mod, $name);",
                    ("$game", gameId),
                    ("$mod", modId),
                    ("$name", name));
                count++;
            }
        }
    }

    /// <summary>
    /// The display names kept for the game's mods, each checked when read: a row whose mod ID or
    /// name is not text, or fails the rules, is left out (the ID is shown instead). At most
    /// <see cref="ProfileRules.MaxModNamesPerGame"/> rows are read, and each value is bounded by
    /// the query: a text value is cut to one character more than a valid value may have, so a row
    /// grown outside the launcher never becomes a large string here and still fails its check;
    /// any other type (a blob, a number) is read as NULL, so it is never converted into text.
    /// </summary>
    private Dictionary<string, string> ReadModNames(SqliteConnection connection, SqliteTransaction? transaction, string gameId)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var skipped = 0;
        using (var command = Command(
            connection,
            transaction,
            "SELECT CASE typeof(mod_id) WHEN 'text' THEN substr(mod_id, 1, $idMax) END, "
                + "CASE typeof(display_name) WHEN 'text' THEN substr(display_name, 1, $nameMax) END "
                + "FROM mod_names WHERE game_id = $game ORDER BY mod_id LIMIT $max;",
            ("$game", gameId),
            ("$idMax", StableId.MaxLength + 1),
            ("$nameMax", RepairRecordRules.MaxModNameLength + 1),
            ("$max", ProfileRules.MaxModNamesPerGame)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (reader.GetValue(0) is string modId && StableId.IsValid(modId)
                    && reader.GetValue(1) is string name && ProfileRules.IsValidModName(name))
                {
                    names[modId] = name;
                }
                else
                {
                    skipped++;
                }
            }
        }

        if (skipped > 0)
        {
            _logger.LogWarning("{SkippedCount} mod names of {GameId} failed their checks", skipped, gameId);
        }

        return names;
    }

    private ProfileStoreSnapshot Read(SqliteConnection connection, string gameId, SqliteTransaction? transaction = null)
    {
        var profiles = new List<ModProfile>();
        var damagedIds = new List<string>();
        var unidentified = 0;
        var rows = new List<(object Id, object Name, object Key, object Revision, object Created, object Updated)>();
        using (var command = Command(
            connection,
            transaction,
            "SELECT id, name, name_key, revision, created_utc, updated_utc FROM profiles WHERE game_id = $game ORDER BY created_utc, id;",
            ("$game", gameId)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                rows.Add((reader.GetValue(0), reader.GetValue(1), reader.GetValue(2), reader.GetValue(3), reader.GetValue(4), reader.GetValue(5)));
            }
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var id = row.Id as string;
            var entries = ReadEntries(connection, transaction, "SELECT mod_id, version, package_sha256 FROM profile_entries WHERE profile_id = $id ORDER BY mod_id;", ("$id", id));
            var valid = ProfileRules.IsValidId(id)
                && row.Name is string name
                && ProfileRules.ValidateName(name, out var normalized) == ProfileNameError.None
                && string.Equals(normalized, name, StringComparison.Ordinal)
                && row.Key is string key
                && string.Equals(key, ProfileRules.NameKey(name), StringComparison.Ordinal)
                && names.Add(key)
                && row.Revision is long revision and >= 1
                && TryParseTime(row.Created, out var created)
                && TryParseTime(row.Updated, out var updated)
                && entries is not null
                && ProfileRules.AreValidEntries(entries)
                && profiles.Count < ProfileRules.MaxProfilesPerGame;
            if (valid)
            {
                profiles.Add(new ModProfile(id!, gameId, (string)row.Name, entries!, (long)row.Revision, ParseTime(row.Created), ParseTime(row.Updated)));
            }
            else if (ProfileRules.IsValidId(id))
            {
                damagedIds.Add(id!);
            }
            else
            {
                unidentified++;
            }
        }

        if (damagedIds.Count + unidentified > 0)
        {
            _logger.LogWarning("{DamagedCount} profiles of {GameId} failed their checks", damagedIds.Count + unidentified, gameId);
        }

        var (openSwitch, switchDamaged) = ReadOpenSwitch(connection, transaction, gameId);
        return new ProfileStoreSnapshot(ProfileStoreState.Available, profiles, damagedIds, unidentified, openSwitch, switchDamaged)
        {
            ModNames = ReadModNames(connection, transaction, gameId)
        };
    }

    private static (ProfileSwitchRecord? Record, bool Damaged) ReadOpenSwitch(SqliteConnection connection, SqliteTransaction? transaction, string gameId)
    {
        var rows = new List<object[]>();
        using (var command = Command(
            connection,
            transaction,
            "SELECT id, profile_id, profile_name, state, steps_total, steps_done, last_outcome, started_utc, updated_utc, format FROM profile_switches WHERE game_id = $game AND state IN ('Running', 'Stopped', 'Failed');",
            ("$game", gameId)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var values = new object[10];
                reader.GetValues(values);
                rows.Add(values);
            }
        }

        if (rows.Count == 0)
        {
            return (null, false);
        }

        if (rows.Count > 1)
        {
            return (null, true);
        }

        var row = rows[0];
        var id = row[0] as string;
        var before = ReadEntries(connection, transaction, "SELECT mod_id, version, package_sha256 FROM profile_switch_entries WHERE switch_id = $id AND side = 'before' ORDER BY mod_id;", ("$id", id));
        var target = ReadEntries(connection, transaction, "SELECT mod_id, version, package_sha256 FROM profile_switch_entries WHERE switch_id = $id AND side = 'target' ORDER BY mod_id;", ("$id", id));
        if (!ProfileRules.IsValidId(id)
            || row[1] is not (DBNull or string)
            || (row[1] is string profileId && !ProfileRules.IsValidId(profileId))
            || row[2] is not (DBNull or string)
            || (row[2] is string name && (ProfileRules.ValidateName(name, out var normalized) != ProfileNameError.None || normalized != name))
            || row[3] is not string stateText
            || !Enum.TryParse<ProfileSwitchState>(stateText, ignoreCase: false, out var state)
            || !Enum.IsDefined(state)
            || !string.Equals(state.ToString(), stateText, StringComparison.Ordinal)
            || row[4] is not long total || total is < 0 or > 2 * ProfileRules.MaxEntriesPerProfile
            || row[5] is not long done || done < 0 || done > total
            || row[6] is not (DBNull or string)
            || (row[6] is string outcome && !OutcomeCode().IsMatch(outcome))
            || !TryParseTime(row[7], out var started)
            || !TryParseTime(row[8], out var updated)
            || before is null || !ProfileRules.AreValidEntries(before)
            || target is null || !ProfileRules.AreValidEntries(target)
            || row[9] is not long format || format is not (StepByStepFormat or OneTransactionFormat))
        {
            return (null, true);
        }

        return (new ProfileSwitchRecord(
            id!,
            gameId,
            row[1] as string,
            row[2] as string,
            state,
            (int)total,
            (int)done,
            row[6] as string,
            before,
            target,
            started,
            updated,
            format == OneTransactionFormat), false);
    }

    private static List<ProfileEntry>? ReadEntries(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        (string Name, object? Value) parameter)
    {
        var entries = new List<ProfileEntry>();
        using var command = Command(connection, transaction, sql, parameter);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetValue(0) is not string modId || reader.GetValue(1) is not string version || reader.GetValue(2) is not string sha)
            {
                return null;
            }

            entries.Add(new ProfileEntry(modId, version, sha));
            if (entries.Count > ProfileRules.MaxEntriesPerProfile)
            {
                return null;
            }
        }

        return entries;
    }

    private static bool IsValidRecord(ProfileSwitchRecord record) =>
        ProfileRules.IsValidId(record.Id)
        && StableId.IsValid(record.GameId)
        && (record.ProfileId is null || ProfileRules.IsValidId(record.ProfileId))
        && (record.ProfileName is null
            || (ProfileRules.ValidateName(record.ProfileName, out var normalized) == ProfileNameError.None && normalized == record.ProfileName))
        && record.StepsTotal is >= 0 and <= 2 * ProfileRules.MaxEntriesPerProfile
        && record.StepsDone == 0
        && ProfileRules.AreValidEntries(record.Before)
        && ProfileRules.AreValidEntries(record.Target);

    /// <summary>
    /// Opens the database after the folder checks, in this order: the folder is opened as a held
    /// root (no link or junction, local fixed NTFS); no WAL or SHM sidecar; the database file is
    /// held as a guard file (one link, no reparse point) for the connection's lifetime; its header
    /// is read without SQLite, so a file of a newer version is left untouched (no journal is
    /// created, no pragma runs); then the journal is held the same way, and SQLite opens in
    /// exclusive locking mode for its first read (a hot journal is rolled back in place, under the
    /// guards), then with <c>trusted_schema</c> off, a truncate journal, full synchronisation, an integrity check and
    /// an exact comparison of the schema with the expected one.
    /// A header that looks damaged or newer while an existing journal (held first, through its
    /// guard) carries the SQLite journal magic may be a page torn by a killed writer that the
    /// rollback restores: the verdict is then deferred until after the rollback, and any failure on
    /// that path is refused rather than reported as damaged content.
    /// </summary>
    private Session Open()
    {
        Directory.CreateDirectory(_directory);
        RejectLink(_directory);
        var root = new WindowsInstallationFileSystem().OpenRoot(_directory);
        ISecureFile? database = null;
        ISecureFile? journal = null;
        SqliteConnection? connection = null;
        try
        {
            if (root.Inspect(DatabaseFileName + "-wal") is not null || root.Inspect(DatabaseFileName + "-shm") is not null)
            {
                throw new ProfileStoreUnreadableException("The profiles file has an unexpected sidecar.", ProfileStoreState.Refused);
            }

            database = root.OpenOrCreateGuardFile(DatabaseFileName);

            // An existing journal is held before the header is judged, so that a hot journal is
            // read through the guard; a missing journal is not created before the header passed.
            try
            {
                journal = root.OpenGuardFile(DatabaseFileName + "-journal");
            }
            catch (InstallationFileSystemException exception) when (exception.Kind == FileSystemErrorKind.NotFound)
            {
                journal = null;
            }

            var header = ReadHeader();
            var journalHadMagic = journal is not null && HasHotJournalMagic(journal);
            var deferred = header != HeaderVerdict.Usable && journalHadMagic;
            if (!deferred)
            {
                ThrowFor(header);
            }

            journal ??= root.OpenOrCreateGuardFile(DatabaseFileName + "-journal");
            try
            {
                connection = OpenConnection();
                if (journalHadMagic && !HasHotJournalMagic(journal))
                {
                    // OpenConnection's first read found the journal hot and SQLite rolled it back.
                    _logger.LogInformation("The profiles file was rolled back from a hot journal left by an interrupted write (header deferred: {Deferred})", deferred);
                }

                if (deferred)
                {
                    // OpenConnection has read the database, so the rollback has run.
                    ThrowFor(ReadHeader());
                }
            }
            catch (Exception exception) when (deferred && exception is not ProfileStoreNewerException
                && exception is not ProfileStoreUnreadableException { State: ProfileStoreState.Refused }
                && Classify(exception) != ProfileStoreState.InUse)
            {
                throw new ProfileStoreUnreadableException(
                    "The profiles file could not be recovered from its rollback journal.",
                    ProfileStoreState.Refused);
            }

            if (!string.Equals(Scalar(connection, null, "PRAGMA quick_check;") as string, "ok", StringComparison.Ordinal))
            {
                throw new ProfileStoreUnreadableException("The profiles file failed its integrity check.");
            }

            InitializeSchema(connection);
            return new Session(root, database, journal, connection);
        }
        catch
        {
            connection?.Dispose();
            journal?.Dispose();
            database?.Dispose();
            root.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens SQLite on the guarded file: exclusive locking first, so a hot journal left by a killed
    /// process is rolled back and finished in place instead of being deleted (the held journal
    /// guard denies delete sharing); then the pragmas; then normal locking again, which the next
    /// read releases. See the ownership store and ADR 0006 (amendment 2026-12-05).
    /// </summary>
    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                DefaultTimeout = 5,
                Pooling = false
            }.ToString());
        connection.Open();
        try
        {
            // Must be the first statement: any other statement may read the database first.
            if (!string.Equals(Scalar(connection, null, "PRAGMA locking_mode = EXCLUSIVE;") as string, "exclusive", StringComparison.OrdinalIgnoreCase))
            {
                throw new ProfileStoreUnreadableException("The profiles file could not recover its journal in place.", ProfileStoreState.Refused);
            }

            // The first read, still in exclusive mode: a hot journal is rolled back here, never later.
            Scalar(connection, null, "PRAGMA schema_version;");
            Execute(connection, null, "PRAGMA trusted_schema = OFF; PRAGMA foreign_keys = ON; PRAGMA synchronous = FULL;");
            RequireTruncateJournal(Scalar(connection, null, "PRAGMA journal_mode = TRUNCATE;") as string);

            // Back to normal locking; the next read (the integrity check) releases the lock.
            if (!string.Equals(Scalar(connection, null, "PRAGMA locking_mode = NORMAL;") as string, "normal", StringComparison.OrdinalIgnoreCase))
            {
                throw new ProfileStoreUnreadableException("The profiles file could not leave exclusive locking.", ProfileStoreState.Refused);
            }

            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The truncate journal is what keeps the held journal guard compatible with SQLite. Any other
    /// answer is a refusal of the location or environment, not damaged content that could be reset.
    /// </summary>
    internal static void RequireTruncateJournal(string? journalMode)
    {
        if (!string.Equals(journalMode, "truncate", StringComparison.OrdinalIgnoreCase))
        {
            throw new ProfileStoreUnreadableException("The profiles file could not use a truncate journal.", ProfileStoreState.Refused);
        }
    }

    private enum HeaderVerdict
    {
        Usable,
        NotDatabase,
        Newer
    }

    /// <summary>
    /// Reads the SQLite header directly: an empty file is a new database; anything that is not a
    /// SQLite 3 header is damaged; a <c>user_version</c> above this version is a newer file.
    /// </summary>
    private HeaderVerdict ReadHeader()
    {
        using var stream = new FileStream(DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
        if (stream.Length == 0)
        {
            return HeaderVerdict.Usable;
        }

        var header = new byte[100];
        if (stream.Length < header.Length
            || stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length
            || !header.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8))
        {
            return HeaderVerdict.NotDatabase;
        }

        return System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(60, 4)) > CurrentSchemaVersion
            ? HeaderVerdict.Newer
            : HeaderVerdict.Usable;
    }

    private static void ThrowFor(HeaderVerdict verdict)
    {
        switch (verdict)
        {
            case HeaderVerdict.NotDatabase:
                throw new ProfileStoreUnreadableException("The profiles file is not a database.");
            case HeaderVerdict.Newer:
                throw new ProfileStoreNewerException();
        }
    }

    /// <summary>True when the held journal starts with the SQLite rollback-journal magic, read through its guard.</summary>
    private static bool HasHotJournalMagic(ISecureFile journal)
    {
        Span<byte> magic = stackalloc byte[8];
        var read = 0;
        while (read < magic.Length)
        {
            var count = journal.Read(magic[read..], read);
            if (count <= 0)
            {
                return false;
            }

            read += count;
        }

        return magic.SequenceEqual(JournalMagic);
    }

    /// <summary>The value of <c>profile_switches.format</c> for a record of the step-by-step switch (ADR 0011).</summary>
    private const long StepByStepFormat = 1;

    /// <summary>The value of <c>profile_switches.format</c> for a record of the one-transaction switch (ADR 0013, O6).</summary>
    private const long OneTransactionFormat = 2;

    /// <summary>
    /// Version 1 to 2: one added column, so every record written before it reads as a record of
    /// the step-by-step switch. Applied in one SQLite write transaction (BEGIN IMMEDIATE) after
    /// the version and layout were read again under it, so a failure leaves version 1 and a file
    /// another process migrated first is not altered again.
    /// </summary>
    internal const string MigrationToVersion2Sql = """
        ALTER TABLE profile_switches ADD COLUMN format INTEGER NOT NULL DEFAULT 1;
        PRAGMA user_version = 2;
        """;

    /// <summary>
    /// Version 2 to 3 (owner decision D5): one added table with the display names of a game's
    /// mods. Nothing existing changes. Applied like the step to version 2: in one SQLite write
    /// transaction (BEGIN IMMEDIATE) after the version and layout were read again under it.
    /// </summary>
    internal const string MigrationToVersion3Sql = """
        CREATE TABLE mod_names (
            game_id TEXT NOT NULL,
            mod_id TEXT NOT NULL,
            display_name TEXT NOT NULL,
            PRIMARY KEY (game_id, mod_id)
        );
        PRAGMA user_version = 3;
        """;

    /// <summary>The layout of version 1; internal for the migration tests.</summary>
    internal const string SchemaSql = """
        CREATE TABLE profiles (
            id TEXT PRIMARY KEY,
            game_id TEXT NOT NULL,
            name TEXT NOT NULL,
            name_key TEXT NOT NULL,
            revision INTEGER NOT NULL,
            created_utc TEXT NOT NULL,
            updated_utc TEXT NOT NULL,
            UNIQUE (game_id, name_key)
        );
        CREATE TABLE profile_entries (
            profile_id TEXT NOT NULL REFERENCES profiles (id),
            mod_id TEXT NOT NULL,
            version TEXT NOT NULL,
            package_sha256 TEXT NOT NULL,
            PRIMARY KEY (profile_id, mod_id)
        );
        CREATE TABLE profile_switches (
            id TEXT PRIMARY KEY,
            game_id TEXT NOT NULL,
            profile_id TEXT NULL,
            profile_name TEXT NULL,
            state TEXT NOT NULL,
            steps_total INTEGER NOT NULL,
            steps_done INTEGER NOT NULL,
            last_outcome TEXT NULL,
            started_utc TEXT NOT NULL,
            updated_utc TEXT NOT NULL
        );
        CREATE UNIQUE INDEX one_open_switch_per_game ON profile_switches (game_id)
            WHERE state IN ('Running', 'Stopped', 'Failed');
        CREATE TABLE profile_switch_entries (
            switch_id TEXT NOT NULL REFERENCES profile_switches (id),
            side TEXT NOT NULL CHECK (side IN ('before', 'target')),
            mod_id TEXT NOT NULL,
            version TEXT NOT NULL,
            package_sha256 TEXT NOT NULL,
            PRIMARY KEY (switch_id, side, mod_id)
        );
        """;

    /// <summary>The exact <c>sqlite_master</c> rows (type, name, table and SQL) the schema produces, from an in-memory database.</summary>
    private static readonly Lazy<IReadOnlyList<string>> ExpectedSchema = new(() =>
    {
        using var memory = new SqliteConnection("Data Source=:memory:;Pooling=False");
        memory.Open();
        Execute(memory, null, SchemaSql);
        return SchemaOf(memory);
    });

    /// <summary>The same for version 2: version 1 with the migration applied, exactly as a migrated file has it.</summary>
    private static readonly Lazy<IReadOnlyList<string>> ExpectedSchemaVersion2 = new(() =>
    {
        using var memory = new SqliteConnection("Data Source=:memory:;Pooling=False");
        memory.Open();
        Execute(memory, null, SchemaSql);
        Execute(memory, null, MigrationToVersion2Sql);
        return SchemaOf(memory);
    });

    /// <summary>The same for version 3: version 1 with both migrations applied.</summary>
    private static readonly Lazy<IReadOnlyList<string>> ExpectedSchemaVersion3 = new(() =>
    {
        using var memory = new SqliteConnection("Data Source=:memory:;Pooling=False");
        memory.Open();
        Execute(memory, null, SchemaSql);
        Execute(memory, null, MigrationToVersion2Sql);
        Execute(memory, null, MigrationToVersion3Sql);
        return SchemaOf(memory);
    });

    private static List<string> SchemaOf(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        var rows = new List<string>();
        using var command = Command(connection, transaction,"SELECT type, name, tbl_name, sql FROM sqlite_master ORDER BY type, name;");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(string.Join(
                "\u001f",
                Enumerable.Range(0, 4).Select(index => reader.IsDBNull(index) ? "<null>" : reader.GetValue(index) as string ?? "<other>")));
        }

        return rows;
    }

    /// <summary>
    /// Called after the version and layout were read without a write lock and before a creation
    /// or migration takes one; internal for the test of two stores racing on one file.
    /// </summary>
    internal Action? BeforeSchemaWriteLock { get; init; }

    private void InitializeSchema(SqliteConnection connection)
    {
        // A current file is only read: no write lock for the usual open.
        if (ReadKnownSchemaVersion(connection, null) == CurrentSchemaVersion)
        {
            return;
        }

        BeforeSchemaWriteLock?.Invoke();

        // A new, version 1 or version 2 file: take the write lock first (BEGIN IMMEDIATE), then
        // read the version and layout again under it. Another launcher process may have created
        // or migrated the same file since the read above; it is then used as it now is, never
        // created or altered a second time.
        using var transaction = connection.BeginTransaction(deferred: false);
        switch (ReadKnownSchemaVersion(connection, transaction))
        {
            case 0:
                Execute(connection, transaction, SchemaSql + "\nPRAGMA user_version = 1;\n" + MigrationToVersion2Sql + MigrationToVersion3Sql);
                break;
            case 1:
                // A file of an earlier Cryostation: every record in it is a step-by-step switch.
                Execute(connection, transaction, MigrationToVersion2Sql + MigrationToVersion3Sql);
                break;
            case 2:
                // No mod names are known yet: the IDs are shown until a profile or switch keeps them.
                Execute(connection, transaction, MigrationToVersion3Sql);
                break;
        }

        transaction.Commit();
    }

    /// <summary>
    /// The file's <c>user_version</c> after checking that its objects are exactly the layout of
    /// that version (no trigger, view, extra index or changed definition): 0 only for an empty
    /// file. A newer version and any other layout throw.
    /// </summary>
    private static int ReadKnownSchemaVersion(SqliteConnection connection, SqliteTransaction? transaction)
    {
        var version = Convert.ToInt32(Scalar(connection, transaction, "PRAGMA user_version;"), CultureInfo.InvariantCulture);
        if (version > CurrentSchemaVersion)
        {
            throw new ProfileStoreNewerException();
        }

        if (version == 0)
        {
            if (Convert.ToInt32(Scalar(connection, transaction, "SELECT COUNT(*) FROM sqlite_master;"), CultureInfo.InvariantCulture) != 0)
            {
                throw new ProfileStoreUnreadableException("The profiles file holds unexpected objects.");
            }

            return 0;
        }

        var expected = version switch
        {
            1 => ExpectedSchema.Value,
            2 => ExpectedSchemaVersion2.Value,
            _ => ExpectedSchemaVersion3.Value
        };
        if (version is not (1 or 2 or 3) || !SchemaOf(connection, transaction).SequenceEqual(expected, StringComparer.Ordinal))
        {
            throw new ProfileStoreUnreadableException("The profiles file has an unexpected layout.");
        }

        return version;
    }

    /// <summary>A connection together with the guard files it was opened under; both end together.</summary>
    private sealed class Session(ISecureRootDirectory root, ISecureFile database, ISecureFile journal, SqliteConnection connection) : IDisposable
    {
        public SqliteConnection Connection => connection;

        public void Dispose()
        {
            connection.Dispose();
            journal.Dispose();
            database.Dispose();
            root.Dispose();
        }
    }

    private FileStream? OpenLockFile(string gameId)
    {
        var path = LockPath(gameId, create: true)!;
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
        }
        catch (IOException exception) when (exception.HResult is SharingViolation or LockViolation)
        {
            return null;
        }
    }

    /// <summary>The lock file of a game: a hash of the game ID, never the ID or a path. Null when the folder does not exist and is not created.</summary>
    private string? LockPath(string gameId, bool create)
    {
        var directory = Path.Combine(_directory, LockDirectoryName);
        if (create)
        {
            Directory.CreateDirectory(_directory);
            RejectLink(_directory);
            Directory.CreateDirectory(directory);
        }
        else if (!Directory.Exists(directory))
        {
            return null;
        }

        RejectLink(_directory);
        RejectLink(directory);
        var path = Path.Combine(directory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(gameId))) + ".lock");
        if (File.Exists(path) || Directory.Exists(path))
        {
            RejectLink(path);
        }

        return path;
    }

    private static void RejectLink(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new ProfileStoreUnreadableException("A profiles location is a link or junction.", ProfileStoreState.Refused);
        }
    }

    private static bool IsStoreFailure(Exception exception) =>
        exception is ProfileStoreUnreadableException or SqliteException or IOException or UnauthorizedAccessException
            or InvalidCastException or FormatException or OverflowException or InvalidOperationException;

    /// <summary>
    /// Damaged content (resettable), a file in use (try again) or a location that is refused
    /// (left alone). A failure that cannot be told apart is refused, never reset.
    /// </summary>
    internal static ProfileStoreState Classify(Exception exception) => exception switch
    {
        ProfileStoreNewerException => ProfileStoreState.NewerVersion,
        ProfileStoreUnreadableException unreadable => unreadable.State,
        SqliteException { SqliteErrorCode: 11 or 26 } => ProfileStoreState.Unreadable,
        SqliteException { SqliteErrorCode: 5 or 6 } => ProfileStoreState.InUse,
        InstallationFileSystemException { Kind: FileSystemErrorKind.InUse } => ProfileStoreState.InUse,
        InstallationFileSystemException => ProfileStoreState.Refused,
        IOException io when io.HResult is SharingViolation or LockViolation => ProfileStoreState.InUse,
        _ => ProfileStoreState.Refused
    };

    private DateTimeOffset Now()
    {
        var now = _clock().ToUniversalTime();
        return new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
    }

    private static string Format(DateTimeOffset time) => time.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

    private static bool TryParseTime(object value, out DateTimeOffset time)
    {
        time = default;
        return value is string text
            && DateTimeOffset.TryParseExact(text, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time);
    }

    private static DateTimeOffset ParseTime(object value) =>
        TryParseTime(value, out var time) ? time : throw new FormatException("A profile time is not valid.");

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private static int Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        var value = command.ExecuteScalar();
        return value is DBNull ? null : value;
    }

    [GeneratedRegex("^[A-Za-z]{1,40}$", RegexOptions.CultureInvariant)]
    private static partial Regex OutcomeCode();

    private sealed class SwitchLock(SqliteModProfileStore owner, string gameId, FileStream stream) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            stream.Dispose();
            owner._heldLocks.TryRemove(gameId, out _);
        }
    }
}

/// <summary>The profiles file cannot be used: it is damaged, has an unexpected layout, or a location is a link.</summary>
public sealed class ProfileStoreUnreadableException(string message, ProfileStoreState state = ProfileStoreState.Unreadable) : Exception(message)
{
    /// <summary>Unreadable (damaged content) or Refused (the location); see <see cref="SqliteModProfileStore.Classify"/>.</summary>
    public ProfileStoreState State { get; } = state;
}

/// <summary>The profiles file was written by a newer version.</summary>
public sealed class ProfileStoreNewerException() : Exception("The profiles file was written by a newer version.");
