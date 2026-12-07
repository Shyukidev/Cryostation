using System.Globalization;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;
using Microsoft.Data.Sqlite;

namespace Launcher.Infrastructure.Tests.Installations;

/// <summary>
/// Schema v4 and the format-2 batch journal of ADR 0013: creation, the one ownership commit and
/// its refusals, the format-1 commit paths refusing a batch row, and the additive migration.
/// </summary>
public sealed class SqliteInstallationStoreBatchTests : IDisposable
{
    private const string Target = "0000000000000001:0000000000000000000000000000000a";
    private const string ShaA = "000000000000000000000000000000000000000000000000000000000000000a";
    private const string ShaB = "000000000000000000000000000000000000000000000000000000000000000b";
    private const string ShaC = "000000000000000000000000000000000000000000000000000000000000000c";

    private readonly TemporaryDirectory temporary = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        temporary.Dispose();
    }

    private static InstallationOperation Operation(int sequence, string path, string modId, InstallationOperationKind kind = InstallationOperationKind.PlaceFile) =>
        new(sequence, kind, path, $"s{sequence}.stage", null, ShaA, 1, InstallationOperationStatus.Pending, ModId: modId);

    private static BatchTransactionMod Remove(string modId, string version = "1.0.0", string sha = ShaA) =>
        new(modId, ModBatchEntryRole.Remove, version, sha, null, null, false);

    private static BatchTransactionMod Install(string modId, string version = "1.0.0", string sha = ShaB) =>
        new(modId, ModBatchEntryRole.Install, null, null, version, sha, false);

    private static BatchTransactionMod Change(string modId, string from, string fromSha, string to, string toSha) =>
        new(modId, ModBatchEntryRole.Change, from, fromSha, to, toSha, false);

    private static BatchTransactionMod Repair(string modId, string version = "1.0.0", string sha = ShaA) =>
        new(modId, ModBatchEntryRole.Repair, version, sha, version, sha, true);

    private static void CommitInstall(SqliteInstallationStore store, string modId, string version, string sha, params string[] paths)
    {
        var id = store.CreateTransaction(Target, modId, InstallationTransactionKind.Install, null, version, []);
        store.SetTransactionState(id, InstallationTransactionState.Applying);
        store.Commit(id, new InstallationCommit(
            new InstalledMod(modId, version, sha),
            paths.Select(path => new OwnedFile(path, modId, ShaA, 1, "obj-" + path)).ToArray(),
            []));
        store.SetTransactionState(id, InstallationTransactionState.Completed);
    }

    private static long Applying(SqliteInstallationStore store, IReadOnlyList<BatchTransactionMod> mods, IReadOnlyList<InstallationOperation>? operations = null)
    {
        var id = store.CreateBatchTransaction(Target, mods, operations ?? []);
        store.SetTransactionState(id, InstallationTransactionState.Applying);
        return id;
    }

    private static BatchModCommit Installed(string modId, string version, string sha, params string[] paths) =>
        new(modId, new InstalledMod(modId, version, sha), paths.Select(path => new OwnedFile(path, modId, ShaA, 1, "new-" + path)).ToList());

    private static BatchModCommit Removed(string modId) => new(modId, null, []);

    [Fact]
    public void ABatchRoundTripsAsFormat2WithItsModsAndOperationOwners()
    {
        using var store = new SqliteInstallationStore(temporary.Path);
        CommitInstall(store, "alpha", "1.0.0", ShaA, "Alpha/A.dll");
        var mods = new[] { Remove("alpha"), Install("zeta") };

        var id = store.CreateBatchTransaction(
            Target,
            mods,
            [
                new InstallationOperation(1, InstallationOperationKind.BackupFile, "Alpha/A.dll", "b1.bak", "obj-Alpha/A.dll", ShaA, 1, InstallationOperationStatus.Pending, ModId: "alpha"),
                Operation(2, "Zeta/Z.dll", "zeta")
            ]);

        var row = Assert.Single(store.LoadUnfinishedTransactions(Target));
        Assert.Equal(id, row.Id);
        Assert.Equal(InstallationTransaction.BatchFormat, row.Format);
        Assert.Equal(InstallationTransactionKind.Batch, row.Kind);
        Assert.Equal(IInstallationStore.BatchTransactionOwnerId, row.ModId);
        Assert.Equal(InstallationTransactionState.Preparing, row.State);
        Assert.Null(row.FromVersion);
        Assert.Null(row.ToVersion);
        Assert.Equal(mods.OrderBy(mod => mod.ModId, StringComparer.Ordinal), row.BatchMods);
        Assert.Equal(["alpha", "zeta"], row.Operations.Select(operation => operation.ModId));
    }

    [Fact]
    public void ASingleModRowStaysFormat1WithoutOperationOwners()
    {
        using var store = new SqliteInstallationStore(temporary.Path);
        store.CreateTransaction(Target, "alpha", InstallationTransactionKind.Install, null, "1.0.0",
            [new InstallationOperation(1, InstallationOperationKind.PlaceFile, "Alpha/A.dll", "s1.stage", null, ShaA, 1, InstallationOperationStatus.Pending)]);

        var row = Assert.Single(store.LoadUnfinishedTransactions(Target));
        Assert.Equal(InstallationTransaction.SingleFormat, row.Format);
        Assert.Empty(row.BatchMods);
        Assert.Null(Assert.Single(row.Operations).ModId);
    }

    public static TheoryData<string> InvalidBatches => new()
    {
        "empty", "duplicate", "repair-and-remove", "remove-with-release", "repair-without-release", "repair-changes-release",
        "invalid-id", "loader-id", "install-with-from", "remove-without-from", "remove-with-to", "bad-sha", "bad-version",
        "operation-without-mod", "operation-of-unlisted-mod", "duplicate-sequence",
        // L4: only directory creations, unretained backups and placements, each for a role that has it.
        "restore-operation", "retained-backup", "source-transaction", "source-workspace", "placement-for-remove",
        "directory-for-remove", "backup-for-install", "empty-path"
    };

    [Theory]
    [MemberData(nameof(InvalidBatches))]
    public void AnInvalidBatchIsNeverJournaled(string kind)
    {
        using var store = new SqliteInstallationStore(temporary.Path);
        IReadOnlyList<BatchTransactionMod> mods = kind switch
        {
            "empty" => [],
            "duplicate" => [Install("alpha"), Remove("alpha")],
            "repair-and-remove" => [Repair("alpha"), Remove("beta")],
            "remove-with-release" => [Remove("alpha") with { ReleaseAbsent = true }],
            "repair-without-release" => [Repair("alpha") with { ReleaseAbsent = false }],
            "repair-changes-release" => [Repair("alpha") with { ToVersion = "2.0.0" }],
            "invalid-id" => [Install("Alpha")],
            "loader-id" => [Install(IBepInExLoaderStore.TransactionOwnerId)],
            "install-with-from" => [Install("alpha") with { FromVersion = "1.0.0", FromPackageSha256 = ShaA }],
            "remove-without-from" => [Remove("alpha") with { FromVersion = null }],
            "remove-with-to" => [Remove("alpha") with { ToVersion = "1.0.0", ToPackageSha256 = ShaA }],
            "bad-sha" => [Install("alpha", sha: ShaA.ToUpperInvariant().Replace("A", "G", StringComparison.Ordinal))],
            "bad-version" => [Install("alpha", version: "one")],
            "retained-backup" or "placement-for-remove" or "directory-for-remove" => [Remove("alpha")],
            _ => [Install("alpha")]
        };
        IReadOnlyList<InstallationOperation> operations = kind switch
        {
            "operation-without-mod" => [Operation(1, "Alpha/A.dll", "alpha") with { ModId = null }],
            "operation-of-unlisted-mod" => [Operation(1, "Beta/B.dll", "beta")],
            "duplicate-sequence" => [Operation(1, "Alpha/A.dll", "alpha"), Operation(1, "Alpha/B.dll", "alpha")],
            "restore-operation" => [Operation(1, "Alpha/A.dll", "alpha", InstallationOperationKind.RestoreOriginalFile)],
            "retained-backup" => [Operation(1, "Alpha/A.dll", "alpha", InstallationOperationKind.BackupFile) with { RetainBackup = true }],
            "source-transaction" => [Operation(1, "Alpha/A.dll", "alpha") with { SourceTransactionId = 1 }],
            "source-workspace" => [Operation(1, "Alpha/A.dll", "alpha") with { SourceWorkspaceName = "b1.bak" }],
            "placement-for-remove" => [Operation(1, "Alpha/A.dll", "alpha")],
            "directory-for-remove" => [Operation(1, "Alpha", "alpha", InstallationOperationKind.CreateDirectory)],
            "backup-for-install" => [Operation(1, "Alpha/A.dll", "alpha", InstallationOperationKind.BackupFile)],
            "empty-path" => [Operation(1, string.Empty, "alpha")],
            _ => []
        };

        Assert.Throws<InvalidOperationException>(() => store.CreateBatchTransaction(Target, mods, operations));
        Assert.Empty(store.LoadUnfinishedTransactions(Target));
    }

    [Fact]
    public void ASingleModTransactionCannotBeCreatedAsOrLikeABatch()
    {
        using var store = new SqliteInstallationStore(temporary.Path);

        Assert.Throws<InvalidOperationException>(() =>
            store.CreateTransaction(Target, "alpha", InstallationTransactionKind.Batch, null, "1.0.0", []));
        Assert.Throws<InvalidOperationException>(() =>
            store.CreateTransaction(Target, IInstallationStore.BatchTransactionOwnerId, InstallationTransactionKind.Install, null, "1.0.0", []));
        Assert.Throws<InvalidOperationException>(() =>
            store.CreateTransaction(Target, "alpha", InstallationTransactionKind.Install, null, "1.0.0", [Operation(1, "Alpha/A.dll", "alpha")]));
        Assert.Empty(store.LoadUnfinishedTransactions(Target));
    }

    [Fact]
    public void OneCommitMovesAFreedPathToAnotherModAndChangesEveryJournaledModOnly()
    {
        using var store = new SqliteInstallationStore(temporary.Path);
        CommitInstall(store, "alpha", "1.0.0", ShaA, "Shared/Plugin.dll");
        CommitInstall(store, "beta", "1.0.0", ShaA, "Beta/B.dll", "Beta/readme.txt");
        CommitInstall(store, "kept", "1.0.0", ShaA, "Kept/K.dll");
        var loader = store.CreateTransaction(Target, IBepInExLoaderStore.TransactionOwnerId, InstallationTransactionKind.Install, null, "5.4.21", []);
        store.SetTransactionState(loader, InstallationTransactionState.Applying);
        store.CommitLoader(loader, new BepInExLoaderInstallation("5.4.21", ShaC, [new BepInExLoaderOwnedFile("BepInEx/core/BepInEx.dll", ShaC, 4, "loader-object")]));
        var id = Applying(store, [Remove("alpha"), Change("beta", "1.0.0", ShaA, "2.0.0", ShaB), Install("zeta")]);

        store.CommitBatch(id, new BatchCommit(
            [Removed("alpha"), Installed("beta", "2.0.0", ShaB, "Beta/B.dll"), Installed("zeta", "1.0.0", ShaB, "shared/PLUGIN.dll")],
            [new CreatedDirectory("Zeta", "dir-1")]));

        var state = store.LoadTarget(Target);
        Assert.Equal(
            [new InstalledMod("beta", "2.0.0", ShaB), new InstalledMod("kept", "1.0.0", ShaA), new InstalledMod("zeta", "1.0.0", ShaB)],
            state.Mods);
        Assert.Equal(
            ["Beta/B.dll beta", "Kept/K.dll kept", "shared/PLUGIN.dll zeta"],
            state.Files.Select(file => $"{file.Path} {file.ModId}").Order(StringComparer.Ordinal));
        Assert.Equal(new CreatedDirectory("Zeta", "dir-1"), Assert.Single(state.Directories));
        Assert.Equal(InstallationTransactionState.Committed, store.LoadUnfinishedTransactions(Target).Single(row => row.Id == id).State);
        Assert.Equal("5.4.21", store.LoadLoaderInstallation(Target)!.Version);
        Assert.Equal("loader-object", Assert.Single(store.LoadLoaderInstallation(Target)!.Files).ObjectId);
    }

    public static TheoryData<string> RefusedCommits => new()
    {
        "unlisted-mod", "missing-mod", "mod-twice", "remove-records-a-mod", "remove-keeps-files", "install-records-nothing",
        "wrong-version", "wrong-hash", "file-of-another-mod", "records-changed", "install-already-recorded", "not-applying", "single-row",
        "unlisted-mod-with-patcher-rows", "patcher-row-of-another-mod"
    };

    [Theory]
    [MemberData(nameof(RefusedCommits))]
    public void ABatchCommitThatIsNotExactlyTheJournaledChangeIsRefusedAndChangesNothing(string kind)
    {
        using var store = new SqliteInstallationStore(temporary.Path);
        CommitInstall(store, "alpha", "1.0.0", ShaA, "Alpha/A.dll");
        CommitInstall(store, "beta", "1.0.0", ShaA, "Beta/B.dll");
        var mods = new[] { Remove("alpha"), Change("beta", "1.0.0", ShaA, "2.0.0", ShaB), Install("zeta") };
        var id = kind == "single-row"
            ? store.CreateTransaction(Target, "zeta", InstallationTransactionKind.Install, null, "1.0.0", [])
            : store.CreateBatchTransaction(Target, mods, []);
        if (kind != "not-applying")
        {
            store.SetTransactionState(id, InstallationTransactionState.Applying);
        }

        if (kind == "records-changed")
        {
            CommitInstall(store, "beta", "1.5.0", ShaC, "Beta/B.dll");
        }
        else if (kind == "install-already-recorded")
        {
            CommitInstall(store, "zeta", "1.0.0", ShaB, "Zeta/Z.dll");
        }

        var before = store.LoadTarget(Target);
        List<BatchModCommit> commit = [Removed("alpha"), Installed("beta", "2.0.0", ShaB, "Beta/B.dll"), Installed("zeta", "1.0.0", ShaB, "Zeta/Z.dll")];
        switch (kind)
        {
            case "unlisted-mod":
                commit.Add(Removed("other"));
                break;
            case "missing-mod":
                commit.RemoveAt(0);
                break;
            case "mod-twice":
                commit.Add(Removed("alpha"));
                break;
            case "remove-records-a-mod":
                commit[0] = Installed("alpha", "1.0.0", ShaA, "Alpha/A.dll");
                break;
            case "remove-keeps-files":
                commit[0] = new BatchModCommit("alpha", null, [new OwnedFile("Alpha/A.dll", "alpha", ShaA, 1, "obj")]);
                break;
            case "install-records-nothing":
                commit[2] = Removed("zeta");
                break;
            case "wrong-version":
                commit[1] = Installed("beta", "2.0.1", ShaB, "Beta/B.dll");
                break;
            case "wrong-hash":
                commit[1] = Installed("beta", "2.0.0", ShaC, "Beta/B.dll");
                break;
            case "file-of-another-mod":
                commit[2] = new BatchModCommit("zeta", new InstalledMod("zeta", "1.0.0", ShaB), [new OwnedFile("Zeta/Z.dll", "beta", ShaA, 1, "obj")]);
                break;
            case "unlisted-mod-with-patcher-rows":
                // ADR 0015: a patcher row is still a row of its mod; a mod the journal does not list is refused.
                commit.Add(new BatchModCommit(
                    "other",
                    new InstalledMod("other", "1.0.0", ShaA),
                    [new OwnedFile("patchers/other/P.dll", "other", ShaA, 1, "obj", InstallationPathBase.BepInEx)]));
                break;
            case "patcher-row-of-another-mod":
                commit[2] = new BatchModCommit(
                    "zeta",
                    new InstalledMod("zeta", "1.0.0", ShaB),
                    [new OwnedFile("patchers/beta/P.dll", "beta", ShaA, 1, "obj", InstallationPathBase.BepInEx)]);
                break;
        }

        Assert.Throws<InvalidOperationException>(() => store.CommitBatch(id, new BatchCommit(commit, [new CreatedDirectory("Zeta", "dir")])));

        var after = store.LoadTarget(Target);
        Assert.Equal(before.Mods, after.Mods);
        Assert.Equal(before.Files, after.Files);
        Assert.Empty(after.Directories);
        Assert.NotEqual(InstallationTransactionState.Committed, store.LoadUnfinishedTransactions(Target).Single(row => row.Id == id).State);
    }

    [Fact]
    public void ABatchRowCannotBeCommittedThroughTheSingleModOrLoaderCommit()
    {
        using var store = new SqliteInstallationStore(temporary.Path);
        CommitInstall(store, "alpha", "1.0.0", ShaA, "Alpha/A.dll");
        var id = Applying(store, [Remove("alpha")]);

        Assert.Throws<InvalidOperationException>(() => store.Commit(id, new InstallationCommit(null, [], [])));
        Assert.Throws<InvalidOperationException>(() => store.CommitLoader(id, null));

        Assert.Equal("alpha", Assert.Single(store.LoadTarget(Target).Mods).ModId);
        Assert.Equal(InstallationTransactionState.Applying, Assert.Single(store.LoadUnfinishedTransactions(Target)).State);
    }

    [Fact]
    public void ARepairWithEveryOperationKindItHasIsJournaled()
    {
        using var store = new SqliteInstallationStore(temporary.Path);
        IReadOnlyList<InstallationOperation> operations =
        [
            Operation(1, "Alpha", "alpha", InstallationOperationKind.CreateDirectory),
            Operation(2, "Alpha/A.dll", "alpha", InstallationOperationKind.BackupFile),
            Operation(3, "Alpha/A.dll", "alpha")
        ];

        store.CreateBatchTransaction(Target, [Repair("alpha")], operations);

        Assert.Equal(operations, Assert.Single(store.LoadUnfinishedTransactions(Target)).Operations);
    }

    public static TheoryData<string> UnreadableValues => new()
    {
        "UPDATE transactions SET kind = '3' WHERE id = {0};",
        "UPDATE transactions SET kind = 'Install,Uninstall' WHERE id = {0};",
        "UPDATE transactions SET kind = 'Bogus' WHERE id = {0};",
        "UPDATE transactions SET kind = 'batch' WHERE id = {0};",
        "UPDATE transactions SET state = 'Bogus' WHERE id = {0};",
        "UPDATE transactions SET format = 'x' WHERE id = {0};",
        "UPDATE transactions SET format = 7 WHERE id = {0};",
        "UPDATE transaction_mods SET role = 'Uninstall' WHERE transaction_id = {0};",
        "UPDATE transaction_mods SET role = '1' WHERE transaction_id = {0};",
        "UPDATE transaction_mods SET release_absent = 'yes' WHERE transaction_id = {0};",
        "UPDATE transaction_operations SET kind = 'Place' WHERE transaction_id = {0};",
        "UPDATE transaction_operations SET status = 'Bogus' WHERE transaction_id = {0};",
        "UPDATE transaction_operations SET sequence = 'one' WHERE transaction_id = {0};",
        "UPDATE transaction_operations SET size_bytes = 'big' WHERE transaction_id = {0};",
        "UPDATE transaction_operations SET retain_backup = 2 WHERE transaction_id = {0};",
        "UPDATE transaction_operations SET object_id = x'00' WHERE transaction_id = {0};",
        // A BLOB holding the same characters as the text is still not text.
        "UPDATE transactions SET mod_id = CAST(mod_id AS BLOB) WHERE id = {0};",
        "UPDATE transaction_mods SET mod_id = CAST(mod_id AS BLOB) WHERE transaction_id = {0};",
        "UPDATE transaction_operations SET mod_id = CAST(mod_id AS BLOB) WHERE transaction_id = {0};",
        // A sequence that does not fit the operation's 32-bit sequence is never truncated.
        "UPDATE transaction_operations SET sequence = 2147483648 WHERE transaction_id = {0};",
        "UPDATE transaction_operations SET sequence = 4294967297 WHERE transaction_id = {0};"
    };

    public static TheoryData<string, string> MalformedCommitRows => new()
    {
        { "mod", "target_id" }, { "mod", "mod_id" }, { "mod", "state" },
        { "loader", "target_id" }, { "loader", "mod_id" }, { "loader", "state" },
        { "batch", "target_id" }, { "batch", "mod_id" }, { "batch", "state" }, { "batch", "kind" }
    };

    /// <summary>
    /// Security follow-up (a): Commit, CommitLoader and CommitBatch read the row's target, owner,
    /// kind and state by their storage class. A BLOB there is refused as a malformed row with an
    /// InvalidOperationException, never another exception type, and nothing is committed.
    /// </summary>
    [Theory]
    [MemberData(nameof(MalformedCommitRows))]
    public void EveryCommitRefusesARowWhoseOwnerTargetOrStateIsNotTextAndCommitsNothing(string commit, string column)
    {
        long id;
        using (var store = new SqliteInstallationStore(temporary.Path))
        {
            id = commit switch
            {
                "mod" => store.CreateTransaction(Target, "alpha", InstallationTransactionKind.Install, null, "1.0.0", []),
                "loader" => store.CreateTransaction(Target, IBepInExLoaderStore.TransactionOwnerId, InstallationTransactionKind.Install, null, "5.4.21", []),
                _ => store.CreateBatchTransaction(Target, [Install("zeta")], [Operation(1, "Zeta/Z.dll", "zeta")])
            };
            store.SetTransactionState(id, InstallationTransactionState.Applying);
        }

        Execute(string.Create(CultureInfo.InvariantCulture, $"UPDATE transactions SET {column} = CAST({column} AS BLOB) WHERE id = {id};"));
        Assert.Equal("blob", Text(string.Create(CultureInfo.InvariantCulture, $"SELECT typeof({column}) FROM transactions WHERE id = {id};")));

        using var reopened = new SqliteInstallationStore(temporary.Path);
        Action attempt = commit switch
        {
            "mod" => () => reopened.Commit(id, new InstallationCommit(new InstalledMod("alpha", "1.0.0", ShaA), [new OwnedFile("Alpha/A.dll", "alpha", ShaA, 1, "obj")], [])),
            "loader" => () => reopened.CommitLoader(id, new BepInExLoaderInstallation("5.4.21", ShaC, [new BepInExLoaderOwnedFile("BepInEx/core/BepInEx.dll", ShaC, 4, "loader-object")])),
            _ => () => reopened.CommitBatch(id, new BatchCommit([Installed("zeta", "1.0.0", ShaB, "Zeta/Z.dll")], []))
        };

        var refusal = Assert.Throws<InvalidOperationException>(attempt);
        Assert.Contains("malformed", refusal.Message, StringComparison.Ordinal);
        Assert.Empty(reopened.LoadTarget(Target).Mods);
        Assert.Empty(reopened.LoadTarget(Target).Files);
        Assert.Null(reopened.LoadLoaderInstallation(Target));
        Assert.Equal("Applying", Text(string.Create(CultureInfo.InvariantCulture, $"SELECT CAST(state AS TEXT) FROM transactions WHERE id = {id};")));
    }

    /// <summary>L1: a row whose stored values do not parse exactly is returned marked malformed, never thrown.</summary>
    [Theory]
    [MemberData(nameof(UnreadableValues))]
    public void AnUnreadableJournalRowLoadsAsMalformedInsteadOfThrowing(string damage)
    {
        long id;
        using (var store = new SqliteInstallationStore(temporary.Path))
        {
            id = Applying(store, [Install("zeta")], [Operation(1, "Zeta/Z.dll", "zeta")]);
        }

        Execute(string.Format(CultureInfo.InvariantCulture, damage, id));

        using var reopened = new SqliteInstallationStore(temporary.Path);
        var row = Assert.Single(reopened.LoadUnfinishedTransactions(Target));
        Assert.Equal(id, row.Id);
        Assert.Equal(InstallationTransaction.MalformedFormat, row.Format);
        Assert.Throws<InvalidOperationException>(() => reopened.CommitBatch(id, new BatchCommit([Installed("zeta", "1.0.0", ShaB, "Zeta/Z.dll")], [])));
        Assert.Empty(reopened.LoadTarget(Target).Mods);
    }

    /// <summary>The same reads accept every value the store writes.</summary>
    [Fact]
    public void EveryWrittenValueLoadsWithItsFormat()
    {
        using var store = new SqliteInstallationStore(temporary.Path);
        var batch = Applying(store, [Install("zeta")], [Operation(1, "Zeta/Z.dll", "zeta")]);
        var single = store.CreateTransaction(Target, "alpha", InstallationTransactionKind.Update, "1.0.0", "2.0.0",
        [
            new InstallationOperation(1, InstallationOperationKind.BackupFile, "Alpha/A.dll", "b1.bak", "obj", ShaA, 1, InstallationOperationStatus.Done, true, 3, "b9.bak")
        ]);

        var rows = store.LoadUnfinishedTransactions(Target);

        Assert.Equal(InstallationTransaction.BatchFormat, rows.Single(row => row.Id == batch).Format);
        var singleRow = rows.Single(row => row.Id == single);
        Assert.Equal(InstallationTransaction.SingleFormat, singleRow.Format);
        Assert.Equal((true, 3L, "b9.bak"), (singleRow.Operations[0].RetainBackup, singleRow.Operations[0].SourceTransactionId, singleRow.Operations[0].SourceWorkspaceName));
    }

    /// <summary>I4: a mod transaction names a stable mod ID; the loader's rows commit only through CommitLoader.</summary>
    [Fact]
    public void AModTransactionNamesAStableModIdAndTheLoaderRowCommitsOnlyAsTheLoader()
    {
        using var store = new SqliteInstallationStore(temporary.Path);

        Assert.Throws<InvalidOperationException>(() => store.CreateTransaction(Target, "Alpha", InstallationTransactionKind.Install, null, "1.0.0", []));
        Assert.Throws<InvalidOperationException>(() => store.CreateTransaction(Target, "alpha/../beta", InstallationTransactionKind.Install, null, "1.0.0", []));
        Assert.Throws<InvalidOperationException>(() => store.CreateTransaction(Target, "@cryostation:other", InstallationTransactionKind.Install, null, "1.0.0", []));
        Assert.Empty(store.LoadUnfinishedTransactions(Target));

        var loader = store.CreateTransaction(Target, IBepInExLoaderStore.TransactionOwnerId, InstallationTransactionKind.Install, null, "5.4.21", []);
        store.SetTransactionState(loader, InstallationTransactionState.Applying);
        Assert.Throws<InvalidOperationException>(() => store.Commit(loader, new InstallationCommit(null, [], [])));
        Assert.Throws<InvalidOperationException>(() => store.Commit(loader, new InstallationCommit(
            new InstalledMod(IBepInExLoaderStore.TransactionOwnerId, "5.4.21", ShaC), [], [])));
        Assert.Empty(store.LoadTarget(Target).Mods);
        Assert.Equal(InstallationTransactionState.Applying, Assert.Single(store.LoadUnfinishedTransactions(Target)).State);

        store.CommitLoader(loader, new BepInExLoaderInstallation("5.4.21", ShaC, [new BepInExLoaderOwnedFile("BepInEx/core/BepInEx.dll", ShaC, 4, "loader-object")]));
        Assert.Equal("5.4.21", store.LoadLoaderInstallation(Target)!.Version);
    }

    [Fact]
    public void SchemaV3MigratesAdditivelyAndAnUnfinishedRowStaysFormat1Untouched()
    {
        long id;
        InstallationTransaction written;
        using (var store = new SqliteInstallationStore(temporary.Path))
        {
            CommitInstall(store, "alpha", "1.0.0", ShaA, "Alpha/A.dll");
            id = store.CreateTransaction(Target, "alpha", InstallationTransactionKind.Update, "1.0.0", "2.0.0",
            [
                new InstallationOperation(1, InstallationOperationKind.BackupFile, "Alpha/A.dll", "b1.bak", "obj-Alpha/A.dll", ShaA, 1, InstallationOperationStatus.Pending),
                new InstallationOperation(2, InstallationOperationKind.PlaceFile, "Alpha/A.dll", "s2.stage", "staged", ShaB, 1, InstallationOperationStatus.Pending)
            ]);
            store.SetTransactionState(id, InstallationTransactionState.Applying);
            store.SetOperation(id, 1, InstallationOperationStatus.Done, null);
            store.SetOperation(id, 2, InstallationOperationStatus.Started, null);
            written = Assert.Single(store.LoadUnfinishedTransactions(Target));
        }

        RebuildAsVersion3();
        Assert.Equal(3L, Scalar("PRAGMA user_version;"));

        using var migrated = new SqliteInstallationStore(temporary.Path);
        Assert.Equal(6L, Scalar("PRAGMA user_version;"));
        var row = Assert.Single(migrated.LoadUnfinishedTransactions(Target));
        Assert.Equal(
            (written.Id, written.ModId, written.Kind, written.FromVersion, written.ToVersion, written.State),
            (row.Id, row.ModId, row.Kind, row.FromVersion, row.ToVersion, row.State));
        Assert.Equal(written.Operations, row.Operations);
        Assert.Equal(InstallationTransaction.SingleFormat, row.Format);
        Assert.Empty(row.BatchMods);
        Assert.Equal("Alpha/A.dll", Assert.Single(migrated.LoadTarget(Target).Files).Path);
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM transaction_mods;"));
    }

    [Fact]
    public void AFailureInsideTheMigrationLeavesVersion3AndItsRowsUnchanged()
    {
        using (var store = new SqliteInstallationStore(temporary.Path))
        {
            CommitInstall(store, "alpha", "1.0.0", ShaA, "Alpha/A.dll");
            store.CreateTransaction(Target, "alpha", InstallationTransactionKind.Uninstall, "1.0.0", null, []);
        }

        RebuildAsVersion3();
        // A table of that name makes the migration's CREATE TABLE fail after its ALTER TABLE statements.
        Execute("CREATE TABLE transaction_mods (unexpected INTEGER);");
        var database = Path.Combine(temporary.Path, SqliteInstallationStore.DatabaseFileName);

        Assert.Throws<SqliteException>(() => new SqliteInstallationStore(temporary.Path).Dispose());

        Assert.Equal(3L, Scalar("PRAGMA user_version;"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('transactions') WHERE name = 'format';"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('transaction_operations') WHERE name = 'mod_id';"));
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM transactions;"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM owned_files;"));
        Assert.True(File.Exists(database));

        Execute("DROP TABLE transaction_mods;");
        using var migrated = new SqliteInstallationStore(temporary.Path);
        Assert.Equal(6L, Scalar("PRAGMA user_version;"));
        Assert.Equal(InstallationTransaction.SingleFormat, Assert.Single(migrated.LoadUnfinishedTransactions(Target)).Format);
    }

    /// <summary>The v4 layout first (schema v5 of ADR 0015 undone), then the v4 additions of ADR 0013.</summary>
    private void RebuildAsVersion3() => Execute(
        "PRAGMA foreign_keys = OFF; BEGIN; " + SqliteInstallationStoreSchemaV5Tests.RebuildAsVersion4Sql + " COMMIT;" +
        """
        PRAGMA foreign_keys = OFF;
        BEGIN;
        DROP TABLE transaction_mods;
        ALTER TABLE transaction_operations DROP COLUMN mod_id;
        ALTER TABLE transactions DROP COLUMN format;
        PRAGMA user_version = 3;
        COMMIT;
        """);

    private SqliteConnection Open(SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(temporary.Path, SqliteInstallationStore.DatabaseFileName),
            Mode = mode,
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private void Execute(string sql)
    {
        using var connection = Open(SqliteOpenMode.ReadWrite);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private long Scalar(string sql)
    {
        using var connection = Open(SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private string? Text(string sql)
    {
        using var connection = Open(SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() as string;
    }
}
