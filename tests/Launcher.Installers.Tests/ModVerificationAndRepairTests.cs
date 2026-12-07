using System.Text.Json.Nodes;
using Launcher.Catalog;
using Launcher.Core;
using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Launcher.Infrastructure.Installations;
using Microsoft.Extensions.Logging;

namespace Launcher.Installers.Tests;

/// <summary>
/// "Verify files" and "Repair" over the real services, the real handle-based file system and the
/// real SQLite ownership store, against one temporary fixture game with an external BepInEx 5.
/// The catalog and the download queue are scripted; every game-file change is made by the real
/// install, uninstall and batch transaction (a repair is one batch transaction, ADR 0013).
/// </summary>
public sealed class ModVerificationAndRepairTests : IDisposable
{
    private const string Dll = "SampleMod/Sample.dll";
    private const string Settings = "SampleMod/config/settings.cfg";
    private const string Readme = "SampleMod/readme.txt";

    private readonly InstallerHarness _harness = new();
    private readonly WindowsInstallationFileSystem _fileSystem = new();
    private readonly RecordingLogger<BepInExVerificationService> _log = new();
    private readonly SwitchableGames _games;
    private readonly ScriptedCatalog _catalog = new();
    private readonly ScriptedDownloadQueue _queue = new();
    private readonly FaultingStore _store;
    private readonly BepInExInstallationService _mods;
    private readonly HookedInstallationService _hooked;
    private readonly BepInExVerificationService _verification;
    private readonly ModRepairService _repair;
    private readonly SwitchableDetector _detector = new();
    private readonly CountingWorkspaceProvider _workspaces;
    private readonly string _outside;
    private readonly string _repairsDirectory;
    private readonly AbandoningRecords _records;
    private TestPackage _package;
    private readonly SortedDictionary<string, EntrySnapshot> _beforeInstall;

    public ModVerificationAndRepairTests()
    {
        // Files that belong to nobody: beside the mods, and outside the game.
        File.WriteAllText(_harness.PluginPath("UserPlugin.dll"), "installed by the user");
        _outside = Directory.CreateDirectory(Path.Combine(_harness.Root, "outside")).FullName;
        File.WriteAllText(Path.Combine(_outside, "sentinel.txt"), "outside the game");
        _beforeInstall = _harness.SnapshotGame();

        _store = new FaultingStore(_harness.Store);
        _games = new SwitchableGames(new GameInstallation(
            InstallerHarness.GameId, _harness.GameRoot, GameInstallationOrigin.Manual, isAvailable: true));
        var detector = _detector;
        var workspaces = _workspaces = new CountingWorkspaceProvider(_harness.Workspace);
        var records = new SqliteInstalledModsSource(
            () => _store, _games, _fileSystem, new RecordingLogger<SqliteInstalledModsSource>());
        _mods = new BepInExInstallationService(
            () => _store,
            _fileSystem,
            workspaces,
            _games,
            detector,
            _catalog,
            _queue,
            new UmodPackageInspector(),
            new ModEligibilityEvaluator(detector),
            records,
            new RecordingLogger<BepInExInstallationService>());
        _verification = new BepInExVerificationService(
            () => _store, () => _harness.Store, _fileSystem, _games, _ => _harness.Workspace, _log);
        _hooked = new HookedInstallationService(_mods);
        // The launcher's data folder, beside the game and outside it.
        _repairsDirectory = Path.Combine(_harness.Root, "launcher-data", FileRepairRecordStore.DirectoryName);
        _records = new AbandoningRecords(NewRecordStore());
        _repair = new ModRepairService(
            _verification, _hooked, _catalog, _queue, records, new ModEligibilityEvaluator(detector), _records)
        {
            BusyDelay = TimeSpan.FromMilliseconds(40)
        };

        _package = _harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1());
        _catalog.List(_package);
    }

    public void Dispose() => _harness.Dispose();

    // Verify ..........................................................................

    [Fact]
    public async Task AnIntactModIsReportedIntactAndVerifyingChangesNothing()
    {
        await InstallAsync();
        var game = _harness.SnapshotGame();
        var records = _harness.Store.LoadTarget(_harness.TargetId);
        var workspace = Directory.EnumerateFileSystemEntries(_harness.Workspace, "*", SearchOption.AllDirectories).Order().ToList();
        var times = WriteTimes();

        var report = await VerifyAsync();

        Assert.Equal(VerificationStatus.Intact, report.Status);
        Assert.Equal("1.0.0", report.Version);
        Assert.Equal(_package.Sha256, report.PackageSha256);
        Assert.Equal(new VerificationCounts(3, 0, 0, 0), report.Files);
        Assert.Equal(new VerificationCounts(2, 0, 0, 0), report.Folders);
        Assert.Equal(VerificationCounts.None, report.OriginalBackups);
        Assert.Empty(report.Findings);

        // Read-only: same objects, same content, same times, same records, nothing new in the workspace.
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equal(times, WriteTimes());
        Assert.Equivalent(records, _harness.Store.LoadTarget(_harness.TargetId), strict: true);
        Assert.Equal(
            workspace,
            Directory.EnumerateFileSystemEntries(_harness.Workspace, "*", SearchOption.AllDirectories).Order());
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
    }

    [Fact]
    public async Task AModifiedFileIsReportedWithoutBeingTouched()
    {
        await InstallAsync();
        File.WriteAllText(_harness.PluginPath(Readme), "edited by the user");
        var game = _harness.SnapshotGame();

        var report = await VerifyAsync();

        Assert.Equal(VerificationStatus.Damaged, report.Status);
        Assert.Equal(new VerificationCounts(2, 1, 0, 0), report.Files);
        Assert.Equal(new VerificationCounts(2, 0, 0, 0), report.Folders);
        Assert.Equal(
            [new VerificationFinding(VerifiedItemKind.File, Readme, VerifiedItemState.Modified, VerificationDetail.ContentChanged)],
            report.Findings);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equal("edited by the user", File.ReadAllText(_harness.PluginPath(Readme)));
    }

    [Fact]
    public async Task AFileReplacedByACopyWithTheSameContentIsReportedAsReplaced()
    {
        await InstallAsync();
        var bytes = File.ReadAllBytes(_harness.PluginPath(Dll));
        File.Delete(_harness.PluginPath(Dll));
        File.WriteAllBytes(_harness.PluginPath(Dll), bytes);

        var report = await VerifyAsync();

        // The content is the recorded content, but it is not the file the launcher placed; the
        // uninstall refuses such a file, and the report says what the uninstall would find.
        Assert.Equal(VerificationStatus.Damaged, report.Status);
        Assert.Equal(
            [new VerificationFinding(VerifiedItemKind.File, Dll, VerifiedItemState.Modified, VerificationDetail.Replaced)],
            report.Findings);
    }

    [Fact]
    public async Task AMissingFileIsReported()
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        var game = _harness.SnapshotGame();

        var report = await VerifyAsync();

        Assert.Equal(VerificationStatus.Damaged, report.Status);
        Assert.Equal(new VerificationCounts(2, 0, 1, 0), report.Files);
        Assert.Equal(
            [new VerificationFinding(VerifiedItemKind.File, Dll, VerifiedItemState.Missing, VerificationDetail.None)],
            report.Findings);
        Assert.Equal(game, _harness.SnapshotGame());
    }

    [Fact]
    public async Task ADeletedCreatedFolderIsReportedWithTheFilesBelowIt()
    {
        await InstallAsync();
        Directory.Delete(_harness.PluginPath("SampleMod/config"), recursive: true);

        var report = await VerifyAsync();

        Assert.Equal(VerificationStatus.Damaged, report.Status);
        Assert.Equal(new VerificationCounts(2, 0, 1, 0), report.Files);
        Assert.Equal(new VerificationCounts(1, 0, 1, 0), report.Folders);
        Assert.Equal(
            [
                new VerificationFinding(VerifiedItemKind.CreatedFolder, "SampleMod/config", VerifiedItemState.Missing, VerificationDetail.None),
                new VerificationFinding(VerifiedItemKind.File, Settings, VerifiedItemState.Missing, VerificationDetail.None)
            ],
            report.Findings);
        Assert.False(Directory.Exists(_harness.PluginPath("SampleMod/config")));
    }

    [Fact]
    public async Task ACreatedFolderReplacedByAJunctionIsUnexpectedAndNothingBehindItIsRead()
    {
        await InstallAsync();
        Directory.Delete(_harness.PluginPath("SampleMod/config"), recursive: true);
        var decoy = Directory.CreateDirectory(Path.Combine(_outside, "decoy")).FullName;
        File.WriteAllBytes(Path.Combine(decoy, "settings.cfg"), BepInExInstallerLifecycleTests.Settings);
        Assert.SkipUnless(
            FileSystemLinks.TryCreateDirectoryLink(_harness.PluginPath("SampleMod/config"), decoy),
            "Directory links cannot be created on this machine.");
        var outside = InstallerHarness.Snapshot(_outside);

        var report = await VerifyAsync();

        // The file behind the link has the recorded content, and is still not accepted.
        Assert.Equal(VerificationStatus.Damaged, report.Status);
        Assert.Equal(
            [
                new VerificationFinding(VerifiedItemKind.CreatedFolder, "SampleMod/config", VerifiedItemState.Unexpected, VerificationDetail.Link),
                new VerificationFinding(VerifiedItemKind.File, Settings, VerifiedItemState.Unexpected, VerificationDetail.Link)
            ],
            report.Findings);
        Assert.Equal(outside, InstallerHarness.Snapshot(_outside));
    }

    [Fact]
    public async Task AHardLinkedFileAndAFolderInPlaceOfAFileAreUnexpected()
    {
        await InstallAsync();
        Assert.SkipUnless(
            FileSystemLinks.TryCreateHardLink(Path.Combine(_outside, "second-name.dll"), _harness.PluginPath(Dll)),
            "Hard links cannot be created on this machine.");
        File.Delete(_harness.PluginPath(Readme));
        Directory.CreateDirectory(_harness.PluginPath(Readme));

        var report = await VerifyAsync();

        Assert.Equal(new VerificationCounts(1, 0, 0, 2), report.Files);
        Assert.Equal(
            [
                new VerificationFinding(VerifiedItemKind.File, Dll, VerifiedItemState.Unexpected, VerificationDetail.HardLinked),
                new VerificationFinding(VerifiedItemKind.File, Readme, VerifiedItemState.Unexpected, VerificationDetail.WrongKind)
            ],
            report.Findings);
    }

    [Fact]
    public async Task AGameFolderReplacedByAJunctionIsRefused()
    {
        await InstallAsync();
        // The game folder is moved away and a junction with its old name points at it.
        var moved = Path.Combine(_harness.Root, "moved-game");
        Directory.Move(_harness.GameRoot, moved);
        Assert.SkipUnless(
            FileSystemLinks.TryCreateDirectoryLink(_harness.GameRoot, moved),
            "Directory links cannot be created on this machine.");
        var behind = InstallerHarness.Snapshot(moved);

        var report = await VerifyAsync();
        var repair = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        Assert.Equal(VerificationStatus.TargetRejected, report.Status);
        Assert.False(report.WasCompared);
        Assert.Empty(report.Findings);
        Assert.Equal(ModRepairOutcome.NotOffered, repair.Outcome);
        Assert.Equal(ModRepairAvailability.NotVerified, repair.Availability);
        Assert.False(repair.GameWasChanged);
        Assert.Equal(behind, InstallerHarness.Snapshot(moved));
    }

    [Fact]
    public async Task AFolderThatIsNotTheRegisteredFolderIsRefused()
    {
        await InstallAsync();
        var copy = Path.Combine(_harness.Root, "second-copy");
        InstallerHarness.CreateGame(copy);

        var report = await _verification.VerifyModAsync(
            new ModVerificationCommand(InstallerHarness.GameId, copy, InstallerHarness.ModId),
            TestContext.Current.CancellationToken);
        var unsupported = await _verification.VerifyModAsync(
            new ModVerificationCommand("shadow-tower-abyss", _harness.GameRoot, InstallerHarness.ModId),
            TestContext.Current.CancellationToken);

        Assert.Equal(VerificationStatus.TargetRejected, report.Status);
        Assert.Equal(VerificationStatus.TargetRejected, unsupported.Status);
    }

    [Fact]
    public async Task AModWithoutARecordIsNotInstalled()
    {
        var report = await VerifyAsync();

        Assert.Equal(VerificationStatus.NotInstalled, report.Status);
        Assert.Null(report.Version);
        Assert.Equal(_beforeInstall, _harness.SnapshotGame());
    }

    [Fact]
    public async Task VerifyingWhileAnotherOperationHoldsTheGameIsBusyAndAnInterruptedOperationIsNotRecovered()
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));

        InstallationVerificationReport busy;
        ModRepairResult repairWhileBusy;
        using (_harness.Store.AcquireTargetLock(_harness.TargetId))
        {
            busy = await VerifyAsync();
            repairWhileBusy = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);
        }

        Assert.Equal(VerificationStatus.Busy, busy.Status);
        Assert.Equal(ModRepairOutcome.NotOffered, repairWhileBusy.Outcome);
        Assert.Equal(ModRepairAvailability.NotVerified, repairWhileBusy.Availability);

        // An unfinished transaction is left for the next install or uninstall; verify only reports it.
        var transaction = _harness.Store.CreateTransaction(
            _harness.TargetId, InstallerHarness.ModId, InstallationTransactionKind.Uninstall, "1.0.0", null, []);
        var game = _harness.SnapshotGame();

        var pending = await VerifyAsync();

        Assert.Equal(VerificationStatus.RecoveryPending, pending.Status);
        Assert.Equal(game, _harness.SnapshotGame());
        var unfinished = Assert.Single(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
        Assert.Equal(transaction, unfinished.Id);
        Assert.Equal(InstallationTransactionState.Preparing, unfinished.State);
    }

    [Fact]
    public async Task TheLogReceivesIdsAndCountsButNoPath()
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        File.WriteAllText(_harness.PluginPath(Readme), "edited by the user");

        await VerifyAsync();

        var line = Assert.Single(_log.Lines);
        Assert.Contains(InstallerHarness.ModId, line, StringComparison.Ordinal);
        Assert.Contains(InstallerHarness.GameId, line, StringComparison.Ordinal);
        Assert.Contains("Damaged", line, StringComparison.Ordinal);
        Assert.Contains("1 intact, 1 modified, 1 missing, 0 unexpected", line, StringComparison.Ordinal);
        Assert.DoesNotContain(_harness.Root, line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Sample.dll", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("readme", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SampleMod", line, StringComparison.Ordinal);
        Assert.DoesNotContain(":\\", line, StringComparison.Ordinal);
    }

    // Repair ..........................................................................

    [Fact]
    public async Task RepairPutsAMissingFileBackAndEveryHashEqualsTheInstalledState()
    {
        await InstallAsync();
        var installed = Hashes();
        File.Delete(_harness.PluginPath(Dll));
        var steps = new List<ModRepairStep>();

        var offer = await _repair.CheckAsync(Command(), await VerifyAsync(), TestContext.Current.CancellationToken);
        var result = await _repair.RepairAsync(Command(), new StepRecorder(steps), TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairAvailability.Available, offer.Availability);
        Assert.Equal("1.0.0", offer.Version);
        Assert.True(offer.PackageDownloaded);
        Assert.Equal(ModRepairOutcome.Repaired, result.Outcome);
        Assert.Equal(VerificationStatus.Damaged, result.Before!.Status);
        Assert.Equal(InstallationOutcome.Succeeded, result.Batch!.Outcome);
        Assert.Equal(VerificationStatus.Intact, result.After!.Status);
        Assert.Equal(new VerificationCounts(3, 0, 0, 0), result.After.Files);
        Assert.Equal(
            [ModRepairStep.Checking, ModRepairStep.FetchingPackage, ModRepairStep.Repairing, ModRepairStep.Verifying],
            steps);
        // One transaction: one advance check, one batch, and no uninstall or install on their own.
        Assert.Equal((1, 1, 0, 0), (_hooked.CheckCalls, _hooked.ApplyCalls, _hooked.UninstallCalls, _hooked.InstallCalls));
        Assert.Equal(installed, Hashes());
        AssertRecordsMatchThePackage();
        AssertUnownedFilesUntouched();
        _harness.AssertWorkspaceClean();
    }

    [Fact]
    public async Task RepairRestoresADeletedCreatedFolderAndAModWhoseFilesAreAllGone()
    {
        await InstallAsync();
        var installed = Hashes();
        Directory.Delete(_harness.PluginPath("SampleMod/config"), recursive: true);

        var first = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.Repaired, first.Outcome);
        Assert.Equal(installed, Hashes());
        AssertRecordsMatchThePackage();

        // The whole mod folder is gone: the repair has nothing to back up and still places every file again.
        Directory.Delete(_harness.PluginPath("SampleMod"), recursive: true);

        var second = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.Repaired, second.Outcome);
        Assert.Equal(new VerificationCounts(0, 0, 3, 0), second.Before!.Files);
        Assert.Equal(installed, Hashes());
        AssertRecordsMatchThePackage();
        AssertUnownedFilesUntouched();
        _harness.AssertWorkspaceClean();
    }

    [Fact]
    public async Task RepairIsNotOfferedForAnIntactMod()
    {
        await InstallAsync();
        var game = _harness.SnapshotGame();

        var offer = await _repair.CheckAsync(Command(), await VerifyAsync(), TestContext.Current.CancellationToken);
        var result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairAvailability.NothingToRepair, offer.Availability);
        Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome);
        Assert.Equal(ModRepairAvailability.NothingToRepair, result.Availability);
        Assert.Null(result.Batch);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equal(0, _hooked.ApplyCalls);
    }

    [Fact]
    public async Task AUserModifiedFileBlocksTheRepairAndStaysExactlyAsItIs()
    {
        await InstallAsync();
        File.WriteAllText(_harness.PluginPath(Readme), "edited by the user");
        File.Delete(_harness.PluginPath(Dll));
        var game = _harness.SnapshotGame();
        var records = _harness.Store.LoadTarget(_harness.TargetId);

        var offer = await _repair.CheckAsync(Command(), await VerifyAsync(), TestContext.Current.CancellationToken);
        var result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        // The offer names the changed file, and the repair does not even start its transaction.
        Assert.Equal(ModRepairAvailability.BlockedByChangedFiles, offer.Availability);
        Assert.Equal(
            [new VerificationFinding(VerifiedItemKind.File, Readme, VerifiedItemState.Modified, VerificationDetail.ContentChanged)],
            offer.BlockingFindings);
        Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome);
        Assert.Equal(ModRepairAvailability.BlockedByChangedFiles, result.Availability);
        Assert.False(result.GameWasChanged);
        Assert.Equal(0, _hooked.ApplyCalls);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equivalent(records, _harness.Store.LoadTarget(_harness.TargetId), strict: true);
        Assert.Equal("edited by the user", File.ReadAllText(_harness.PluginPath(Readme)));
    }

    [Fact]
    public async Task AFileModifiedAfterTheCheckIsRefusedByTheTransactionItselfAndNothingChanges()
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        SortedDictionary<string, EntrySnapshot>? game = null;
        // The user edits a file after the repair's advance check and before its transaction.
        _hooked.BeforeApply = () =>
        {
            File.WriteAllText(_harness.PluginPath(Readme), "edited by the user");
            game = _harness.SnapshotGame();
        };
        var records = _harness.Store.LoadTarget(_harness.TargetId);
        var transactions = _store.CreatedTransactions;

        var result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.Blocked, result.Outcome);
        Assert.Equal(InstallationOutcome.Conflict, result.Batch!.Outcome);
        Assert.Equal(
            [new InstallationConflict(Readme, InstallationConflictKind.ModifiedOwnedFile, InstallerHarness.ModId, InstallerHarness.ModId)],
            result.BlockingFiles);
        Assert.Null(result.After);
        Assert.False(result.GameWasChanged);
        // Refused before anything was journaled.
        Assert.Equal(transactions, _store.CreatedTransactions);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equivalent(records, _harness.Store.LoadTarget(_harness.TargetId), strict: true);
        Assert.Equal("edited by the user", File.ReadAllText(_harness.PluginPath(Readme)));
        _harness.AssertWorkspaceClean();
    }

    [Fact]
    public async Task AfterTheUserDeletesTheChangedFileTheRepairPutsTheOriginalBack()
    {
        await InstallAsync();
        var installed = Hashes();
        File.WriteAllText(_harness.PluginPath(Readme), "edited by the user");
        Assert.Equal(
            ModRepairAvailability.BlockedByChangedFiles,
            (await _repair.CheckAsync(Command(), await VerifyAsync(), TestContext.Current.CancellationToken)).Availability);

        // What the explanation tells the user to do: delete the changed file, then repair.
        File.Delete(_harness.PluginPath(Readme));
        var result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.Repaired, result.Outcome);
        Assert.Equal(installed, Hashes());
    }

    [Theory]
    [InlineData("other-version", ModRepairAvailability.VersionNotInCatalog)]
    [InlineData("other-package", ModRepairAvailability.PackageDiffers)]
    [InlineData("unsigned", ModRepairAvailability.SignedCatalogRequired)]
    [InlineData("fixture", ModRepairAvailability.SignedCatalogRequired)]
    [InlineData("no-catalog", ModRepairAvailability.SignedCatalogRequired)]
    [InlineData("not-loaded", ModRepairAvailability.SignedCatalogRequired)]
    [InlineData("other-game", ModRepairAvailability.VersionNotInCatalog)]
    [InlineData("incompatible", ModRepairAvailability.NotEligible)]
    public async Task RepairIsNotOfferedWhenTheSignedCatalogDoesNotGrantTheInstalledRelease(
        string scenario,
        ModRepairAvailability expected)
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        var game = _harness.SnapshotGame();
        var records = _harness.Store.LoadTarget(_harness.TargetId);
        switch (scenario)
        {
            case "other-version":
                _catalog.List(_harness.Package("1.1.0", BepInExInstallerLifecycleTests.Version2()));
                break;
            case "other-package":
                // The same version number with other bytes is not the release that was installed.
                _catalog.List(_harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version2()));
                break;
            case "unsigned":
                _catalog.Trust = CatalogTrust.Unsigned;
                break;
            case "fixture":
                _catalog.Trust = CatalogTrust.DevelopmentFixture;
                break;
            case "no-catalog":
                _catalog.Fails = true;
                break;
            case "not-loaded":
                // The session has not loaded a catalog yet; a check never loads one.
                _catalog.Loaded = false;
                break;
            case "other-game":
                _catalog.List(_package, supportedGame: "skul");
                break;
            default:
                _catalog.List(_package, CompatibilityStatus.Incompatible);
                break;
        }

        var report = await VerifyAsync();
        var offer = await _repair.CheckAsync(Command(), report, TestContext.Current.CancellationToken);
        var result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        // Verify still works; the repair is not offered and changes nothing.
        Assert.Equal(VerificationStatus.Damaged, report.Status);
        Assert.Equal(expected, offer.Availability);
        Assert.False(offer.IsAvailable);
        Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome);
        Assert.Equal(expected, result.Availability);
        Assert.Equal(0, _hooked.ApplyCalls);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equivalent(records, _harness.Store.LoadTarget(_harness.TargetId), strict: true);
    }

    [Fact]
    public async Task ARepairDoesNotStartWhileTheLoaderCannotTakeAMod()
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        // Without its core assembly the loader is no longer detected, so an install would be refused.
        File.Delete(Path.Combine(_harness.GameRoot, "BepInEx", "core", "BepInEx.dll"));
        var game = _harness.SnapshotGame();

        var result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        // The advance check of the repair transaction finds it; nothing is changed.
        Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome);
        Assert.Equal(ModRepairAvailability.ReinstallWouldFail, result.Availability);
        Assert.Equal(InstallationOutcome.Rejected, result.Preflight!.Outcome);
        Assert.Equal(1, _hooked.CheckCalls);
        Assert.Equal(0, _hooked.ApplyCalls);
        Assert.Equal(game, _harness.SnapshotGame());
    }

    [Fact]
    public async Task APackageThatIsNotInThisSessionIsFetchedThroughTheQueueBeforeAnythingChanges()
    {
        await InstallAsync();
        var installed = Hashes();
        File.Delete(_harness.PluginPath(Dll));
        _queue.Clear();
        _queue.Downloader = _ => _package.Path;
        var transactionsWhenDownloadEnded = -1;
        _queue.Downloaded = () => transactionsWhenDownloadEnded = _hooked.ApplyCalls;

        var offer = await _repair.CheckAsync(Command(), await VerifyAsync(), TestContext.Current.CancellationToken);
        var result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        Assert.True(offer.IsAvailable);
        Assert.False(offer.PackageDownloaded);
        Assert.Equal(ModRepairOutcome.Repaired, result.Outcome);
        Assert.Equal(1, _queue.EnqueueCalls);
        Assert.Equal(0, transactionsWhenDownloadEnded);
        Assert.Equal(installed, Hashes());
    }

    [Fact]
    public async Task AFailedDownloadEndsTheRepairBeforeAnythingChanges()
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        _queue.Clear();
        _queue.Downloader = _ => null;
        var game = _harness.SnapshotGame();
        var records = _harness.Store.LoadTarget(_harness.TargetId);

        var result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.PackageUnavailable, result.Outcome);
        Assert.False(result.GameWasChanged);
        Assert.Equal(0, _hooked.ApplyCalls);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equivalent(records, _harness.Store.LoadTarget(_harness.TargetId), strict: true);
    }

    [Fact]
    public async Task CancellingWhileThePackageIsFetchedChangesNothing()
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        _queue.Clear();
        _queue.NeverFinishes = true;
        var game = _harness.SnapshotGame();
        using var cancellation = new CancellationTokenSource();
        var steps = new StepRecorder([], step =>
        {
            if (step == ModRepairStep.FetchingPackage)
            {
                cancellation.CancelAfter(TimeSpan.FromMilliseconds(50));
            }
        });

        var result = await _repair.RepairAsync(Command(), steps, cancellation.Token);

        Assert.Equal(ModRepairOutcome.Cancelled, result.Outcome);
        Assert.False(result.GameWasChanged);
        Assert.Equal(0, _hooked.ApplyCalls);
        Assert.Equal(game, _harness.SnapshotGame());
    }

    [Fact]
    public async Task AGameThatStaysBusyEndsTheRepairAfterTheBoundedRetriesWithNothingChanged()
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        var game = _harness.SnapshotGame();
        var records = _harness.Store.LoadTarget(_harness.TargetId);
        IDisposable? held = null;
        _hooked.BeforeApply = () => held ??= _harness.Store.AcquireTargetLock(_harness.TargetId);

        ModRepairResult result;
        try
        {
            result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);
        }
        finally
        {
            held?.Dispose();
        }

        Assert.Equal(ModRepairOutcome.RepairFailed, result.Outcome);
        Assert.Equal(InstallationOutcome.Busy, result.Batch!.Outcome);
        Assert.Equal(_repair.BusyAttempts, _hooked.ApplyCalls);
        Assert.False(result.GameWasChanged);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equivalent(records, _harness.Store.LoadTarget(_harness.TargetId), strict: true);
    }

    [Fact]
    public async Task ATransactionWhoseCommitFailsRollsBackAndKeepsEveryFileAndEveryRecordIncludingTheAbsentFile()
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        var game = _harness.SnapshotGame();
        var records = _harness.Store.LoadTarget(_harness.TargetId);
        // The transaction has backed up the remaining files and placed the new ones when its commit fails.
        _store.FailCommits = 1;

        var result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.RepairFailed, result.Outcome);
        Assert.Equal(InstallationOutcome.RolledBack, result.Batch!.Outcome);
        Assert.False(result.GameWasChanged);
        Assert.Equal(1, _store.FailedCommits);
        // Same objects in the same places, and the record of the absent file is still there: the mod
        // is installed and damaged exactly as before, never uninstalled.
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equivalent(records, _harness.Store.LoadTarget(_harness.TargetId), strict: true);
        Assert.Contains(_harness.Store.LoadTarget(_harness.TargetId).Files, file => file.Path == Dll);
        Assert.False(File.Exists(_harness.PluginPath(Dll)));
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
        _harness.AssertWorkspaceClean();

        // The state is the one before the repair, so the repair can simply be run again.
        var again = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);
        Assert.Equal(ModRepairOutcome.Repaired, again.Outcome);
    }

    [Theory]
    [InlineData("package-gone")]
    [InlineData("catalog-revoked")]
    public async Task WhatChangesAfterTheAdvanceCheckIsRefusedByTheTransactionAndTheModStaysInstalled(string scenario)
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        var game = _harness.SnapshotGame();
        var records = _harness.Store.LoadTarget(_harness.TargetId);
        _hooked.BeforeApply = () =>
        {
            if (scenario == "package-gone")
            {
                File.Delete(_package.Path);
            }
            else
            {
                _catalog.Trust = CatalogTrust.Unsigned;
            }
        };

        var result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        // Formerly the reinstall of a two-step repair failed here and left the mod uninstalled.
        Assert.Equal(ModRepairOutcome.RepairFailed, result.Outcome);
        Assert.Equal(InstallationOutcome.Rejected, result.Batch!.Outcome);
        Assert.False(result.GameWasChanged);
        Assert.Null(result.After);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equivalent(records, _harness.Store.LoadTarget(_harness.TargetId), strict: true);
        Assert.Equal("1.0.0", Assert.Single(_harness.Store.LoadTarget(_harness.TargetId).Mods).Version);
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
        AssertUnownedFilesUntouched();
        _harness.AssertWorkspaceClean();
    }

    // The absent-file rule belongs to the repair path only ............................

    [Fact]
    public async Task ANormalUninstallAnUpdateAndRemoveAllStillRefuseAMissingFile()
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        var game = _harness.SnapshotGame();
        var records = _harness.Store.LoadTarget(_harness.TargetId);
        var missing = new InstallationConflict(Dll, InstallationConflictKind.MissingOwnedFile, InstallerHarness.ModId);

        var uninstall = await _mods.UninstallAsync(
            new ModUninstallCommand(InstallerHarness.GameId, _harness.GameRoot, InstallerHarness.ModId),
            TestContext.Current.CancellationToken);

        var newer = _harness.Package("1.1.0", BepInExInstallerLifecycleTests.Version2());
        _catalog.List(newer);
        var update = await _mods.InstallAsync(
            new ModInstallCommand(
                InstallerHarness.GameId, _harness.GameRoot, InstallerHarness.ModId, "1.1.0", _queue.AddCompleted(_catalog.Request, newer.Path).Id)
            {
                AcknowledgedPackageSha256 = newer.Sha256
            },
            TestContext.Current.CancellationToken);

        var removal = new ManagedModRemovalService(
            new SqliteInstalledModsSource(() => _store, _games, _fileSystem, new RecordingLogger<SqliteInstalledModsSource>()),
            _games,
            _mods,
            new NoLoaderService());
        var removeAll = await removal.RemoveAllAsync(null, null, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Conflict, uninstall.Outcome);
        Assert.Equal([missing], uninstall.Conflicts);
        Assert.Equal(InstallationOutcome.Conflict, update.Outcome);
        Assert.Contains(missing, update.Conflicts);
        Assert.Equal(ManagedModRemovalOutcome.Failed, removeAll.Outcome);
        Assert.Equal([missing], removeAll.Failure!.Result.Conflicts);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equivalent(records, _harness.Store.LoadTarget(_harness.TargetId), strict: true);
    }

    [Fact]
    public void TheRepairEntryReleasesOnlyAbsentFilesAndKeepsTheUsersOwnFileInTheModFolder()
    {
        InstallDirectly();
        var installed = Hashes();
        File.Delete(_harness.PluginPath(Dll));
        Directory.Delete(_harness.PluginPath("SampleMod/config"), recursive: true);
        File.WriteAllText(_harness.PluginPath("SampleMod/notes.txt"), "the user's own file in the mod folder");

        var result = RepairDirectly();

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        // Every file and folder of the release is back with its installed content and recorded again.
        AssertRecordsMatchThePackage();
        var repaired = Hashes();
        Assert.True(repaired.Remove("BepInEx/plugins/SampleMod/notes.txt"));
        Assert.Equal(installed, repaired);
        Assert.Equal("the user's own file in the mod folder", File.ReadAllText(_harness.PluginPath("SampleMod/notes.txt")));
        AssertUnownedFilesUntouched();
        _harness.AssertWorkspaceClean();
    }

    [Theory]
    [InlineData("junction-above")]
    [InlineData("file-above")]
    [InlineData("directory-in-place")]
    [InlineData("other-case")]
    [InlineData("delete-pending")]
    [InlineData("modified-sibling")]
    [InlineData("hard-linked-sibling")]
    public void TheRepairEntryRefusesWhateverIsNotProvablyAbsent(string scenario)
    {
        InstallDirectly();
        var expected = InstallationOutcome.Conflict;
        InstallationConflict? conflict = null;
        // The batch also plans the repair's placements: a folder that is not a plain folder is a
        // second conflict there, found for the same entry.
        InstallationConflict? placement = null;
        FileStream? pending = null;
        switch (scenario)
        {
            case "junction-above":
                // The folder above the absent file is a junction to a folder outside the game.
                Directory.Delete(_harness.PluginPath("SampleMod/config"), recursive: true);
                Assert.SkipUnless(
                    FileSystemLinks.TryCreateDirectoryLink(_harness.PluginPath("SampleMod/config"), _outside),
                    "Directory links cannot be created on this machine.");
                conflict = new InstallationConflict(Settings, InstallationConflictKind.ReparsePoint, InstallerHarness.ModId);
                placement = new InstallationConflict("SampleMod/config", InstallationConflictKind.ReparsePoint, null);
                break;
            case "file-above":
                Directory.Delete(_harness.PluginPath("SampleMod/config"), recursive: true);
                File.WriteAllText(_harness.PluginPath("SampleMod/config"), "a file where the folder was");
                conflict = new InstallationConflict(Settings, InstallationConflictKind.MissingOwnedFile, InstallerHarness.ModId);
                placement = new InstallationConflict("SampleMod/config", InstallationConflictKind.UnexpectedFile, null);
                break;
            case "directory-in-place":
                File.Delete(_harness.PluginPath(Dll));
                Directory.CreateDirectory(_harness.PluginPath(Dll));
                conflict = new InstallationConflict(Dll, InstallationConflictKind.UnexpectedDirectory, InstallerHarness.ModId);
                break;
            case "other-case":
                // Another file whose name differs only in letter case is not the owned file, and is not "absent".
                File.Delete(_harness.PluginPath(Dll));
                File.WriteAllText(_harness.PluginPath("SampleMod/SAMPLE.DLL"), "put there by the user");
                conflict = new InstallationConflict(Dll, InstallationConflictKind.ModifiedOwnedFile, InstallerHarness.ModId);
                break;
            case "delete-pending":
                // Marked for deletion while another program still has it open: the entry is going,
                // but its name is still there. (A plain delete removes the name at once on current
                // Windows; closing a delete-on-close handle leaves the classic pending state.)
                pending = new FileStream(
                    _harness.PluginPath(Dll), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                new FileStream(
                    _harness.PluginPath(Dll),
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    1,
                    FileOptions.DeleteOnClose).Dispose();
                Assert.Contains("Sample.dll", Directory.EnumerateFiles(_harness.PluginPath("SampleMod")).Select(Path.GetFileName));
                conflict = new InstallationConflict(Dll, InstallationConflictKind.InUse, InstallerHarness.ModId);
                break;
            case "modified-sibling":
                File.Delete(_harness.PluginPath(Dll));
                File.WriteAllText(_harness.PluginPath(Readme), "edited by the user");
                conflict = new InstallationConflict(Readme, InstallationConflictKind.ModifiedOwnedFile, InstallerHarness.ModId);
                break;
            default:
                File.Delete(_harness.PluginPath(Dll));
                Assert.SkipUnless(
                    FileSystemLinks.TryCreateHardLink(Path.Combine(_outside, "second-name.txt"), _harness.PluginPath(Readme)),
                    "Hard links cannot be created on this machine.");
                conflict = new InstallationConflict(Readme, InstallationConflictKind.HardLinkedFile, InstallerHarness.ModId);
                break;
        }

        using (pending)
        {
            // An entry whose deletion is pending cannot be opened, so that case compares the other files.
            var game = pending is null ? _harness.SnapshotGame() : null;
            var others = OtherOwnedFiles();
            var outside = InstallerHarness.Snapshot(_outside);
            var records = _harness.Store.LoadTarget(_harness.TargetId);

            var result = RepairDirectly();

            Assert.Equal(expected, result.Outcome);
            // Every conflict names the repair entry it was found for.
            Assert.Equal(
                new[] { conflict, placement }.OfType<InstallationConflict>().Select(item => item with { EntryModId = InstallerHarness.ModId }),
                result.Conflicts);
            if (game is not null)
            {
                Assert.Equal(game, _harness.SnapshotGame());
            }

            Assert.Equal(others, OtherOwnedFiles());
            Assert.Equal(outside, InstallerHarness.Snapshot(_outside));
            Assert.Equivalent(records, _harness.Store.LoadTarget(_harness.TargetId), strict: true);
            _harness.AssertWorkspaceClean();
        }
    }

    [Fact]
    public async Task ACleanupThatFailsAfterTheRepairCommitIsFlaggedAndRecoverNowFinishesIt()
    {
        await InstallAsync();
        var installed = Hashes();
        File.Delete(_harness.PluginPath(Dll));
        string? foreign = null;
        // After the repair transaction has committed, something puts a file into its transaction folder.
        var observer = new CheckpointAction(InstallationCheckpointKind.Committed, point =>
        {
            foreign = Path.Combine(BatchFixtures.TransactionDirectory(_harness, point.TransactionId), "foreign.txt");
            File.WriteAllText(foreign, "preserve");
        });

        var repair = RepairDirectly(observer);

        // The repair is done and says, as a flag and not only as text, that its cleanup is pending.
        Assert.Equal(InstallationOutcome.Succeeded, repair.Outcome);
        Assert.True(repair.CleanupPending);
        Assert.Equal([new InstalledMod(InstallerHarness.ModId, "1.0.0", _package.Sha256)], _harness.Store.LoadTarget(_harness.TargetId).Mods);
        Assert.Equal(installed, Hashes());
        Assert.Equal("preserve", File.ReadAllText(foreign!));

        // O7: the service reports the recorded change, read-only; "Recover now" refuses while the
        // cleanup cannot finish, and the foreign file stays.
        var ct = TestContext.Current.CancellationToken;
        var unfinished = _harness.Store.LoadUnfinishedTransactions(_harness.TargetId);
        Assert.Equal(
            InstallationRecoveryState.InterruptedChangeRecorded,
            await _mods.CheckRecoveryAsync(InstallerHarness.GameId, _harness.GameRoot, ct));
        Assert.Equivalent(unfinished, _harness.Store.LoadUnfinishedTransactions(_harness.TargetId), strict: true);
        Assert.Equal(VerificationStatus.RecoveryPending, (await VerifyAsync()).Status);
        Assert.Equal(
            InstallationOutcome.RecoveryRequired,
            (await _mods.RecoverAsync(InstallerHarness.GameId, _harness.GameRoot, ct)).Outcome);
        Assert.Equal("preserve", File.ReadAllText(foreign!));

        // Once the foreign file is gone, "Recover now" finishes the cleanup and nothing is recorded any more.
        File.Delete(foreign!);
        Assert.Equal(
            InstallationOutcome.Succeeded,
            (await _mods.RecoverAsync(InstallerHarness.GameId, _harness.GameRoot, ct)).Outcome);
        Assert.Equal(
            InstallationRecoveryState.NothingRecorded,
            await _mods.CheckRecoveryAsync(InstallerHarness.GameId, _harness.GameRoot, ct));
        AssertRecordsMatchThePackage();
        Assert.Equal(installed, Hashes());
        _harness.AssertWorkspaceClean();
    }

    [Fact]
    public void ARepairTransactionThatRollsBackRestoresTheFilesAndKeepsTheRecordOfTheAbsentFile()
    {
        InstallDirectly();
        File.Delete(_harness.PluginPath(Dll));
        var game = _harness.SnapshotGame();
        var records = _harness.Store.LoadTarget(_harness.TargetId);
        // The first remaining file is already in the backup area when the second step fails.
        var fault = new CheckpointAction(
            InstallationCheckpointKind.OperationStarted,
            _ => throw new IOException("Injected failure in the middle of the repair."),
            sequence: 2);

        var result = RepairDirectly(fault);

        Assert.Equal(InstallationOutcome.RolledBack, result.Outcome);
        Assert.Contains(fault.Seen, checkpoint => checkpoint.Kind == InstallationCheckpointKind.OperationApplied && checkpoint.Sequence == 1);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equivalent(records, _harness.Store.LoadTarget(_harness.TargetId), strict: true);
        Assert.Contains(_harness.Store.LoadTarget(_harness.TargetId).Files, file => file.Path == Dll);
        _harness.AssertWorkspaceClean();
    }

    // Review findings of 2026-11-28 ...................................................

    [Theory]
    [InlineData("package-corrupted")]
    [InlineData("package-deleted")]
    [InlineData("manifest-required-game-missing")]
    [InlineData("loader-outside-constraint")]
    [InlineData("catalog-swapped-during-download")]
    [InlineData("catalog-moved-during-download")]
    public async Task ARepairThatCannotWorkNeverStartsItsTransaction(string scenario)
    {
        switch (scenario)
        {
            case "manifest-required-game-missing":
                // Only the package's manifest names the required game; the catalog release does not.
                UsePackage(manifest => manifest["requiredGameIds"] = new JsonArray("cloverpit"));
                break;
            case "loader-outside-constraint":
                UsePackage(manifest => manifest["requirements"] = new JsonArray(
                    new JsonObject { ["id"] = "bepinex", ["versionConstraint"] = ">=5.4.21" }));
                break;
        }

        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        switch (scenario)
        {
            case "package-corrupted":
                // The download is still listed as completed; the cached file no longer has the signed bytes.
                var bytes = File.ReadAllBytes(_package.Path);
                Array.Reverse(bytes);
                File.WriteAllBytes(_package.Path, bytes);
                break;
            case "package-deleted":
                File.Delete(_package.Path);
                break;
            case "manifest-required-game-missing":
                _detector.Missing.Add("cloverpit");
                break;
            case "loader-outside-constraint":
                // The user's own loader was replaced by an older one; it is still an external BepInEx 5.
                File.WriteAllBytes(
                    Path.Combine(_harness.GameRoot, "BepInEx", "core", "BepInEx.dll"),
                    InstallerHarness.CreateAssembly("BepInEx", new Version(5, 4, 10, 0)));
                break;
            case "catalog-swapped-during-download":
                // The package is not in this session; while it downloads, the catalog is replaced by
                // one that lists the same version with other bytes.
                var installed = _package;
                var other = _harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version2());
                _queue.Clear();
                _queue.Downloader = _ =>
                {
                    _catalog.List(other);
                    return installed.Path;
                };
                break;
            default:
                // While the package downloads, the catalog lists the same package at another address:
                // the finished download is no longer the download of the listed release.
                var same = _package;
                _queue.Clear();
                _queue.Downloader = _ =>
                {
                    _catalog.List(same, packageUri: new Uri("https://catalog.example.test/moved/sample.umod"));
                    return same.Path;
                };
                break;
        }

        var game = _harness.SnapshotGame();
        var records = _harness.Store.LoadTarget(_harness.TargetId);
        var transactions = _store.CreatedTransactions;

        var result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome);
        switch (scenario)
        {
            case "catalog-swapped-during-download":
                Assert.Equal(ModRepairAvailability.PackageDiffers, result.Availability);
                Assert.Equal(0, _hooked.CheckCalls);
                break;
            case "catalog-moved-during-download":
                Assert.Equal(ModRepairAvailability.CatalogChanged, result.Availability);
                Assert.Equal(0, _hooked.CheckCalls);
                break;
            default:
                // Found by the advance check of the repair transaction, which says why.
                Assert.Equal(ModRepairAvailability.ReinstallWouldFail, result.Availability);
                Assert.Equal(InstallationOutcome.Rejected, result.Preflight!.Outcome);
                Assert.Equal(1, _hooked.CheckCalls);
                break;
        }

        // Nothing was changed: no transaction, the mod is still recorded, every file is where it was.
        Assert.Equal(0, _hooked.ApplyCalls);
        Assert.Equal(transactions, _store.CreatedTransactions);
        Assert.False(result.GameWasChanged);
        Assert.Null(result.Batch);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equivalent(records, _harness.Store.LoadTarget(_harness.TargetId), strict: true);
        Assert.Equal("1.0.0", Assert.Single(_harness.Store.LoadTarget(_harness.TargetId).Mods).Version);
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
    }

    [Fact]
    public async Task AVersionThatAnotherProgramInstallsBeforeTheTransactionIsNotDowngraded()
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        var newer = _harness.Package("1.1.0", BepInExInstallerLifecycleTests.Version2());
        // After the repair's advance check, a second installer handle repairs the mod and updates it.
        _hooked.BeforeApply = () =>
        {
            if (_hooked.ApplyCalls == 1)
            {
                Assert.Equal(InstallationOutcome.Succeeded, RepairDirectly().Outcome);
                Assert.Equal(
                    InstallationOutcome.Succeeded,
                    _harness.Installer().Install(_harness.Request(newer), TestContext.Current.CancellationToken).Outcome);
            }
        };

        var result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        // The records no longer list the confirmed release: the transaction changes nothing.
        Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome);
        Assert.Equal(ModRepairAvailability.InstalledVersionChanged, result.Availability);
        Assert.Equal(InstallationOutcome.PlanChanged, result.Batch!.Outcome);
        Assert.False(result.GameWasChanged);
        Assert.Null(result.After);
        // The newer version stays exactly as the other program installed it.
        Assert.Equal(
            [new InstalledMod(InstallerHarness.ModId, "1.1.0", newer.Sha256)],
            _harness.Store.LoadTarget(_harness.TargetId).Mods);
        Assert.Equal(BepInExInstallerLifecycleTests.SampleV2, File.ReadAllBytes(_harness.PluginPath(Dll)));
        Assert.True(File.Exists(_harness.PluginPath("SampleMod/extra/New.dll")));
        _harness.AssertWorkspaceClean();
    }

    [Fact]
    public async Task AFailingInstalledStateListenerNeitherTurnsACompletedChangeIntoARefusalNorEndsARepair()
    {
        var notifications = 0;
        _mods.InstalledStateChanged += (_, _) =>
        {
            notifications++;
            throw new InvalidOperationException("listener");
        };

        // The installation is done and recorded; the listener's failure is not reported as "no files were changed".
        await InstallAsync();
        Assert.Equal(1, notifications);
        Assert.Equal("1.0.0", Assert.Single(_harness.Store.LoadTarget(_harness.TargetId).Mods).Version);

        // A repair gets through its transaction although the listener fails after it.
        var installed = Hashes();
        File.Delete(_harness.PluginPath(Dll));
        var result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);
        Assert.Equal(ModRepairOutcome.Repaired, result.Outcome);
        Assert.Equal(2, notifications);
        Assert.Equal(installed, Hashes());

        var uninstall = await _mods.UninstallAsync(
            new ModUninstallCommand(InstallerHarness.GameId, _harness.GameRoot, InstallerHarness.ModId),
            TestContext.Current.CancellationToken);
        Assert.Equal(InstallationOutcome.Succeeded, uninstall.Outcome);
        Assert.Equal(3, notifications);
        Assert.Empty(_harness.Store.LoadTarget(_harness.TargetId).Mods);
    }

    [Fact]
    public async Task AGameThatIsBusyForAMomentDoesNotEndTheRepair()
    {
        await InstallAsync();
        var installed = Hashes();
        File.Delete(_harness.PluginPath(Dll));
        // Something holds the game's lock when the transaction starts, and lets go shortly after.
        _hooked.BeforeApply = () =>
        {
            if (_hooked.ApplyCalls == 1)
            {
                var held = _harness.Store.AcquireTargetLock(_harness.TargetId);
                _ = Task.Delay(150).ContinueWith(_ => held.Dispose(), TaskScheduler.Default);
            }
        };

        var result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.Repaired, result.Outcome);
        Assert.True(_hooked.ApplyCalls > 1, "The busy transaction was not tried again.");
        Assert.Equal(installed, Hashes());
        AssertRecordsMatchThePackage();
    }

    [Fact]
    public async Task ARepairConfirmedForOneVersionNeverTouchesAnother()
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        var confirmed = Command();
        Assert.True((await _repair.CheckAsync(confirmed, await VerifyAsync(), TestContext.Current.CancellationToken)).IsAvailable);

        // Before the repair starts, something else replaces the mod by a newer version, which then loses a file too.
        var newer = _harness.Package("1.1.0", BepInExInstallerLifecycleTests.Version2());
        Assert.Equal(InstallationOutcome.Succeeded, RepairDirectly().Outcome);
        Assert.Equal(
            InstallationOutcome.Succeeded,
            _harness.Installer().Uninstall(
                new ModUninstallationRequest(InstallerHarness.GameId, _harness.GameRoot, InstallerHarness.ModId),
                TestContext.Current.CancellationToken).Outcome);
        Assert.Equal(InstallationOutcome.Succeeded, _harness.Install(newer).Outcome);
        File.Delete(_harness.PluginPath("SampleMod/extra/New.dll"));
        var game = _harness.SnapshotGame();
        var records = _harness.Store.LoadTarget(_harness.TargetId);

        var result = await _repair.RepairAsync(confirmed, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome);
        Assert.Equal(ModRepairAvailability.InstalledVersionChanged, result.Availability);
        Assert.Equal(0, _hooked.CheckCalls);
        Assert.Equal(0, _hooked.ApplyCalls);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equivalent(records, _harness.Store.LoadTarget(_harness.TargetId), strict: true);
    }

    [Fact]
    public async Task TheAdvanceCheckOfAnInstallationPassesForADamagedModAndChangesNothing()
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        File.WriteAllText(_harness.PluginPath(Readme), "edited by the user");
        var game = _harness.SnapshotGame();
        var times = WriteTimes();
        var records = _harness.Store.LoadTarget(_harness.TargetId);
        var workspace = Directory.EnumerateFileSystemEntries(_harness.Workspace, "*", SearchOption.AllDirectories).Order().ToList();
        var transactions = _store.CreatedTransactions;
        _workspaces.Calls = 0;
        var command = new ModInstallCommand(
            InstallerHarness.GameId, _harness.GameRoot, InstallerHarness.ModId, "1.0.0", _queue.GetItems().Single().Id)
        {
            RequireNotInstalled = true,
            AcknowledgedPackageSha256 = _package.Sha256
        };

        var check = await _mods.CheckInstallAsync(command, TestContext.Current.CancellationToken);

        // The mod's own files, present, changed or absent, are the uninstall's business, not a conflict.
        Assert.Equal(InstallationOutcome.Succeeded, check.Outcome);
        Assert.Empty(check.Conflicts);
        // It created no workspace, no transaction and no file, and it changed no record and no time stamp.
        Assert.Equal(0, _workspaces.Calls);
        Assert.Equal(transactions, _store.CreatedTransactions);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equal(times, WriteTimes());
        Assert.Equivalent(records, _harness.Store.LoadTarget(_harness.TargetId), strict: true);
        Assert.Equal(
            workspace,
            Directory.EnumerateFileSystemEntries(_harness.Workspace, "*", SearchOption.AllDirectories).Order());
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));

        // A real installation of an installed mod is refused when the command says the mod must not be recorded.
        File.Delete(_harness.PluginPath(Readme));
        var install = await _mods.InstallAsync(command, TestContext.Current.CancellationToken);
        Assert.Equal(InstallationOutcome.Rejected, install.Outcome);
        Assert.Contains("already installed", install.Message, StringComparison.Ordinal);
        Assert.Equivalent(records, _harness.Store.LoadTarget(_harness.TargetId), strict: true);
    }

    [Fact]
    public async Task TheAdvanceCheckRefusesWhatTheInstallationWouldRefuse()
    {
        await InstallAsync();
        var download = _queue.GetItems().Single().Id;
        ModInstallCommand Install() => new(InstallerHarness.GameId, _harness.GameRoot, InstallerHarness.ModId, "1.0.0", download);
        var game = _harness.SnapshotGame();

        // An interrupted operation is reported, never recovered by a check.
        var transaction = _harness.Store.CreateTransaction(
            _harness.TargetId, InstallerHarness.ModId, InstallationTransactionKind.Uninstall, "1.0.0", null, []);
        var interrupted = await _mods.CheckInstallAsync(Install(), TestContext.Current.CancellationToken);
        Assert.Equal(InstallationOutcome.RecoveryRequired, interrupted.Outcome);
        Assert.Equal(InstallationTransactionState.Preparing, Assert.Single(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId)).State);
        _harness.Store.SetTransactionState(transaction, InstallationTransactionState.RolledBack);

        // The game is in use.
        InstallationResult busy;
        using (_harness.Store.AcquireTargetLock(_harness.TargetId))
        {
            busy = await _mods.CheckInstallAsync(Install(), TestContext.Current.CancellationToken);
        }

        Assert.Equal(InstallationOutcome.Busy, busy.Outcome);

        // A file of another origin where the release would place a new file would stop the install;
        // here every destination is the mod's own, so a foreign folder at one of them is what remains to refuse.
        File.Delete(_harness.PluginPath(Readme));
        Directory.CreateDirectory(_harness.PluginPath(Readme));
        var blocked = await _mods.CheckInstallAsync(Install(), TestContext.Current.CancellationToken);
        Assert.Equal(InstallationOutcome.Conflict, blocked.Outcome);
        Assert.Equal(
            [new InstallationConflict(Readme, InstallationConflictKind.UnexpectedDirectory)],
            blocked.Conflicts);
        Directory.Delete(_harness.PluginPath(Readme));

        // An unsigned catalog grants nothing, also in advance.
        _catalog.Trust = CatalogTrust.Unsigned;
        var unsigned = await _mods.CheckInstallAsync(Install(), TestContext.Current.CancellationToken);
        Assert.Equal(InstallationOutcome.Rejected, unsigned.Outcome);
        Assert.Equal(
            game.Where(entry => !entry.Key.EndsWith("readme.txt", StringComparison.Ordinal)),
            _harness.SnapshotGame().Where(entry => !entry.Key.EndsWith("readme.txt", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task VerifyingAndCheckingADamagedModCreatesNoWorkspaceAndContactsNoCatalog()
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        var absentWorkspace = Path.Combine(_harness.Root, "no-workspace-here");
        var verification = new BepInExVerificationService(
            () => _store, () => _harness.Store, _fileSystem, _games, _ => absentWorkspace, _log);
        _workspaces.Calls = 0;
        _catalog.LoadCalls = 0;
        var game = _harness.SnapshotGame();

        var report = await verification.VerifyModAsync(
            new ModVerificationCommand(InstallerHarness.GameId, _harness.GameRoot, InstallerHarness.ModId),
            TestContext.Current.CancellationToken);
        var offer = await _repair.CheckAsync(Command(), report, TestContext.Current.CancellationToken);

        // "Verify files" on a damaged mod: the workspace provider (which creates the folder) is never
        // asked, and the catalog source is never contacted.
        Assert.Equal(VerificationStatus.Damaged, report.Status);
        Assert.Equal(ModRepairAvailability.Available, offer.Availability);
        Assert.Equal(0, _workspaces.Calls);
        Assert.Equal(0, _catalog.LoadCalls);
        Assert.False(Directory.Exists(absentWorkspace));
        Assert.Equal(game, _harness.SnapshotGame());

        // A session that has not loaded a catalog yet gets no offer, and the check does not load one.
        _catalog.Loaded = false;
        var withoutCatalog = await _repair.CheckAsync(Command(), report, TestContext.Current.CancellationToken);
        Assert.Equal(ModRepairAvailability.SignedCatalogRequired, withoutCatalog.Availability);
        Assert.Equal(0, _catalog.LoadCalls);
        Assert.Equal(0, _workspaces.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFileThatAppearsWhereAnAbsentFileIsPlacedAgainRollsTheRepairBack(bool folderWasAbsentToo)
    {
        InstallDirectly();
        var path = folderWasAbsentToo ? Settings : Dll;
        if (folderWasAbsentToo)
        {
            Directory.Delete(_harness.PluginPath("SampleMod/config"), recursive: true);
        }
        else
        {
            File.Delete(_harness.PluginPath(Dll));
        }

        var records = _harness.Store.LoadTarget(_harness.TargetId);
        var others = _harness.SnapshotGame();
        // The remaining files are already in the backup area when something is put at the absent
        // path, just before the repair would place the file there again.
        var appear = new CheckpointAction(InstallationCheckpointKind.OperationStarted, point =>
        {
            if (point.OperationKind == InstallationOperationKind.PlaceFile
                && _harness.Store.LoadUnfinishedTransactions(_harness.TargetId).Single().Operations
                    .Single(item => item.Sequence == point.Sequence).Path == path)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_harness.PluginPath(path))!);
                File.WriteAllText(_harness.PluginPath(path), "put there during the repair");
            }
        }, once: false);

        var result = RepairDirectly(appear);

        // The file that is there now is never replaced, and the record of the absent file stays.
        Assert.Equal(InstallationOutcome.RolledBack, result.Outcome);
        Assert.Equivalent(records, _harness.Store.LoadTarget(_harness.TargetId), strict: true);
        Assert.Equal("put there during the repair", File.ReadAllText(_harness.PluginPath(path)));
        var game = _harness.SnapshotGame();
        foreach (var (entryPath, entry) in others)
        {
            Assert.Equal(entry, game[entryPath]);
        }

        _harness.AssertWorkspaceClean();
    }

    // Helpers .........................................................................

    /// <summary>Replaces the sample release by one whose manifest is edited; call before installing.</summary>
    private void UsePackage(Action<JsonObject> editManifest)
    {
        _package = _harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1(), editManifest);
        _catalog.List(_package);
    }

    /// <summary>The repair of the sample as it was installed: version 1.0.0 with the installed package's hash.</summary>
    // Repair note (UML-F5a) ...........................................................

    [Fact]
    public async Task TheRepairNoteIsHeldWhileTheTransactionRunsAndRemovedAfterTheFinalCheck()
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        var gameBefore = Directory.EnumerateFiles(_harness.GameRoot, "*", SearchOption.AllDirectories).Order().ToList();
        var noteExisted = false;
        IReadOnlyList<InterruptedRepair>? seenByAnotherWindow = null;
        _hooked.BeforeApply = () =>
        {
            // When the transaction starts: the note is on disk, and a launcher started now sees it
            // as held by a running repair, not as interrupted.
            noteExisted = File.Exists(NotePath());
            seenByAnotherWindow = NewRecordStore().FindInterrupted(InstallerHarness.GameId).Repairs;
        };

        var result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.Repaired, result.Outcome);
        Assert.False(result.RecordLeft);
        Assert.True(noteExisted);
        Assert.NotNull(seenByAnotherWindow);
        Assert.Empty(seenByAnotherWindow);
        Assert.False(File.Exists(NotePath()));
        Assert.Empty(NewRecordStore().FindInterrupted(InstallerHarness.GameId).Repairs);
        // The note is never in the game folder: the folder holds the same names as before the deletion, plus the restored file.
        Assert.Equal(
            gameBefore.Append(_harness.PluginPath(Dll)).Order(),
            Directory.EnumerateFiles(_harness.GameRoot, "*", SearchOption.AllDirectories).Order());
    }

    [Fact]
    public async Task ARepairThatEndsWhileItRunsLeavesAOneTransactionNoteThatTheNextStartReportsUntilItIsDismissed()
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        // The launcher ends as the transaction starts, and the note is released without being
        // removed, as the end of the process releases it.
        _records.Abandon = true;
        _hooked.BeforeApply = () => throw new IOException("The launcher ends here.");

        var result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.RepairFailed, result.Outcome);
        Assert.Equal(typeof(IOException).FullName, result.ExceptionType);
        Assert.True(File.Exists(NotePath()));

        // The next start: a new store over the same folder finds the note, nobody holds it.
        var later = NewRecordStore();
        var interrupted = Assert.Single(later.FindInterrupted(InstallerHarness.GameId).Repairs);
        var record = Assert.IsType<RepairRecord>(interrupted.Record);
        Assert.Equal(
            (InstallerHarness.GameId, InstallerHarness.ModId, "1.0.0", _package.Sha256),
            (record.GameId, record.ModId, record.Version, record.PackageSha256));
        // Format 2 (O6): the note says the repair was one transaction.
        Assert.True(record.IsOneTransaction);
        Assert.Empty(later.FindInterrupted("skul").Repairs);
        // What the notice's "Verify files" shows: one transaction never leaves the mod uninstalled;
        // it is still installed and damaged as before, and nothing is recorded as unfinished.
        Assert.Equal(VerificationStatus.Damaged, (await VerifyAsync()).Status);
        Assert.Equal(
            InstallationRecoveryState.NothingRecorded,
            await _mods.CheckRecoveryAsync(InstallerHarness.GameId, _harness.GameRoot, TestContext.Current.CancellationToken));
        AssertUnownedFilesUntouched();

        Assert.True(later.Dismiss(InstallerHarness.GameId, interrupted));
        Assert.False(File.Exists(NotePath()));
        Assert.Empty(NewRecordStore().FindInterrupted(InstallerHarness.GameId).Repairs);
    }

    [Fact]
    public async Task ANoteThatCannotBeWrittenStopsTheRepairBeforeTheTransaction()
    {
        await InstallAsync();
        File.Delete(_harness.PluginPath(Dll));
        var damaged = Hashes();
        // A file where the notes folder belongs: the note cannot be written.
        Directory.CreateDirectory(Path.GetDirectoryName(_repairsDirectory)!);
        File.WriteAllText(_repairsDirectory, "not a folder");

        var result = await _repair.RepairAsync(Command(), null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome);
        Assert.Equal(ModRepairAvailability.RecordUnavailable, result.Availability);
        Assert.Equal(0, _hooked.ApplyCalls);
        Assert.Equal(damaged, Hashes());
        Assert.Equal("not a folder", File.ReadAllText(_repairsDirectory));
    }

    private ModRepairCommand Command() =>
        new(InstallerHarness.GameId, _harness.GameRoot, InstallerHarness.ModId, "1.0.0", _package.Sha256);

    /// <summary>A store over the same folder, as a launcher started later would open it.</summary>
    private FileRepairRecordStore NewRecordStore() =>
        new(_repairsDirectory, _fileSystem, new RecordingLogger<FileRepairRecordStore>());

    private string NotePath() => Path.Combine(
        _repairsDirectory, FileRepairRecordStore.NameFor(InstallerHarness.GameId, InstallerHarness.ModId));

    private Task<InstallationVerificationReport> VerifyAsync() => _verification.VerifyModAsync(
        new ModVerificationCommand(InstallerHarness.GameId, _harness.GameRoot, InstallerHarness.ModId),
        TestContext.Current.CancellationToken);

    /// <summary>Installs the sample through the real service: signed catalog, completed download, eligibility.</summary>
    private async Task InstallAsync()
    {
        var download = _queue.AddCompleted(_catalog.Request, _package.Path);
        var result = await _mods.InstallAsync(
            new ModInstallCommand(InstallerHarness.GameId, _harness.GameRoot, InstallerHarness.ModId, "1.0.0", download.Id)
            {
                AcknowledgedPackageSha256 = _package.Sha256
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        _log.Lines.Clear();
    }

    private void InstallDirectly() =>
        Assert.Equal(InstallationOutcome.Succeeded, _harness.Install(_package).Outcome);

    /// <summary>The repair transaction of the installed sample, straight on the installer: one batch with one repair entry.</summary>
    private InstallationResult RepairDirectly(IInstallationCheckpointObserver? observer = null) =>
        _harness.Installer(observer).ApplyBatch(
            new ModBatchRequest(InstallerHarness.GameId, _harness.GameRoot, [BatchFixtures.Repair(_package)]),
            TestContext.Current.CancellationToken);

    /// <summary>Every entry of the game with its kind and content hash, without file identities.</summary>
    private SortedDictionary<string, (string Kind, string? Sha256)> Hashes()
    {
        var result = new SortedDictionary<string, (string, string?)>(StringComparer.Ordinal);
        foreach (var (path, entry) in _harness.SnapshotGame())
        {
            result.Add(path, (entry.Kind, entry.Sha256));
        }

        return result;
    }

    /// <summary>The owned files other than the assembly, with their content, where they still exist as files.</summary>
    private Dictionary<string, string> OtherOwnedFiles() =>
        new[] { Settings, Readme }
            .Where(path => File.Exists(_harness.PluginPath(path)))
            .ToDictionary(path => path, path => InstallerHarness.Sha256(File.ReadAllBytes(_harness.PluginPath(path))), StringComparer.Ordinal);

    private Dictionary<string, DateTime> WriteTimes() =>
        Directory.EnumerateFileSystemEntries(_harness.GameRoot, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, path => File.GetLastWriteTimeUtc(path), StringComparer.Ordinal);

    private void AssertRecordsMatchThePackage()
    {
        var target = _harness.Store.LoadTarget(_harness.TargetId);
        Assert.Equal([new InstalledMod(InstallerHarness.ModId, "1.0.0", _package.Sha256)], target.Mods);
        var game = _harness.SnapshotGame();
        Assert.Equal([Settings, Readme, Dll], target.Files.Select(file => file.Path).Order(StringComparer.OrdinalIgnoreCase));
        foreach (var file in target.Files)
        {
            Assert.Equal(game["BepInEx/plugins/" + file.Path].Id, file.ObjectId);
            Assert.Equal(game["BepInEx/plugins/" + file.Path].Sha256, file.Sha256);
        }

        Assert.Equal(["SampleMod", "SampleMod/config"], target.Directories.Select(directory => directory.Path).Order(StringComparer.Ordinal));
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
    }

    private void AssertUnownedFilesUntouched()
    {
        var game = _harness.SnapshotGame();
        foreach (var (path, entry) in _beforeInstall)
        {
            Assert.Equal(entry, game[path]);
        }

        Assert.Equal("outside the game", File.ReadAllText(Path.Combine(_outside, "sentinel.txt")));
    }

    private sealed class StepRecorder(List<ModRepairStep> steps, Action<ModRepairStep>? onStep = null) : IProgress<ModRepairStep>
    {
        public void Report(ModRepairStep value)
        {
            steps.Add(value);
            onStep?.Invoke(value);
        }
    }

    /// <summary>
    /// The real note store; with <see cref="Abandon"/> a repair's note is released without being
    /// removed, which is what the end of the launcher process does to it.
    /// </summary>
    private sealed class AbandoningRecords(IRepairRecordStore inner) : IRepairRecordStore
    {
        public bool Abandon { get; set; }

        public IRepairRecordScope? Begin(RepairRecord record) =>
            inner.Begin(record) is not { } scope ? null : Abandon ? new Abandoned(scope) : scope;

        public InterruptedRepairScan FindInterrupted(string gameId) => inner.FindInterrupted(gameId);

        public bool IsRunningElsewhere(string gameId) => inner.IsRunningElsewhere(gameId);

        public bool Dismiss(string gameId, InterruptedRepair shown) => inner.Dismiss(gameId, shown);

        private sealed class Abandoned(IRepairRecordScope scope) : IRepairRecordScope
        {
            public void Complete()
            {
            }

            public void Dispose() => scope.Dispose();
        }
    }

    /// <summary>
    /// The real installation service with a hook before each batch transaction and call counts. A
    /// repair is one batch transaction: its single-mod install and uninstall are counted so that a
    /// test can show they are never called.
    /// </summary>
    private sealed class HookedInstallationService(IModInstallationService inner) : IModInstallationService
    {
        public event EventHandler? InstalledStateChanged
        {
            add => inner.InstalledStateChanged += value;
            remove => inner.InstalledStateChanged -= value;
        }

        public Action? BeforeApply { get; set; }

        public int UninstallCalls { get; private set; }

        public int InstallCalls { get; private set; }

        /// <summary>Advance checks of a batch.</summary>
        public int CheckCalls { get; private set; }

        public int ApplyCalls { get; private set; }

        public bool SupportsGame(string gameId) => inner.SupportsGame(gameId);

        public Task<InstallationResult> CheckBatchAsync(ModBatchCommand command, CancellationToken cancellationToken)
        {
            CheckCalls++;
            return inner.CheckBatchAsync(command, cancellationToken);
        }

        public Task<InstallationResult> ApplyBatchAsync(ModBatchCommand command, CancellationToken cancellationToken)
        {
            ApplyCalls++;
            BeforeApply?.Invoke();
            return inner.ApplyBatchAsync(command, cancellationToken);
        }

        public Task<InstallationResult> CheckInstallAsync(ModInstallCommand command, CancellationToken cancellationToken) =>
            inner.CheckInstallAsync(command, cancellationToken);

        public Task<InstallationResult> InstallAsync(ModInstallCommand command, CancellationToken cancellationToken)
        {
            InstallCalls++;
            return inner.InstallAsync(command, cancellationToken);
        }

        public Task<InstallationResult> UninstallAsync(ModUninstallCommand command, CancellationToken cancellationToken)
        {
            UninstallCalls++;
            return inner.UninstallAsync(command, cancellationToken);
        }
    }

    /// <summary>The real store; a test can make the next commits fail after the files have been moved.</summary>
    private sealed class FaultingStore(SqliteInstallationStore inner) : IInstallationStore
    {
        public int FailCommits { get; set; }

        public int FailedCommits { get; private set; }

        public int CreatedTransactions { get; private set; }

        public IDisposable AcquireTargetLock(string targetId) => inner.AcquireTargetLock(targetId);

        public InstallationTargetState LoadTarget(string targetId) => inner.LoadTarget(targetId);

        public IReadOnlyList<InstallationTransaction> LoadUnfinishedTransactions(string targetId) =>
            inner.LoadUnfinishedTransactions(targetId);

        public long CreateTransaction(
            string targetId,
            string modId,
            InstallationTransactionKind kind,
            string? fromVersion,
            string? toVersion,
            IReadOnlyList<InstallationOperation> operations)
        {
            CreatedTransactions++;
            return inner.CreateTransaction(targetId, modId, kind, fromVersion, toVersion, operations);
        }

        public void SetTransactionState(long transactionId, InstallationTransactionState state) =>
            inner.SetTransactionState(transactionId, state);

        public void SetOperation(long transactionId, int sequence, InstallationOperationStatus status, string? objectId) =>
            inner.SetOperation(transactionId, sequence, status, objectId);

        public void Commit(long transactionId, InstallationCommit commit)
        {
            if (FailCommits > 0)
            {
                FailCommits--;
                FailedCommits++;
                throw new IOException("Injected failure while committing.");
            }

            inner.Commit(transactionId, commit);
        }

        public long CreateBatchTransaction(
            string targetId,
            IReadOnlyList<BatchTransactionMod> mods,
            IReadOnlyList<InstallationOperation> operations)
        {
            CreatedTransactions++;
            return inner.CreateBatchTransaction(targetId, mods, operations);
        }

        public void CommitBatch(long transactionId, BatchCommit commit)
        {
            if (FailCommits > 0)
            {
                FailCommits--;
                FailedCommits++;
                throw new IOException("Injected failure while committing.");
            }

            inner.CommitBatch(transactionId, commit);
        }

        public void RemoveCreatedDirectory(string targetId, string path, InstallationPathBase pathBase) => inner.RemoveCreatedDirectory(targetId, path, pathBase);
    }

    private sealed class ScriptedCatalog : ICatalogService
    {
        private CatalogSnapshot? _snapshot;

        public CatalogTrust Trust { get; set; } = CatalogTrust.Signed;

        public bool Fails { get; set; }

        /// <summary>False for a session that has not loaded the catalog yet.</summary>
        public bool Loaded { get; set; } = true;

        /// <summary>How often the source was asked; a check must never do that.</summary>
        public int LoadCalls { get; set; }

        /// <summary>What the session has already loaded; reading it asks the source nothing.</summary>
        public CatalogLoadResult? LoadedResult => Fails
            ? throw new InvalidOperationException("The catalog cannot be read.")
            : Loaded ? CatalogLoadResult.Loaded(_snapshot!, DateTimeOffset.UtcNow, Trust) : null;

        /// <summary>The download request of the listed release.</summary>
        public PackageDownloadRequest Request { get; private set; } = null!;

        public CatalogSourceInfo Source { get; } = new(CatalogSourceKind.Remote, "catalog.example.test");

        public void List(
            TestPackage package,
            CompatibilityStatus compatibility = CompatibilityStatus.Verified,
            string supportedGame = InstallerHarness.GameId,
            Uri? packageUri = null)
        {
            var now = DateTimeOffset.UtcNow;
            var release = new ModRelease(
                SemanticVersion.Parse(package.Version),
                now,
                packageUri ?? new Uri("https://catalog.example.test/packages/sample.umod"),
                package.Sha256,
                package.Size,
                string.Empty,
                [new GameCompatibility(supportedGame, compatibility, VersionConstraint.Any)],
                []);
            var mod = new CatalogMod(
                package.ModId, "Sample Mod", "A harmless test package.", "Test Publisher", [supportedGame], release.Version, [release]);
            _snapshot = new CatalogSnapshot(1, 1, now, [], [mod]);
            Request = PackageDownloadRequest.FromRelease(mod.Id, release);
        }

        public Task<CatalogLoadResult> LoadAsync(bool refresh, CancellationToken cancellationToken)
        {
            LoadCalls++;
            Assert.False(refresh, "A repair must use the catalog this session already trusts.");
            if (Fails)
            {
                throw new InvalidOperationException("The catalog cannot be read.");
            }

            return Task.FromResult(CatalogLoadResult.Loaded(_snapshot!, DateTimeOffset.UtcNow, Trust));
        }
    }

    /// <summary>A session download list. A queued item finishes on another thread, as in the real queue.</summary>
    private sealed class ScriptedDownloadQueue : IDownloadQueue
    {
        private readonly Lock _sync = new();
        private readonly List<DownloadSnapshot> _items = [];

        public event EventHandler<DownloadQueueChangedEventArgs>? Changed;

        /// <summary>Returns the package path of a finished download, or null for a failed one (the default).</summary>
        public Func<PackageDownloadRequest, string?> Downloader { get; set; } = _ => null;

        /// <summary>When set, a queued download stays in flight for ever.</summary>
        public bool NeverFinishes { get; set; }

        public Action? Downloaded { get; set; }

        public int EnqueueCalls { get; private set; }

        public void Clear()
        {
            lock (_sync)
            {
                _items.Clear();
            }
        }

        public DownloadSnapshot AddCompleted(PackageDownloadRequest request, string path)
        {
            var item = new DownloadSnapshot(
                Guid.NewGuid(),
                request,
                "Sample Mod",
                DownloadState.Completed,
                request.PackageSizeBytes,
                request.PackageSizeBytes,
                DownloadFailureKind.None,
                FromCache: true,
                path);
            lock (_sync)
            {
                _items.RemoveAll(existing => existing.Request == request);
                _items.Add(item);
            }

            return item;
        }

        public IReadOnlyList<DownloadSnapshot> GetItems()
        {
            lock (_sync)
            {
                return [.. _items];
            }
        }

        public DownloadSnapshot Enqueue(PackageDownloadRequest request, string displayName)
        {
            DownloadSnapshot queued;
            lock (_sync)
            {
                EnqueueCalls++;
                if (_items.Find(existing => existing.Request == request) is { } existing)
                {
                    return existing;
                }

                queued = new DownloadSnapshot(
                    Guid.NewGuid(), request, displayName, DownloadState.Downloading, 0, request.PackageSizeBytes,
                    DownloadFailureKind.None, FromCache: false, PackagePath: null);
                _items.Add(queued);
            }

            if (!NeverFinishes)
            {
                var downloader = Downloader;
                _ = Task.Run(() =>
                {
                    var path = downloader(request);
                    var finished = path is null
                        ? queued with { State = DownloadState.Failed, Failure = DownloadFailureKind.Network }
                        : queued with { State = DownloadState.Completed, BytesReceived = request.PackageSizeBytes, PackagePath = path };
                    lock (_sync)
                    {
                        _items[_items.FindIndex(item => item.Id == queued.Id)] = finished;
                        Downloaded?.Invoke();
                        Changed?.Invoke(this, new DownloadQueueChangedEventArgs(finished, removed: false));
                    }
                });
            }

            return queued;
        }

        public bool Cancel(Guid id) => false;

        public bool Retry(Guid id) => false;

        public bool Remove(Guid id) => false;
    }

    private sealed class SwitchableGames(params GameInstallation[] installations) : IGameInstallationService
    {
        public GameInstallationSnapshot GetSnapshot() => new(installations, 0);

        public GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);

        public GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);

        public GamePathOperationResult RegisterManualDiscImage(string gameId, string discImagePath) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);

        public GamePathOperationResult RemoveManualRegistration(string gameId) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);
    }

    /// <summary>The real provider creates the workspace when asked; this one counts how often it is asked.</summary>
    private sealed class CountingWorkspaceProvider(string workspace) : IInstallationWorkspaceProvider
    {
        public int Calls { get; set; }

        public VerifiedWorkspace GetWorkspaceDirectory(string gameRootPath)
        {
            Calls++;
            return TestWorkspace.Verify(workspace);
        }
    }

    private sealed class SwitchableDetector : IRequiredGameDetector
    {
        public HashSet<string> Missing { get; } = new(StringComparer.Ordinal);

        public RequiredGameStatus Check(string gameId) =>
            new(gameId, gameId, Missing.Contains(gameId) ? RequiredGameState.Missing : RequiredGameState.Present);
    }

    /// <summary>A game without a managed loader, for "Remove all mods".</summary>
    private sealed class NoLoaderService : IBepInExLoaderService
    {
        public event EventHandler? StateChanged
        {
            add { }
            remove { }
        }

        public bool SupportsGame(string gameId) => false;

        public Task<BepInExLoaderStatus> GetStatusAsync(string gameId, string gameRootPath, CancellationToken cancellationToken) =>
            Task.FromResult(new BepInExLoaderStatus(BepInExLoaderState.UnsupportedGame));

        public Task<InstallationResult> InstallAsync(string gameId, string gameRootPath, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<InstallationResult> UninstallAsync(string gameId, string gameRootPath, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}

/// <summary>Collects formatted log lines so a test can check what reaches the local log.</summary>
internal sealed class RecordingLogger<T> : ILogger<T>
{
    public List<string> Lines { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (Lines)
        {
            Lines.Add(formatter(state, exception));
        }
    }
}
