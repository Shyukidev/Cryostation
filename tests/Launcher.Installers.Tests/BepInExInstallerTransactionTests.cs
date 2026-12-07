using System.Globalization;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;

namespace Launcher.Installers.Tests;

public enum Scenario
{
    Install,
    Update,
    Uninstall
}

/// <summary>
/// Faults and concurrent changes inside a transaction. Rollback must restore the exact
/// previous tree, including each file's identity, and the database state.
/// </summary>
public sealed class BepInExInstallerTransactionTests
{
    private static readonly InstallationCheckpointKind[] FailurePoints =
    [
        InstallationCheckpointKind.Staged,
        InstallationCheckpointKind.OperationStarted,
        InstallationCheckpointKind.DirectoryMovedBeforeReopen,
        InstallationCheckpointKind.OperationApplied,
        InstallationCheckpointKind.OperationRecorded,
        InstallationCheckpointKind.BeforeCommit
    ];

    internal static void Prepare(InstallerHarness harness, Scenario scenario)
    {
        if (scenario != Scenario.Install)
        {
            Assert.True(harness.Install(harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1())).Succeeded);
        }
    }

    internal static InstallationResult Run(InstallerHarness harness, Scenario scenario, IInstallationCheckpointObserver? observer) =>
        scenario switch
        {
            Scenario.Install => harness.Install(harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1()), observer),
            Scenario.Update => harness.Install(harness.Package("2.0.0", BepInExInstallerLifecycleTests.Version2()), observer),
            _ => harness.Uninstall(observer: observer)
        };

    internal static (SortedDictionary<string, EntrySnapshot> Tree, InstallationTargetState State) Capture(InstallerHarness harness) =>
        (harness.SnapshotGame(), harness.Store.LoadTarget(harness.TargetId));

    internal static void AssertUnchanged(
        InstallerHarness harness,
        (SortedDictionary<string, EntrySnapshot> Tree, InstallationTargetState State) before)
    {
        Assert.Equal(before.Tree, harness.SnapshotGame());
        var state = harness.Store.LoadTarget(harness.TargetId);
        Assert.Equal(before.State.Mods, state.Mods);
        Assert.Equal(before.State.Files, state.Files);
        Assert.Equal(before.State.Directories, state.Directories);
        harness.AssertWorkspaceClean();
    }

    private static IOException Injected() => new("Injected failure.");

    [Theory]
    [InlineData(Scenario.Install)]
    [InlineData(Scenario.Update)]
    [InlineData(Scenario.Uninstall)]
    public void FailureAtEveryJournaledPoint_RestoresTheExactPreviousState(Scenario scenario)
    {
        List<InstallationCheckpoint> points;
        using (var probe = new InstallerHarness())
        {
            Prepare(probe, scenario);
            var recorder = new RecordingObserver();
            Assert.True(Run(probe, scenario, recorder).Succeeded);
            points = recorder.Seen.Where(point => FailurePoints.Contains(point.Kind)).ToList();
        }

        Assert.Equal(
            scenario != Scenario.Uninstall,
            points.Any(point => point.Kind == InstallationCheckpointKind.DirectoryMovedBeforeReopen));
        var operations = points.Where(point => point.OperationKind is not null).Select(point => point.OperationKind!.Value).ToHashSet();
        Assert.Equal(
            scenario switch
            {
                Scenario.Install => [InstallationOperationKind.CreateDirectory, InstallationOperationKind.PlaceFile],
                Scenario.Update => [InstallationOperationKind.CreateDirectory, InstallationOperationKind.BackupFile, InstallationOperationKind.PlaceFile],
                _ => new HashSet<InstallationOperationKind> { InstallationOperationKind.BackupFile }
            },
            operations);

        foreach (var point in points)
        {
            using var harness = new InstallerHarness();
            Prepare(harness, scenario);
            var before = Capture(harness);
            var fault = new CheckpointAction(point.Kind, _ => throw Injected(), point.Sequence);
            try
            {
                var result = Run(harness, scenario, fault);

                Assert.Equal(InstallationOutcome.RolledBack, result.Outcome);
                Assert.Empty(result.Conflicts);
                AssertUnchanged(harness, before);
            }
            catch (Exception exception)
            {
                throw new Xunit.Sdk.XunitException($"[{point.Kind} {point.Sequence}] {exception.Message}");
            }
        }
    }

    [Fact]
    public void UpdateRollback_RestoresReplacedAndRemovedFilesWithTheirOriginalIdentities()
    {
        using var harness = new InstallerHarness();
        Prepare(harness, Scenario.Update);
        var before = Capture(harness);
        Dictionary<string, EntrySnapshot>? applied = null;
        var fault = new CheckpointAction(InstallationCheckpointKind.BeforeCommit, _ =>
        {
            applied = new Dictionary<string, EntrySnapshot>(harness.SnapshotGameIdentities());
            throw Injected();
        });

        var result = Run(harness, Scenario.Update, fault);

        Assert.Equal(InstallationOutcome.RolledBack, result.Outcome);
        Assert.Equal(InstallationTransactionKind.Update, result.Kind);
        Assert.True(applied is not null,
            $"{result.Outcome}: {result.Message}; observed checkpoints: {string.Join(", ", fault.Seen.Select(point => point.Kind))}");
        Assert.NotEqual(before.Tree["BepInEx/plugins/SampleMod/Sample.dll"].Id, applied["BepInEx/plugins/SampleMod/Sample.dll"].Id);
        Assert.False(applied.ContainsKey("BepInEx/plugins/SampleMod/config/settings.cfg"));
        Assert.True(applied.ContainsKey("BepInEx/plugins/SampleMod/extra/New.dll"));

        AssertUnchanged(harness, before);
        Assert.Equal(BepInExInstallerLifecycleTests.SampleV1, File.ReadAllBytes(harness.PluginPath("SampleMod/Sample.dll")));
        Assert.Equal(BepInExInstallerLifecycleTests.Settings, File.ReadAllBytes(harness.PluginPath("SampleMod/config/settings.cfg")));
        Assert.False(Directory.Exists(harness.PluginPath("SampleMod/extra")));
        Assert.Equal("1.0.0", Assert.Single(harness.Store.LoadTarget(harness.TargetId).Mods).Version);

        Assert.Equal(InstallationOutcome.Succeeded, Run(harness, Scenario.Update, null).Outcome);
    }

    [Fact]
    public void CancellationDuringApply_RollsBackEverything()
    {
        using var harness = new InstallerHarness();
        Prepare(harness, Scenario.Update);
        var before = Capture(harness);
        using var cancellation = new CancellationTokenSource();
        var cancel = new CheckpointAction(
            InstallationCheckpointKind.OperationRecorded,
            point => cancellation.Cancel(),
            once: true);

        var result = harness.Installer(cancel).Install(
            harness.Request(harness.Package("2.0.0", BepInExInstallerLifecycleTests.Version2())),
            cancellation.Token);

        Assert.Equal(InstallationOutcome.Cancelled, result.Outcome);
        AssertUnchanged(harness, before);
    }

    [Fact]
    public void CancellationBeforeTheTransaction_ChangesNothing()
    {
        using var harness = new InstallerHarness();
        Prepare(harness, Scenario.Update);
        var before = Capture(harness);
        var observer = new RecordingObserver();

        var result = harness.Installer(observer).Install(
            harness.Request(harness.Package("2.0.0", BepInExInstallerLifecycleTests.Version2())),
            new CancellationToken(canceled: true));

        Assert.Equal(InstallationOutcome.Cancelled, result.Outcome);
        Assert.Empty(observer.Seen);
        AssertUnchanged(harness, before);
    }

    [Fact]
    public void DiskFullWhilePlacing_RollsBackEverything()
    {
        using var harness = new InstallerHarness();
        Prepare(harness, Scenario.Update);
        var before = Capture(harness);
        var observer = new DiskFullObserver();

        var result = Run(harness, Scenario.Update, observer);

        Assert.True(observer.Injected);
        Assert.Equal(InstallationOutcome.RolledBack, result.Outcome);
        AssertUnchanged(harness, before);
    }

    [Fact]
    public void HardLinkCreatedToAPlacedFile_IsDetectedAndRolledBack()
    {
        using var harness = new InstallerHarness();
        var link = Path.Combine(harness.Root, "outside-link.dll");
        var before = Capture(harness);
        var observer = new LinkPlacedFileObserver(harness, "SampleMod/Sample.dll", link);

        var result = Run(harness, Scenario.Install, observer);

        Assert.True(observer.Linked);
        Assert.Equal(InstallationOutcome.RolledBack, result.Outcome);
        Assert.Equal([new InstallationConflict("SampleMod/Sample.dll", InstallationConflictKind.HardLinkedFile)], result.Conflicts);
        AssertUnchanged(harness, before);
        Assert.Equal(BepInExInstallerLifecycleTests.SampleV1, File.ReadAllBytes(link));
    }

    [Fact]
    public void PlacedAndKeptFiles_CannotBeWrittenRenamedOrDeletedDuringTheTransaction()
    {
        using var harness = new InstallerHarness();
        Prepare(harness, Scenario.Update);
        var attempts = new List<string>();
        var observer = new CheckpointAction(InstallationCheckpointKind.BeforeCommit, _ =>
        {
            foreach (var relative in new[] { "SampleMod/Sample.dll", "SampleMod/readme.txt", "SampleMod/extra/New.dll" })
            {
                var path = harness.PluginPath(relative);
                attempts.Add(Blocked(() => new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose()));
                attempts.Add(Blocked(() => File.Move(path, path + ".moved")));
                attempts.Add(Blocked(() => File.Delete(path)));
            }
        });

        var result = Run(harness, Scenario.Update, observer);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Equal(9, attempts.Count);
        Assert.All(attempts, attempt => Assert.Equal("blocked", attempt));
        Assert.Equal(BepInExInstallerLifecycleTests.SampleV2, File.ReadAllBytes(harness.PluginPath("SampleMod/Sample.dll")));
        Assert.Equal(BepInExInstallerLifecycleTests.Readme, File.ReadAllBytes(harness.PluginPath("SampleMod/readme.txt")));
        Assert.Equal(BepInExInstallerLifecycleTests.Extra, File.ReadAllBytes(harness.PluginPath("SampleMod/extra/New.dll")));
        harness.AssertWorkspaceClean();
    }

    [Fact]
    public void AncestorDirectories_CannotBeSwappedDuringTheTransaction()
    {
        using var harness = new InstallerHarness();
        Prepare(harness, Scenario.Update);
        var elsewhere = Path.Combine(harness.Root, "swapped");
        var attempts = new List<string>();
        var observer = new CheckpointAction(InstallationCheckpointKind.OperationApplied, _ =>
        {
            foreach (var path in new[] { harness.PluginPath("SampleMod"), harness.Plugins, Path.Combine(harness.GameRoot, "BepInEx"), harness.GameRoot })
            {
                attempts.Add(Blocked(() => Directory.Move(path, elsewhere)));
            }
        });

        var result = Run(harness, Scenario.Update, observer);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Equal(["blocked", "blocked", "blocked", "blocked"], attempts);
        Assert.False(Directory.Exists(elsewhere));
        Assert.Equal(BepInExInstallerLifecycleTests.SampleV2, File.ReadAllBytes(harness.PluginPath("SampleMod/Sample.dll")));
    }

    [Fact]
    public void JunctionRacedIntoADirectoryToCreate_IsNotFollowed()
    {
        using var harness = new InstallerHarness();
        var elsewhere = Path.Combine(harness.Root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        var before = Capture(harness);
        var observer = new CheckpointAction(InstallationCheckpointKind.Staged, _ =>
            Assert.True(FileSystemLinks.TryCreateDirectoryLink(harness.PluginPath("SampleMod"), elsewhere)));

        var result = Run(harness, Scenario.Install, observer);

        Assert.Equal(InstallationOutcome.RolledBack, result.Outcome);
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        var after = harness.SnapshotGame();
        Assert.Equal("link", after["BepInEx/plugins/SampleMod"].Kind);
        after.Remove("BepInEx/plugins/SampleMod");
        Assert.Equal(before.Tree, after);
        Assert.Empty(harness.Store.LoadTarget(harness.TargetId).Mods);
        harness.AssertWorkspaceClean();
    }

    [Fact]
    public void DirectorySwappedBeforeItIsReopened_IsNotAdopted()
    {
        using var harness = new InstallerHarness();
        var before = Capture(harness);
        var created = harness.PluginPath("SampleMod");
        var movedAway = harness.PluginPath("SampleMod-moved");
        var foreignFile = Path.Combine(created, "user.txt");
        var observer = new CheckpointAction(InstallationCheckpointKind.DirectoryMovedBeforeReopen, _ =>
        {
            Directory.Move(created, movedAway);
            Directory.CreateDirectory(created);
            File.WriteAllText(foreignFile, "foreign");
        });

        var result = Run(harness, Scenario.Install, observer);

        Assert.Equal(InstallationOutcome.RecoveryRequired, result.Outcome);
        Assert.Equal(["user.txt"], Directory.EnumerateFileSystemEntries(created).Select(Path.GetFileName));
        Assert.Empty(Directory.EnumerateFileSystemEntries(movedAway));
        var state = harness.Store.LoadTarget(harness.TargetId);
        Assert.Empty(state.Mods);
        Assert.Empty(state.Files);
        Assert.Empty(state.Directories);
        Assert.Equal(InstallationOutcome.RecoveryRequired, Run(harness, Scenario.Install, null).Outcome);
        Assert.Equal(InstallationOutcome.RecoveryRequired, harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot).Outcome);
        Assert.Equal("foreign", File.ReadAllText(foreignFile));

        Directory.Delete(created, recursive: true);
        Assert.Equal(InstallationOutcome.Succeeded, harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot).Outcome);
        var after = harness.SnapshotGame();
        Assert.Equal("directory", after["BepInEx/plugins/SampleMod-moved"].Kind);
        after.Remove("BepInEx/plugins/SampleMod-moved");
        Assert.Equal(before.Tree, after);
        harness.AssertWorkspaceClean();

        Assert.Equal(InstallationOutcome.Succeeded, Run(harness, Scenario.Install, null).Outcome);
        var tree = harness.SnapshotGame();
        Assert.All(harness.Store.LoadTarget(harness.TargetId).Directories, directory =>
            Assert.Equal(tree["BepInEx/plugins/" + directory.Path].Id, directory.ObjectId));
    }

    [Fact]
    public void UnmanagedFileRacedIntoADestination_IsNotOverwritten()
    {
        using var harness = new InstallerHarness();
        var before = Capture(harness);
        var observer = new CheckpointAction(InstallationCheckpointKind.OperationRecorded, point =>
        {
            if (point.OperationKind == InstallationOperationKind.CreateDirectory && Directory.Exists(harness.PluginPath("SampleMod")))
            {
                File.WriteAllText(harness.PluginPath("SampleMod/Sample.dll"), "raced user file");
            }
        }, once: false);

        var result = Run(harness, Scenario.Install, observer);

        Assert.Equal(InstallationOutcome.RolledBack, result.Outcome);
        Assert.Equal("raced user file", File.ReadAllText(harness.PluginPath("SampleMod/Sample.dll")));
        Assert.Equal(["Sample.dll"], Directory.EnumerateFileSystemEntries(harness.PluginPath("SampleMod")).Select(Path.GetFileName));
        Assert.Empty(harness.Store.LoadTarget(harness.TargetId).Mods);
        Assert.Empty(harness.Store.LoadTarget(harness.TargetId).Directories);
        harness.AssertWorkspaceClean();
        Assert.Equal(before.State.Mods, harness.Store.LoadTarget(harness.TargetId).Mods);
    }

    [Fact]
    public void PackageCannotBeRewrittenDuringInstallation()
    {
        using var harness = new InstallerHarness();
        var package = harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1());
        string? attempt = null;
        var observer = new CheckpointAction(InstallationCheckpointKind.Staged, _ =>
            attempt = Blocked(() => new FileStream(package.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose()));

        Assert.Equal(InstallationOutcome.Succeeded, harness.Install(package, observer).Outcome);
        Assert.Equal("blocked", attempt);
    }

    [Fact]
    public void SecondOperationOnTheSameTarget_IsBusyAndChangesNothing()
    {
        using var harness = new InstallerHarness();
        InstallationResult? inner = null;
        var observer = new CheckpointAction(InstallationCheckpointKind.Staged, _ =>
            inner = harness.Install(harness.Package("1.0.0", new Dictionary<string, byte[]>
            {
                ["Other/Other.dll"] = BepInExInstallerLifecycleTests.Extra
            }, modId: "other-mod")));

        var result = Run(harness, Scenario.Install, observer);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Equal(InstallationOutcome.Busy, inner?.Outcome);
        Assert.False(Directory.Exists(harness.PluginPath("Other")));
        Assert.Equal([InstallerHarness.ModId], harness.Store.LoadTarget(harness.TargetId).Mods.Select(mod => mod.ModId));
    }

    [Fact]
    public void InterruptedRollback_IsResumedIdempotentlyByRecovery()
    {
        using var harness = new InstallerHarness();
        Prepare(harness, Scenario.Update);
        var before = Capture(harness);

        var result = Run(harness, Scenario.Update, new FailingRollbackObserver());

        Assert.Equal(InstallationOutcome.RecoveryRequired, result.Outcome);
        Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));

        var recovered = harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot);

        Assert.Equal(InstallationOutcome.Succeeded, recovered.Outcome);
        Assert.Equal("Recovered interrupted operations: 0 completed and 1 rolled back.", recovered.Message);
        AssertUnchanged(harness, before);
    }

    [Fact]
    public void RollbackBlockedByAForeignFile_BlocksEveryChangeUntilRecovered()
    {
        using var harness = new InstallerHarness();
        Prepare(harness, Scenario.Update);
        var before = Capture(harness);
        var sample = harness.PluginPath("SampleMod/Sample.dll");
        var raced = false;
        var observer = new CheckpointAction(InstallationCheckpointKind.BeforeCommit, _ => throw Injected());
        var race = new CheckpointAction(InstallationCheckpointKind.UndoApplied, point =>
        {
            if (!raced && point.OperationKind == InstallationOperationKind.PlaceFile && !File.Exists(sample))
            {
                raced = true;
                File.WriteAllText(sample, "foreign file");
            }
        }, once: false);

        var result = Run(harness, Scenario.Update, new CompositeObserver(observer, race));

        Assert.True(raced);
        Assert.Equal(InstallationOutcome.RecoveryRequired, result.Outcome);
        Assert.Equal(InstallationOutcome.RecoveryRequired, Run(harness, Scenario.Update, null).Outcome);
        Assert.Equal(InstallationOutcome.RecoveryRequired, harness.Uninstall().Outcome);
        Assert.Equal(InstallationOutcome.RecoveryRequired, harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot).Outcome);
        Assert.Equal("foreign file", File.ReadAllText(sample));
        Assert.Equal("2.0.0", harness.Store.LoadUnfinishedTransactions(harness.TargetId).Single().ToVersion);
        Assert.Equal("1.0.0", Assert.Single(harness.Store.LoadTarget(harness.TargetId).Mods).Version);

        File.Delete(sample);
        var recovered = harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot);

        Assert.Equal(InstallationOutcome.Succeeded, recovered.Outcome);
        AssertUnchanged(harness, before);
    }

    [Fact]
    public void FailureAfterCommit_SucceedsAndCleanupIsFinishedByRecovery()
    {
        using var harness = new InstallerHarness();
        Prepare(harness, Scenario.Update);
        var observer = new CheckpointAction(InstallationCheckpointKind.Committed, _ => throw Injected());

        var result = Run(harness, Scenario.Update, observer);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Equal("2.0.0", Assert.Single(harness.Store.LoadTarget(harness.TargetId).Mods).Version);
        Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
        Assert.True(Directory.Exists(harness.PluginPath("SampleMod/config")));

        var recovered = harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot);

        Assert.Equal(InstallationOutcome.Succeeded, recovered.Outcome);
        Assert.Equal("Recovered interrupted operations: 1 completed and 0 rolled back.", recovered.Message);
        Assert.False(Directory.Exists(harness.PluginPath("SampleMod/config")));
        Assert.Equal(BepInExInstallerLifecycleTests.SampleV2, File.ReadAllBytes(harness.PluginPath("SampleMod/Sample.dll")));
        harness.AssertWorkspaceClean();
    }

    [Fact]
    public void CleanupAfterCommit_DeletesOnlyTheJournaledWorkspaceFiles()
    {
        using var harness = new InstallerHarness();
        Prepare(harness, Scenario.Update);
        var observer = new CheckpointAction(InstallationCheckpointKind.Committed, _ => throw Injected());
        Assert.Equal(InstallationOutcome.Succeeded, Run(harness, Scenario.Update, observer).Outcome);
        var committedTree = harness.SnapshotGame();
        var transaction = Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId));
        var directory = Path.Combine(harness.Workspace, "transactions", transaction.Id.ToString(CultureInfo.InvariantCulture));
        string BackupPath(string path) => Path.Combine(directory, transaction.Operations.Single(operation =>
            operation.Kind == InstallationOperationKind.BackupFile && operation.Path == path).WorkspaceName!);
        var replaced = BackupPath("SampleMod/Sample.dll");
        var resized = BackupPath("SampleMod/config/settings.cfg");
        var original = File.ReadAllBytes(replaced);
        var originalResized = File.ReadAllBytes(resized);
        var movedOriginal = Path.Combine(harness.Root, "original-backup");
        File.Move(replaced, movedOriginal);
        File.WriteAllBytes(replaced, original);
        File.AppendAllText(resized, "x");
        using (var held = new WindowsInstallationFileSystem().OpenRoot(directory))
        {
            var replacement = held.Inspect(Path.GetFileName(replaced))!;
            var changedSize = held.Inspect(Path.GetFileName(resized))!;
            var backupOperations = transaction.Operations.Where(operation => operation.Kind == InstallationOperationKind.BackupFile).ToList();
            var replacedOperation = backupOperations.Single(operation => operation.WorkspaceName == Path.GetFileName(replaced));
            var resizedOperation = backupOperations.Single(operation => operation.WorkspaceName == Path.GetFileName(resized));
            Assert.NotEqual(replacedOperation.ObjectId, replacement.Id.ToString());
            Assert.Equal(replacedOperation.SizeBytes, replacement.Length);
            Assert.Equal(resizedOperation.ObjectId, changedSize.Id.ToString());
            Assert.NotEqual(resizedOperation.SizeBytes, changedSize.Length);
        }
        var recovered = harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot);

        Assert.Equal(InstallationOutcome.RecoveryRequired, recovered.Outcome);
        Assert.Equal(InstallationTransactionState.Committed,
            Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId)).State);
        Assert.Equal(original, File.ReadAllBytes(replaced));
        Assert.Equal(original, File.ReadAllBytes(movedOriginal));
        Assert.Equal(originalResized.Length + 1, new FileInfo(resized).Length);
        Assert.Equal(BepInExInstallerLifecycleTests.SampleV2, File.ReadAllBytes(harness.PluginPath("SampleMod/Sample.dll")));
        Assert.Equal(committedTree, harness.SnapshotGame());
        Assert.Equal("2.0.0", Assert.Single(harness.Store.LoadTarget(harness.TargetId).Mods).Version);

        File.Delete(replaced);
        File.Move(movedOriginal, replaced);
        Assert.Equal(InstallationOutcome.RecoveryRequired, harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot).Outcome);
        Assert.Equal(originalResized.Length + 1, new FileInfo(resized).Length);

        File.WriteAllBytes(resized, originalResized);
        var completed = harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot);
        Assert.Equal(InstallationOutcome.Succeeded, completed.Outcome);
        Assert.Equal("Recovered interrupted operations: 1 completed and 0 rolled back.", completed.Message);
        harness.AssertWorkspaceClean();
        Assert.False(Directory.Exists(harness.PluginPath("SampleMod/config")));
        Assert.Equal("2.0.0", Assert.Single(harness.Store.LoadTarget(harness.TargetId).Mods).Version);
    }

    [Fact]
    public void CleanupAfterCommit_ReportsPreservedUnexpectedEntries()
    {
        using var harness = new InstallerHarness();
        string? foreignFile = null;
        var observer = new CheckpointAction(InstallationCheckpointKind.Committed, point =>
        {
            foreignFile = Path.Combine(harness.Workspace, "transactions",
                point.TransactionId.ToString(CultureInfo.InvariantCulture), "foreign.txt");
            File.WriteAllText(foreignFile, "preserve");
        });

        var result = Run(harness, Scenario.Install, observer);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Equal("The mod was installed. Cleanup of temporary files will be retried.", result.Message);
        Assert.NotNull(foreignFile);
        Assert.Equal(InstallationTransactionState.Committed,
            Assert.Single(harness.Store.LoadUnfinishedTransactions(harness.TargetId)).State);
        var committedTree = harness.SnapshotGame();
        Assert.Equal(InstallationOutcome.RecoveryRequired, harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot).Outcome);
        Assert.Equal("preserve", File.ReadAllText(foreignFile));
        Assert.Equal(committedTree, harness.SnapshotGame());

        File.Delete(foreignFile);
        Assert.Equal(InstallationOutcome.Succeeded, harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot).Outcome);
        Assert.Equal(committedTree, harness.SnapshotGame());
        harness.AssertWorkspaceClean();
    }

    [Fact]
    public void RecoveryWithNothingUnfinished_ChangesNothing()
    {
        using var harness = new InstallerHarness();
        Prepare(harness, Scenario.Update);
        var before = Capture(harness);

        var result = harness.Installer().Recover(InstallerHarness.GameId, harness.GameRoot);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Equal("No interrupted installation needs recovery.", result.Message);
        AssertUnchanged(harness, before);
    }

    private static string Blocked(Action attempt)
    {
        try
        {
            attempt();
            return "allowed";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "blocked";
        }
    }

    private sealed class CompositeObserver(params IInstallationCheckpointObserver[] observers) : IInstallationCheckpointObserver
    {
        public void OnCheckpoint(InstallationCheckpoint checkpoint)
        {
            foreach (var observer in observers)
            {
                observer.OnCheckpoint(checkpoint);
            }
        }
    }

    private sealed class DiskFullObserver : IInstallationCheckpointObserver
    {
        public bool Injected { get; private set; }

        public void OnCheckpoint(InstallationCheckpoint checkpoint)
        {
            if (!Injected && checkpoint is { Kind: InstallationCheckpointKind.OperationStarted, OperationKind: InstallationOperationKind.PlaceFile })
            {
                Injected = true;
                throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));
            }
        }
    }

    private sealed class LinkPlacedFileObserver(InstallerHarness harness, string relative, string link) : IInstallationCheckpointObserver
    {
        public bool Linked { get; private set; }

        public void OnCheckpoint(InstallationCheckpoint checkpoint)
        {
            if (!Linked && checkpoint.Kind == InstallationCheckpointKind.OperationRecorded && File.Exists(harness.PluginPath(relative)))
            {
                Linked = FileSystemLinks.TryCreateHardLink(link, harness.PluginPath(relative));
                Assert.True(Linked);
            }
        }
    }

    /// <summary>Fails the transaction before commit and then the first undo step.</summary>
    private sealed class FailingRollbackObserver : IInstallationCheckpointObserver
    {
        private bool _failedCommit;
        private bool _failedUndo;

        public void OnCheckpoint(InstallationCheckpoint checkpoint)
        {
            if (!_failedCommit && checkpoint.Kind == InstallationCheckpointKind.BeforeCommit)
            {
                _failedCommit = true;
                throw Injected();
            }

            if (!_failedUndo && checkpoint.Kind == InstallationCheckpointKind.UndoApplied)
            {
                _failedUndo = true;
                throw Injected();
            }
        }
    }
}
