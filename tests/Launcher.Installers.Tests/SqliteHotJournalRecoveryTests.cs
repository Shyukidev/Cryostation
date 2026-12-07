using System.Security.Cryptography;
using System.Text;
using Launcher.Core.Installations;
using Launcher.Core.Profiles;
using Launcher.Infrastructure.Installations;
using Launcher.Infrastructure.Profiles;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Installers.Tests;

/// <summary>
/// A launcher process killed inside a SQLite write transaction leaves a hot rollback journal
/// (2026-12-05 runtime finding, ADR 0006 amendment). The stores hold the database and its
/// journal as guard handles that deny delete sharing, so the rollback must finish the journal in
/// place instead of deleting it. The hot journal is produced by a real process kill: the crash
/// host holds an uncommitted transaction that has spilled modified pages into the database file
/// (so the committed pages exist only in the journal), and the test terminates it. Copying the
/// files out of a live transaction would also work but would not exercise process death and the
/// operating system releasing the dead process's locks and handles.
/// </summary>
public sealed class SqliteHotJournalRecoveryTests
{
    private static readonly byte[] JournalMagic = [0xD9, 0xD5, 0x05, 0xF9, 0x20, 0xA1, 0x63, 0xD7];

    [Fact]
    public async Task OwnershipStore_RollsBackAHotJournalFromAKilledWriter_AndJournalRecoveryStillHolds()
    {
        using var harness = new InstallerHarness();
        Assert.True(harness.Install(harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1())).Succeeded);
        var installedTree = harness.SnapshotGame();

        // An uninstall killed before commit leaves an unfinished, committed journal entry and a
        // half-changed game; both must survive the hot-journal rollback unchanged.
        await CrashHost.KillAtAsync(CrashHost.Uninstall(harness), "OperationApplied", "BLOCKED OperationApplied");
        var committedState = harness.Store.LoadTarget(harness.TargetId);
        var committedJournal = Describe(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
        Assert.Single(committedJournal);
        Assert.Single(committedState.Mods);
        var interruptedTree = harness.SnapshotGame();

        // No connection in this process may touch the file before the next store opens it.
        harness.Store.Dispose();
        SqliteConnection.ClearAllPools();
        var database = Path.Combine(harness.Workspace, SqliteInstallationStore.DatabaseFileName);
        var committedHash = Hash(database);

        await CrashHost.KillAtAsync(
            CrashHost.HoldSqliteWrite(harness.Workspace, database, "installations"),
            "sqlite-write",
            "BLOCKED sqlite-write");
        AssertHotJournal(database, committedHash);

        using (var store = new SqliteInstallationStore(harness.Workspace))
        {
            var state = store.LoadTarget(harness.TargetId);
            Assert.Equal(committedState.Mods, state.Mods);
            Assert.Equal(committedState.Files, state.Files);
            Assert.Equal(committedState.Directories, state.Directories);
            Assert.Equal(committedJournal, Describe(store.LoadUnfinishedTransactions(harness.TargetId)));
        }

        Assert.Equal(committedHash, Hash(database));
        AssertJournalNotHot(database);
        Assert.Equal(interruptedTree, harness.SnapshotGame());

        // The installation journal's own recovery (TransactionResolver) is unchanged: the
        // interrupted uninstall is rolled back to the exact installed tree and records.
        Assert.Equal(InstallationOutcome.Succeeded, await CrashHost.RunAsync(CrashHost.Recover(harness)));
        Assert.Equal(installedTree, harness.SnapshotGame());
        using (var store = new SqliteInstallationStore(harness.Workspace))
        {
            var state = store.LoadTarget(harness.TargetId);
            Assert.Equal(committedState.Mods, state.Mods);
            Assert.Equal(committedState.Files, state.Files);
            Assert.Equal(committedState.Directories, state.Directories);
            Assert.Empty(store.LoadUnfinishedTransactions(harness.TargetId));
        }

        var transactions = Path.Combine(harness.Workspace, "transactions");
        Assert.True(!Directory.Exists(transactions) || !Directory.EnumerateFileSystemEntries(transactions).Any());
        AssertJournalNotHot(database);
    }

    [Fact]
    public async Task ProfilesFile_RollsBackAHotJournalFromAKilledWriter()
    {
        using var temporary = new TemporaryDirectory();
        var folder = Path.Combine(temporary.Path, "profiles");
        var first = NewProfileStore(folder);
        Assert.True(first.Create("inscryption", "Challenge run", [Entry("a"), Entry("b", "2.0.0")]).Succeeded);
        Assert.True(first.Create("skul", "Vanilla", []).Succeeded);
        var committedInscryption = first.Load("inscryption");
        var committedSkul = first.Load("skul");
        Assert.Equal(ProfileStoreState.Available, committedInscryption.State);
        SqliteConnection.ClearAllPools();
        var database = Path.Combine(folder, SqliteModProfileStore.DatabaseFileName);
        var committedHash = Hash(database);

        await CrashHost.KillAtAsync(CrashHost.HoldSqliteWrite(folder, database, "profiles"), "sqlite-write", "BLOCKED sqlite-write");
        AssertHotJournal(database, committedHash);

        var logger = new RecordingLogger<SqliteModProfileStore>();
        var reopened = new SqliteModProfileStore(folder, logger);
        var inscryption = reopened.Load("inscryption");
        Assert.Equal(ProfileStoreState.Available, inscryption.State);

        // One information line says the file was rolled back; it carries no path. A later open,
        // with nothing to roll back, logs nothing.
        var line = Assert.Single(logger.Lines);
        Assert.Equal("The profiles file was rolled back from a hot journal left by an interrupted write (header deferred: False)", line);
        Assert.DoesNotContain(temporary.Path, line, StringComparison.OrdinalIgnoreCase);
        Assert.Equivalent(committedInscryption, inscryption, strict: true);
        Assert.Equivalent(committedSkul, reopened.Load("skul"), strict: true);
        SqliteConnection.ClearAllPools();
        Assert.Equal(committedHash, Hash(database));
        AssertJournalNotHot(database);
        Assert.Empty(Directory.EnumerateFiles(folder, SqliteModProfileStore.DamagedFilePrefix + "*"));

        // Still writable afterwards.
        Assert.True(reopened.Create("inscryption", "After recovery", []).Succeeded);
        Assert.Single(logger.Lines);
        Assert.Equal(2, NewProfileStore(folder).Load("inscryption").Profiles.Count);
    }

    /// <summary>
    /// Page 1 torn by the killed writer (security review LOW-2): the header read before SQLite opens
    /// looks damaged or newer, but the hot journal holds the committed page 1. The verdict waits for
    /// the rollback, so the committed profiles come back; the file is never offered for reset.
    /// </summary>
    [Theory]
    [InlineData("zero")]
    [InlineData("newer")]
    public async Task ProfilesFile_WithATornHeaderAndAHotJournal_IsRestoredNotReportedDamaged(string tear)
    {
        using var temporary = new TemporaryDirectory();
        var folder = Path.Combine(temporary.Path, "profiles");
        var first = NewProfileStore(folder);
        Assert.True(first.Create("inscryption", "Challenge run", [Entry("a")]).Succeeded);
        var committed = first.Load("inscryption");
        SqliteConnection.ClearAllPools();
        var database = Path.Combine(folder, SqliteModProfileStore.DatabaseFileName);
        var committedHash = Hash(database);

        await CrashHost.KillAtAsync(CrashHost.HoldSqliteWrite(folder, database, "profiles", tear), "sqlite-write", "BLOCKED sqlite-write");
        AssertHotJournal(database, committedHash);

        var reopened = NewProfileStore(folder);
        var loaded = reopened.Load("inscryption");
        Assert.Equal(ProfileStoreState.Available, loaded.State);
        Assert.Equivalent(committed, loaded, strict: true);
        Assert.False(reopened.ResetUnreadable());
        SqliteConnection.ClearAllPools();
        Assert.Equal(committedHash, Hash(database));
        AssertJournalNotHot(database);
        Assert.Empty(Directory.EnumerateFiles(folder, SqliteModProfileStore.DamagedFilePrefix + "*"));
    }

    /// <summary>
    /// A deferred recovery that meets another process's lock reports the file as in use (try
    /// again), not as refused; once the lock is gone the journal is rolled back as usual. The lock
    /// is a raw byte-range lock on SQLite's pending byte, which stops any new reader without
    /// reading the file (a SQLite connection would roll the journal back itself).
    /// </summary>
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task ProfilesFile_DeferredRecoveryBlockedByALock_IsBusyNotRefused()
    {
        const long PendingByte = 0x40000000;
        using var temporary = new TemporaryDirectory();
        var folder = Path.Combine(temporary.Path, "profiles");
        var first = NewProfileStore(folder);
        Assert.True(first.Create("inscryption", "Challenge run", [Entry("a")]).Succeeded);
        var committed = first.Load("inscryption");
        SqliteConnection.ClearAllPools();
        var database = Path.Combine(folder, SqliteModProfileStore.DatabaseFileName);
        var committedHash = Hash(database);

        await CrashHost.KillAtAsync(CrashHost.HoldSqliteWrite(folder, database, "profiles", "zero"), "sqlite-write", "BLOCKED sqlite-write");
        AssertHotJournal(database, committedHash);

        using (var holder = new FileStream(database, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            holder.Lock(PendingByte, 1);
            var busy = NewProfileStore(folder);
            Assert.Equal(ProfileStoreState.InUse, busy.Load("inscryption").State);
            Assert.False(busy.ResetUnreadable());
            holder.Unlock(PendingByte, 1);
        }

        AssertHotJournal(database, committedHash);
        var loaded = NewProfileStore(folder).Load("inscryption");
        Assert.Equal(ProfileStoreState.Available, loaded.State);
        Assert.Equivalent(committed, loaded, strict: true);
        SqliteConnection.ClearAllPools();
        Assert.Equal(committedHash, Hash(database));
        AssertJournalNotHot(database);
    }

    /// <summary>The crash left the committed pages only in a hot journal: the database file changed.</summary>
    private static void AssertHotJournal(string database, string committedHash)
    {
        var journal = database + "-journal";
        Assert.True(File.Exists(journal), "The killed writer left no rollback journal.");
        var header = File.ReadAllBytes(journal).AsSpan(0, JournalMagic.Length).ToArray();
        Assert.Equal(JournalMagic, header);
        Assert.NotEqual(committedHash, Hash(database));
    }

    /// <summary>The journal is gone, empty, or has a zeroed header, so SQLite will not replay it again.</summary>
    private static void AssertJournalNotHot(string database)
    {
        var journal = database + "-journal";
        if (!File.Exists(journal))
        {
            return;
        }

        var bytes = File.ReadAllBytes(journal);
        Assert.True(bytes.Length == 0 || bytes.AsSpan(0, Math.Min(bytes.Length, 28)).IndexOfAnyExcept((byte)0) < 0, "The journal is still hot.");
    }

    private static List<string> Describe(IReadOnlyList<InstallationTransaction> transactions) =>
        transactions.Select(transaction =>
            $"{transaction.Id} {transaction.TargetId} {transaction.ModId} {transaction.Kind} {transaction.FromVersion} {transaction.ToVersion} {transaction.State} "
            + string.Join(" | ", transaction.Operations.Select(operation => operation.ToString()))).ToList();

    private static string Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static SqliteModProfileStore NewProfileStore(string folder) => new(folder, NullLogger<SqliteModProfileStore>.Instance);

    private static ProfileEntry Entry(string modId, string version = "1.0.0") =>
        new(modId, version, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(modId + version))));
}
