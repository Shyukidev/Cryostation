using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Launcher.Catalog;
using Launcher.Core;
using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Launcher.Infrastructure.Http;
using Launcher.Infrastructure.Installations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Installers.Tests;

/// <summary>
/// "Remove all mods" over the real uninstall services, the real handle-based file system and the
/// real SQLite ownership store, against two temporary fixture games: Inscryption with a
/// Cryostation-managed loader and two mods, and Skul with an external loader and two mods.
/// The rules that need a scripted loader state are covered by <c>ManagedModRemovalServiceTests</c>
/// in the Core tests.
/// </summary>
public sealed class ManagedModRemovalTests : IDisposable
{
    private const string Inscryption = "inscryption";
    private const string Skul = "skul";

    private readonly TemporaryDirectory _temporary = new();
    private readonly string _workspace;
    private readonly string _packages;
    private readonly string _inscryptionRoot;
    private readonly string _skulRoot;
    private readonly SqliteInstallationStore _store;
    private readonly PackagePinOverrideLoaderStore _loaderStore;
    private readonly WindowsInstallationFileSystem _fileSystem = new();
    private readonly BepInExInstallationService _mods;
    private readonly BepInExLoaderInstallationService _loader;
    private readonly ManagedModRemovalService _removal;
    private readonly FixedGameInstallationService _games;
    private readonly Dictionary<string, byte[]> _inscryptionOriginals;
    private readonly Dictionary<string, byte[]> _skulOriginals;
    private int _packageCount;

    public ManagedModRemovalTests()
    {
        _workspace = Directory.CreateDirectory(Path.Combine(_temporary.Path, "workspace")).FullName;
        _packages = Directory.CreateDirectory(Path.Combine(_temporary.Path, "packages")).FullName;
        _inscryptionRoot = Path.Combine(_temporary.Path, "inscryption-game");
        _skulRoot = Path.Combine(_temporary.Path, "skul-game");

        // Inscryption: a Unity Mono game without a loader, with original files where the loader goes.
        Directory.CreateDirectory(Path.Combine(_inscryptionRoot, "MonoBleedingEdge"));
        Directory.CreateDirectory(Path.Combine(_inscryptionRoot, "Inscryption_Data"));
        File.WriteAllBytes(Path.Combine(_inscryptionRoot, "UnityPlayer.dll"), [0x4D, 0x5A, 0x00]);
        File.WriteAllBytes(Path.Combine(_inscryptionRoot, "Inscryption.exe"), [0x4D, 0x5A, 0x01, 0x02]);
        File.WriteAllBytes(Path.Combine(_inscryptionRoot, "winhttp.dll"), [0x11, 0x22, 0x33]);
        File.WriteAllText(Path.Combine(_inscryptionRoot, "doorstop_config.ini"), "target_assembly=original.dll");
        File.WriteAllText(Path.Combine(_inscryptionRoot, "Inscryption_Data", "level0"), "original level data");

        // Skul: a Unity Mono game that already has its own BepInEx 5, which is never adopted.
        InstallerHarness.CreateGame(_skulRoot);
        File.WriteAllBytes(Path.Combine(_skulRoot, "Skul.exe"), [0x4D, 0x5A, 0x03]);
        File.WriteAllText(Path.Combine(_skulRoot, "BepInEx", "plugins", "user-plugin.dll"), "installed by the user");

        _inscryptionOriginals = ReadFiles(_inscryptionRoot);
        _skulOriginals = ReadFiles(_skulRoot);

        _store = new SqliteInstallationStore(_workspace);
        var pin = BepInExLoaderRelease.PolicyFor(BepInExLoaderRelease.ArchitectureForGame(Inscryption));
        _loaderStore = new PackagePinOverrideLoaderStore(_store, pin.PackageSha256);

        var games = _games = new FixedGameInstallationService(
            new GameInstallation(Inscryption, _inscryptionRoot, GameInstallationOrigin.Manual, isAvailable: true),
            new GameInstallation(Skul, _skulRoot, GameInstallationOrigin.Steam, isAvailable: true));
        var detector = new PresentRequiredGameDetector();
        var records = new SqliteInstalledModsSource(
            () => _store, games, _fileSystem, NullLogger<SqliteInstalledModsSource>.Instance);
        var workspaces = new FixedWorkspaceProvider(_workspace);
        _mods = new BepInExInstallationService(
            () => _store,
            _fileSystem,
            workspaces,
            games,
            detector,
            new UnusedCatalogService(),
            new UnusedDownloadQueue(),
            new UmodPackageInspector(),
            new ModEligibilityEvaluator(detector),
            records,
            NullLogger<BepInExInstallationService>.Instance);
        _loader = new BepInExLoaderInstallationService(
            () => _store,
            () => _loaderStore,
            _fileSystem,
            workspaces,
            games,
            new UnusedLoaderPackageSource(),
            NullLogger<BepInExLoaderInstallationService>.Instance);
        _removal = new ManagedModRemovalService(records, games, _mods, _loader);
    }

    public void Dispose()
    {
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        _temporary.Dispose();
    }

    [Fact]
    public async Task RemoveAllRestoresEveryOriginalFileEmptiesOwnershipAndKeepsUnownedFiles()
    {
        InstallEverything();
        // Files the games and the user create after installation belong to nobody.
        var unowned = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Path.Combine(_inscryptionRoot, "BepInEx", "LogOutput.log")] = "runtime log",
            [Path.Combine(_inscryptionRoot, "BepInEx", "config", "BepInEx.cfg")] = "runtime configuration",
            [Path.Combine(_inscryptionRoot, "BepInEx", "plugins", "UserMod", "user.dll")] = "a manually copied plugin",
            [Path.Combine(_skulRoot, "BepInEx", "plugins", "UserNotes", "notes.txt")] = "the user's notes beside the mods"
        };
        foreach (var (path, text) in unowned)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        var plan = await _removal.PlanAsync(TestContext.Current.CancellationToken);
        Assert.True(plan.IsAvailable);
        Assert.Equal([Inscryption, Skul], plan.Games.Select(game => game.GameId));
        Assert.Equal(["inscryption-alpha", "inscryption-beta"], plan.Games[0].ModIds);
        Assert.True(plan.Games[0].HasManagedLoader);
        Assert.Equal(["skul-alpha", "skul-beta"], plan.Games[1].ModIds);
        Assert.False(plan.Games[1].HasManagedLoader);

        var steps = new RecordingProgress();
        var result = await _removal.RemoveAllAsync(plan, steps, TestContext.Current.CancellationToken);

        Assert.Equal(ManagedModRemovalOutcome.Completed, result.Outcome);
        Assert.Null(result.Failure);
        Assert.Equal(4, result.RemovedModCount);
        Assert.Equal(1, result.RemovedLoaderCount);
        Assert.Equal([Inscryption, Skul], result.RestoredGameIds);
        Assert.True(result.Remaining.IsAvailable);
        Assert.Empty(result.Remaining.Games);
        Assert.Equal(
            [
                (Inscryption, ManagedModRemovalStepKind.Mod, "inscryption-alpha", 1, 5),
                (Inscryption, ManagedModRemovalStepKind.Mod, "inscryption-beta", 2, 5),
                (Inscryption, ManagedModRemovalStepKind.Loader, null, 3, 5),
                (Skul, ManagedModRemovalStepKind.Mod, "skul-alpha", 4, 5),
                (Skul, ManagedModRemovalStepKind.Mod, "skul-beta", 5, 5)
            ],
            steps.Steps.Select(step => (step.GameId, step.Kind, step.ModId, step.Index, step.Total)));

        AssertOriginalsRestored(_inscryptionRoot, _inscryptionOriginals);
        AssertOriginalsRestored(_skulRoot, _skulOriginals);
        AssertOwnershipEmpty(_inscryptionRoot);
        AssertOwnershipEmpty(_skulRoot);
        Assert.All(unowned, entry => Assert.Equal(entry.Value, File.ReadAllText(entry.Key)));

        // Nothing but the originals and the unowned files is left in either game.
        Assert.Equal(
            _inscryptionOriginals.Keys.Concat(unowned.Keys.Where(path => path.StartsWith(_inscryptionRoot, StringComparison.Ordinal))
                .Select(path => Relative(_inscryptionRoot, path))).Order(StringComparer.Ordinal),
            ReadFiles(_inscryptionRoot).Keys.Order(StringComparer.Ordinal));
        Assert.Equal(
            _skulOriginals.Keys.Concat(unowned.Keys.Where(path => path.StartsWith(_skulRoot, StringComparison.Ordinal))
                .Select(path => Relative(_skulRoot, path))).Order(StringComparer.Ordinal),
            ReadFiles(_skulRoot).Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AnUnownedFileInsideAModFolderIsKeptWithItsFolderAndTheFolderStaysRecorded()
    {
        InstallEverything();
        var note = Path.Combine(_skulRoot, "BepInEx", "plugins", "SkulAlpha", "notes.txt");
        File.WriteAllText(note, "the user's notes next to an owned file");

        var result = await _removal.RemoveAllAsync(null, null, TestContext.Current.CancellationToken);

        // The existing uninstall never deletes an unowned file, so the folder it created cannot be
        // removed. It keeps the folder's record (and nothing else) so that it can go once it is empty.
        Assert.Equal(ManagedModRemovalOutcome.Completed, result.Outcome);
        Assert.Equal("the user's notes next to an owned file", File.ReadAllText(note));
        Assert.False(File.Exists(Path.Combine(_skulRoot, "BepInEx", "plugins", "SkulAlpha", "SkulAlpha.dll")));
        AssertOriginalsRestored(_skulRoot, _skulOriginals);
        var target = _store.LoadTarget(InstallerHarness.TargetIdFor(_skulRoot));
        Assert.Empty(target.Mods);
        Assert.Empty(target.Files);
        Assert.Equal("SkulAlpha", Assert.Single(target.Directories).Path);
        Assert.Empty(result.Remaining.Games);
        AssertOwnershipEmpty(_inscryptionRoot);
    }

    [Fact]
    public async Task AFailingSecondGameStopsTheRunWithTheFirstGameCleanAndTheSecondUnchangedFromThatModOn()
    {
        InstallEverything();
        // The user edited a file of the second game's second mod, so its uninstall must refuse.
        var edited = Path.Combine(_skulRoot, "BepInEx", "plugins", "SkulBeta", "SkulBeta.dll");
        File.WriteAllText(edited, "edited by the user");
        var skulBefore = ReadFiles(_skulRoot);

        var result = await _removal.RemoveAllAsync(null, null, TestContext.Current.CancellationToken);

        Assert.Equal(ManagedModRemovalOutcome.Failed, result.Outcome);
        var failure = Assert.IsType<ManagedModRemovalFailure>(result.Failure);
        Assert.Equal(Skul, failure.GameId);
        Assert.Equal(ManagedModRemovalStepKind.Mod, failure.Kind);
        Assert.Equal("skul-beta", failure.ModId);
        Assert.Equal(InstallationOutcome.Conflict, failure.Result.Outcome);
        Assert.Contains(failure.Result.Conflicts, conflict => conflict.Kind == InstallationConflictKind.ModifiedOwnedFile);
        Assert.Null(failure.ExceptionType);
        Assert.Equal([Inscryption], result.RestoredGameIds);
        Assert.Equal(3, result.RemovedModCount);
        Assert.Equal(1, result.RemovedLoaderCount);

        // The first game is clean.
        AssertOriginalsRestored(_inscryptionRoot, _inscryptionOriginals);
        AssertOwnershipEmpty(_inscryptionRoot);

        // The second game: the mod before the failure is gone, the failing mod is exactly as it was,
        // its ownership records are intact and no transaction is left open.
        var remaining = Assert.Single(result.Remaining.Games);
        Assert.Equal(Skul, remaining.GameId);
        Assert.Equal(["skul-beta"], remaining.ModIds);
        Assert.False(remaining.HasManagedLoader);
        var target = _store.LoadTarget(InstallerHarness.TargetIdFor(_skulRoot));
        Assert.Equal("skul-beta", Assert.Single(target.Mods).ModId);
        Assert.Equal(["SkulBeta/SkulBeta.dll", "SkulBeta/readme.txt"], target.Files.Select(file => file.Path).Order(StringComparer.Ordinal));
        Assert.Empty(_store.LoadUnfinishedTransactions(InstallerHarness.TargetIdFor(_skulRoot)));
        var skulAfter = ReadFiles(_skulRoot);
        Assert.Equal("edited by the user", File.ReadAllText(edited));
        Assert.Equal(
            skulBefore.Where(entry => !entry.Key.StartsWith("BepInEx/plugins/SkulAlpha/", StringComparison.Ordinal))
                .ToDictionary(entry => entry.Key, entry => InstallerHarness.Sha256(entry.Value)),
            skulAfter.ToDictionary(entry => entry.Key, entry => InstallerHarness.Sha256(entry.Value)));
        AssertWorkspaceHoldsNoTransactionFiles();

        // A second run does not force anything: it fails at the same mod and changes nothing.
        var again = await _removal.RemoveAllAsync(null, null, TestContext.Current.CancellationToken);
        Assert.Equal(ManagedModRemovalOutcome.Failed, again.Outcome);
        Assert.Equal(0, again.RemovedModCount);
        Assert.Equal(
            skulAfter.ToDictionary(entry => entry.Key, entry => InstallerHarness.Sha256(entry.Value)),
            ReadFiles(_skulRoot).ToDictionary(entry => entry.Key, entry => InstallerHarness.Sha256(entry.Value)));
    }

    [Fact]
    public async Task AChangedManagedLoaderStopsTheRunAndKeepsItsOwnershipAndBackups()
    {
        InstallEverything();
        File.WriteAllBytes(Path.Combine(_inscryptionRoot, "winhttp.dll"), [0x99, 0x98, 0x97, 0x96]);

        var result = await _removal.RemoveAllAsync(null, null, TestContext.Current.CancellationToken);

        Assert.Equal(ManagedModRemovalOutcome.Failed, result.Outcome);
        var failure = Assert.IsType<ManagedModRemovalFailure>(result.Failure);
        Assert.Equal((Inscryption, ManagedModRemovalStepKind.Loader), (failure.GameId, failure.Kind));
        Assert.Equal(InstallationOutcome.Rejected, failure.Result.Outcome);
        Assert.Empty(result.RestoredGameIds);
        Assert.Equal(2, result.RemovedModCount);
        Assert.Equal(0, result.RemovedLoaderCount);

        // The changed file is left alone, the loader stays recorded, and the second game is untouched.
        Assert.Equal([0x99, 0x98, 0x97, 0x96], File.ReadAllBytes(Path.Combine(_inscryptionRoot, "winhttp.dll")));
        Assert.NotNull(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_inscryptionRoot)));
        Assert.Equal(2, _store.LoadTarget(InstallerHarness.TargetIdFor(_skulRoot)).Mods.Count);
        Assert.Equal([Inscryption, Skul], result.Remaining.Games.Select(game => game.GameId));
        Assert.Empty(result.Remaining.Games[0].ModIds);
        Assert.True(result.Remaining.Games[0].HasManagedLoader);
    }

    [Fact]
    public async Task StoppingDuringAStepLetsThatUninstallFinishAndLeavesTheRestInstalled()
    {
        InstallEverything();
        using var cancellation = new CancellationTokenSource();
        // "Stop after this step" arrives when the second uninstall has been announced.
        var steps = new RecordingProgress(step =>
        {
            if (step.Index == 2)
            {
                cancellation.Cancel();
            }
        });

        var result = await _removal.RemoveAllAsync(null, steps, cancellation.Token);

        // The announced uninstall is never cancelled: it completes, and the run stops before the loader.
        Assert.Equal(ManagedModRemovalOutcome.Cancelled, result.Outcome);
        Assert.Null(result.Failure);
        Assert.Equal(2, result.RemovedModCount);
        Assert.Equal(0, result.RemovedLoaderCount);
        Assert.Empty(result.RestoredGameIds);
        Assert.Equal(2, steps.Steps.Count);

        var inscryption = _store.LoadTarget(InstallerHarness.TargetIdFor(_inscryptionRoot));
        Assert.Empty(inscryption.Mods);
        Assert.False(Directory.Exists(Path.Combine(_inscryptionRoot, "BepInEx", "plugins", "InscryptionAlpha")));
        Assert.False(Directory.Exists(Path.Combine(_inscryptionRoot, "BepInEx", "plugins", "InscryptionBeta")));
        Assert.NotNull(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_inscryptionRoot)));
        Assert.True(File.Exists(Path.Combine(_inscryptionRoot, "BepInEx", "core", "BepInEx.dll")));
        Assert.Equal(2, _store.LoadTarget(InstallerHarness.TargetIdFor(_skulRoot)).Mods.Count);
        Assert.Empty(_store.LoadUnfinishedTransactions(InstallerHarness.TargetIdFor(_inscryptionRoot)));
        Assert.Equal(
            [(Inscryption, 0, true), (Skul, 2, false)],
            result.Remaining.Games.Select(game => (game.GameId, game.ModIds.Count, game.HasManagedLoader)));

        // Running it again without cancelling finishes the job.
        var finished = await _removal.RemoveAllAsync(null, null, TestContext.Current.CancellationToken);
        Assert.Equal(ManagedModRemovalOutcome.Completed, finished.Outcome);
        AssertOriginalsRestored(_inscryptionRoot, _inscryptionOriginals);
        AssertOriginalsRestored(_skulRoot, _skulOriginals);
    }

    [Fact]
    public async Task AnInstallThatCompletesBetweenTwoStepsStopsTheRunAndKeepsTheLoader()
    {
        InstallEverything();
        var confirmed = await _removal.PlanAsync(TestContext.Current.CancellationToken);
        // While the run is between its first and second uninstall, another install into the same game completes.
        var steps = new RecordingProgress(step =>
        {
            if (step.Index == 2)
            {
                InstallMod(Inscryption, _inscryptionRoot, "inscryption-gamma", new Dictionary<string, byte[]>
                {
                    ["InscryptionGamma/InscryptionGamma.dll"] = InstallerHarness.Content("inscryption gamma")
                });
            }
        });
        var skulBefore = InstallerHarness.Snapshot(_skulRoot);

        var result = await _removal.RemoveAllAsync(confirmed, steps, TestContext.Current.CancellationToken);

        // The two confirmed mods are gone; the mod nobody confirmed and the loader it needs stay.
        Assert.Equal(ManagedModRemovalOutcome.PlanChanged, result.Outcome);
        Assert.Null(result.Failure);
        Assert.Equal(2, result.RemovedModCount);
        Assert.Equal(0, result.RemovedLoaderCount);
        Assert.Empty(result.RestoredGameIds);
        Assert.Equal(2, steps.Steps.Count);
        var inscryption = _store.LoadTarget(InstallerHarness.TargetIdFor(_inscryptionRoot));
        Assert.Equal("inscryption-gamma", Assert.Single(inscryption.Mods).ModId);
        Assert.Equal(
            InstallerHarness.Content("inscryption gamma"),
            File.ReadAllBytes(Path.Combine(_inscryptionRoot, "BepInEx", "plugins", "InscryptionGamma", "InscryptionGamma.dll")));
        Assert.NotNull(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_inscryptionRoot)));
        Assert.True(File.Exists(Path.Combine(_inscryptionRoot, "BepInEx", "core", "BepInEx.dll")));
        Assert.Empty(_store.LoadUnfinishedTransactions(InstallerHarness.TargetIdFor(_inscryptionRoot)));
        // The next game was not started.
        Assert.Equal(skulBefore, InstallerHarness.Snapshot(_skulRoot));
        Assert.Equal(
            [(Inscryption, "inscryption-gamma", true), (Skul, "skul-alpha,skul-beta", false)],
            result.Remaining.Games.Select(game => (game.GameId, string.Join(",", game.ModIds), game.HasManagedLoader)));

        // The current list, confirmed again, restores both games.
        var finished = await _removal.RemoveAllAsync(result.Remaining, null, TestContext.Current.CancellationToken);
        Assert.Equal(ManagedModRemovalOutcome.Completed, finished.Outcome);
        AssertOriginalsRestored(_inscryptionRoot, _inscryptionOriginals);
        AssertOwnershipEmpty(_inscryptionRoot);
    }

    [Fact]
    public async Task ARegistrationMovedToAnotherCopyWithTheSameModsRemovesNothingFromEitherCopy()
    {
        InstallEverything();
        // A second copy of Skul with its own external loader and the same two mods installed.
        var secondSkulRoot = Path.Combine(_temporary.Path, "skul-game-second-copy");
        InstallerHarness.CreateGame(secondSkulRoot);
        File.WriteAllBytes(Path.Combine(secondSkulRoot, "Skul.exe"), [0x4D, 0x5A, 0x03]);
        InstallMod(Skul, secondSkulRoot, "skul-alpha", new Dictionary<string, byte[]>
        {
            ["SkulAlpha/SkulAlpha.dll"] = InstallerHarness.Content("skul alpha")
        });
        InstallMod(Skul, secondSkulRoot, "skul-beta", new Dictionary<string, byte[]>
        {
            ["SkulBeta/SkulBeta.dll"] = InstallerHarness.Content("skul beta"),
            ["SkulBeta/readme.txt"] = InstallerHarness.Content("skul beta notes")
        });
        var confirmed = await _removal.PlanAsync(TestContext.Current.CancellationToken);

        // After the confirmation the Skul registration is changed to the second copy.
        _games.Installations =
        [
            new GameInstallation(Inscryption, _inscryptionRoot, GameInstallationOrigin.Manual, isAvailable: true),
            new GameInstallation(Skul, secondSkulRoot, GameInstallationOrigin.Manual, isAvailable: true)
        ];
        var current = await _removal.PlanAsync(TestContext.Current.CancellationToken);
        // Game IDs, mod lists and loader flags are the same; only the folder differs.
        Assert.Equal(
            confirmed.Games.Select(game => (game.GameId, string.Join(",", game.ModIds), game.HasManagedLoader, game.NeedsRecovery)),
            current.Games.Select(game => (game.GameId, string.Join(",", game.ModIds), game.HasManagedLoader, game.NeedsRecovery)));
        var inscryptionBefore = InstallerHarness.Snapshot(_inscryptionRoot);
        var skulBefore = InstallerHarness.Snapshot(_skulRoot);
        var secondBefore = InstallerHarness.Snapshot(secondSkulRoot);
        var steps = new RecordingProgress();

        var result = await _removal.RemoveAllAsync(confirmed, steps, TestContext.Current.CancellationToken);

        Assert.Equal(ManagedModRemovalOutcome.PlanChanged, result.Outcome);
        Assert.Empty(steps.Steps);
        Assert.Equal(0, result.RemovedModCount);
        Assert.Equal(0, result.RemovedLoaderCount);
        Assert.Equal(inscryptionBefore, InstallerHarness.Snapshot(_inscryptionRoot));
        Assert.Equal(skulBefore, InstallerHarness.Snapshot(_skulRoot));
        Assert.Equal(secondBefore, InstallerHarness.Snapshot(secondSkulRoot));
        Assert.Equal(2, _store.LoadTarget(InstallerHarness.TargetIdFor(_skulRoot)).Mods.Count);
        Assert.Equal(2, _store.LoadTarget(InstallerHarness.TargetIdFor(secondSkulRoot)).Mods.Count);
        Assert.NotNull(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_inscryptionRoot)));
    }

    [Fact]
    public async Task ASupportedGameWhoseLoaderStateCannotBeReadIsListedAndStopsTheRunInsteadOfReportingNothing()
    {
        // Nothing is installed, but the Skul folder no longer looks like a Unity Mono game, so its
        // loader state, and with it a possibly recorded loader, cannot be read.
        File.Delete(Path.Combine(_skulRoot, "UnityPlayer.dll"));
        var inscryptionBefore = InstallerHarness.Snapshot(_inscryptionRoot);
        var skulBefore = InstallerHarness.Snapshot(_skulRoot);

        var plan = await _removal.PlanAsync(TestContext.Current.CancellationToken);

        Assert.True(plan.IsAvailable);
        Assert.False(plan.IsEmpty);
        var unknown = Assert.Single(plan.Games);
        Assert.Equal(Skul, unknown.GameId);
        Assert.True(unknown.LoaderStateUnknown);
        Assert.Empty(unknown.ModIds);
        Assert.False(unknown.HasManagedLoader);

        var result = await _removal.RemoveAllAsync(plan, new RecordingProgress(), TestContext.Current.CancellationToken);

        Assert.Equal(ManagedModRemovalOutcome.Failed, result.Outcome);
        var failure = Assert.IsType<ManagedModRemovalFailure>(result.Failure);
        Assert.Equal((Skul, ManagedModRemovalStepKind.Loader), (failure.GameId, failure.Kind));
        Assert.Equal(InstallationOutcome.Rejected, failure.Result.Outcome);
        Assert.Empty(result.RestoredGameIds);
        Assert.True(Assert.Single(result.Remaining.Games).LoaderStateUnknown);
        Assert.Equal(inscryptionBefore, InstallerHarness.Snapshot(_inscryptionRoot));
        Assert.Equal(skulBefore, InstallerHarness.Snapshot(_skulRoot));
    }

    [Fact]
    public async Task ACancelledTokenChangesNothing()
    {
        InstallEverything();
        var inscryptionBefore = InstallerHarness.Snapshot(_inscryptionRoot);
        var skulBefore = InstallerHarness.Snapshot(_skulRoot);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await _removal.RemoveAllAsync(null, null, cancellation.Token);

        Assert.Equal(ManagedModRemovalOutcome.Cancelled, result.Outcome);
        Assert.Equal(0, result.RemovedModCount);
        Assert.Equal(inscryptionBefore, InstallerHarness.Snapshot(_inscryptionRoot));
        Assert.Equal(skulBefore, InstallerHarness.Snapshot(_skulRoot));
        Assert.Equal(4, result.Remaining.ModCount);
        Assert.Equal(1, result.Remaining.LoaderCount);
    }

    [Fact]
    public async Task AConfirmedListThatNoLongerMatchesTheRecordsRemovesNothing()
    {
        InstallEverything();
        var confirmed = await _removal.PlanAsync(TestContext.Current.CancellationToken);
        // Something changed after the user saw the list: one mod was uninstalled elsewhere.
        var elsewhere = await _mods.UninstallAsync(
            new ModUninstallCommand(Skul, _skulRoot, "skul-alpha"), TestContext.Current.CancellationToken);
        Assert.Equal(InstallationOutcome.Succeeded, elsewhere.Outcome);
        var inscryptionBefore = InstallerHarness.Snapshot(_inscryptionRoot);
        var skulBefore = InstallerHarness.Snapshot(_skulRoot);
        var steps = new RecordingProgress();

        var result = await _removal.RemoveAllAsync(confirmed, steps, TestContext.Current.CancellationToken);

        Assert.Equal(ManagedModRemovalOutcome.PlanChanged, result.Outcome);
        Assert.Empty(steps.Steps);
        Assert.Equal(0, result.RemovedModCount);
        Assert.Equal(inscryptionBefore, InstallerHarness.Snapshot(_inscryptionRoot));
        Assert.Equal(skulBefore, InstallerHarness.Snapshot(_skulRoot));
        Assert.Equal(["skul-beta"], result.Remaining.Games[1].ModIds);

        // Confirming the current list works.
        var finished = await _removal.RemoveAllAsync(result.Remaining, null, TestContext.Current.CancellationToken);
        Assert.Equal(ManagedModRemovalOutcome.Completed, finished.Outcome);
    }

    [Fact]
    public async Task NothingInstalledChangesNothingAndSaysSo()
    {
        var inscryptionBefore = InstallerHarness.Snapshot(_inscryptionRoot);
        var skulBefore = InstallerHarness.Snapshot(_skulRoot);

        var plan = await _removal.PlanAsync(TestContext.Current.CancellationToken);
        var result = await _removal.RemoveAllAsync(plan, new RecordingProgress(), TestContext.Current.CancellationToken);

        Assert.True(plan.IsAvailable);
        Assert.True(plan.IsEmpty);
        Assert.Equal(ManagedModRemovalOutcome.NothingToRemove, result.Outcome);
        Assert.Null(result.Failure);
        Assert.Empty(result.RestoredGameIds);
        Assert.Equal(inscryptionBefore, InstallerHarness.Snapshot(_inscryptionRoot));
        Assert.Equal(skulBefore, InstallerHarness.Snapshot(_skulRoot));
        // The external Skul loader was never adopted and is still in place.
        Assert.True(File.Exists(Path.Combine(_skulRoot, "BepInEx", "core", "BepInEx.dll")));
    }

    private void InstallEverything()
    {
        InstallManagedLoader();
        InstallMod(Inscryption, _inscryptionRoot, "inscryption-alpha", new Dictionary<string, byte[]>
        {
            ["InscryptionAlpha/InscryptionAlpha.dll"] = InstallerHarness.Content("inscryption alpha"),
            ["InscryptionAlpha/assets/card.png"] = InstallerHarness.Content("inscryption alpha art")
        });
        InstallMod(Inscryption, _inscryptionRoot, "inscryption-beta", new Dictionary<string, byte[]>
        {
            ["InscryptionBeta/InscryptionBeta.dll"] = InstallerHarness.Content("inscryption beta")
        });
        InstallMod(Skul, _skulRoot, "skul-alpha", new Dictionary<string, byte[]>
        {
            ["SkulAlpha/SkulAlpha.dll"] = InstallerHarness.Content("skul alpha")
        });
        InstallMod(Skul, _skulRoot, "skul-beta", new Dictionary<string, byte[]>
        {
            ["SkulBeta/SkulBeta.dll"] = InstallerHarness.Content("skul beta"),
            ["SkulBeta/readme.txt"] = InstallerHarness.Content("skul beta notes")
        });
        Assert.Equal(2, _store.LoadTarget(InstallerHarness.TargetIdFor(_inscryptionRoot)).Mods.Count);
        Assert.Equal(2, _store.LoadTarget(InstallerHarness.TargetIdFor(_skulRoot)).Mods.Count);
    }

    /// <summary>
    /// Installs a fixture loader with the pinned layout through the real loader installer. Its
    /// ownership record carries the pinned package hash, so the production loader service, which
    /// only knows the pinned releases, recognises it as Cryostation-managed.
    /// </summary>
    private void InstallManagedLoader()
    {
        var pin = BepInExLoaderRelease.PolicyFor(BepInExLoaderRelease.ArchitectureForGame(Inscryption));
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in pin.ArchiveEntries)
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write(name == "BepInEx/core/BepInEx.dll"
                    ? InstallerHarness.CreateAssembly("BepInEx", new Version(5, 4, 23, 0))
                    : Encoding.UTF8.GetBytes(name));
            }
        }

        var package = stream.ToArray();
        var fixturePolicy = new BepInExLoaderPackagePolicy(
            pin.Version,
            package.Length,
            Convert.ToHexStringLower(SHA256.HashData(package)),
            pin.ArchiveEntries,
            pin.InstalledFiles,
            pin.Architecture);
        var installer = new BepInExLoaderInstaller(_fileSystem, _store, _loaderStore, TestWorkspace.Verify(_workspace), fixturePolicy);

        var result = installer.Install(Inscryption, _inscryptionRoot, package, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.NotNull(_store.LoadLoaderInstallation(InstallerHarness.TargetIdFor(_inscryptionRoot)));
    }

    private void InstallMod(string gameId, string gameRoot, string modId, IReadOnlyDictionary<string, byte[]> files)
    {
        var manifest = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["modId"] = modId,
            ["version"] = "1.0.0",
            ["installer"] = new JsonObject { ["type"] = "bepinex-plugin" },
            ["games"] = new JsonArray(new JsonObject { ["gameId"] = gameId, ["versionConstraint"] = "*" }),
            ["dependencies"] = new JsonArray(),
            ["files"] = new JsonArray(files.Select(file => (JsonNode)new JsonObject
            {
                ["source"] = "payload/" + file.Key,
                ["destination"] = file.Key,
                ["sizeBytes"] = file.Value.Length,
                ["sha256"] = InstallerHarness.Sha256(file.Value)
            }).ToArray())
        };
        var path = Path.Combine(_packages, $"{modId}-{++_packageCount}.umod");
        using (var stream = File.Create(path))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            Write(archive, "umod.json", Encoding.UTF8.GetBytes(manifest.ToJsonString()));
            foreach (var file in files)
            {
                Write(archive, "payload/" + file.Key, file.Value);
            }
        }

        var bytes = File.ReadAllBytes(path);
        var result = new BepInExInstaller(_fileSystem, _store, TestWorkspace.Verify(_workspace)).Install(
            new ModInstallationRequest(gameId, gameRoot, path, modId, "1.0.0", InstallerHarness.Sha256(bytes), bytes.Length),
            TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
    }

    private static void Write(ZipArchive archive, string name, byte[] data)
    {
        using var stream = archive.CreateEntry(name).Open();
        stream.Write(data);
    }

    private static void AssertOriginalsRestored(string root, Dictionary<string, byte[]> originals)
    {
        var current = ReadFiles(root);
        foreach (var (path, bytes) in originals)
        {
            Assert.True(current.ContainsKey(path), $"The original file '{path}' is missing.");
            Assert.Equal(InstallerHarness.Sha256(bytes), InstallerHarness.Sha256(current[path]));
        }
    }

    private void AssertOwnershipEmpty(string root)
    {
        var targetId = InstallerHarness.TargetIdFor(root);
        var target = _store.LoadTarget(targetId);
        Assert.Empty(target.Mods);
        Assert.Empty(target.Files);
        Assert.Empty(target.Directories);
        Assert.Null(_store.LoadLoaderInstallation(targetId));
        Assert.Empty(_store.LoadUnfinishedTransactions(targetId));
    }

    private void AssertWorkspaceHoldsNoTransactionFiles()
    {
        var transactions = Path.Combine(_workspace, "transactions");
        Assert.True(
            !Directory.Exists(transactions)
            || !Directory.EnumerateFiles(transactions, "*", SearchOption.AllDirectories).Any(),
            "A transaction left staged files or backups behind.");
    }

    private static Dictionary<string, byte[]> ReadFiles(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Relative(root, path), File.ReadAllBytes, StringComparer.Ordinal);

    private static string Relative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');

    private sealed class RecordingProgress(Action<ManagedModRemovalStep>? onStep = null) : IProgress<ManagedModRemovalStep>
    {
        public List<ManagedModRemovalStep> Steps { get; } = [];

        public void Report(ManagedModRemovalStep value)
        {
            Steps.Add(value);
            onStep?.Invoke(value);
        }
    }

    private sealed class PackagePinOverrideLoaderStore(IBepInExLoaderStore inner, string packageSha256) : IBepInExLoaderStore
    {
        public BepInExLoaderInstallation? LoadLoaderInstallation(string targetId) => inner.LoadLoaderInstallation(targetId);

        public void CommitLoader(long transactionId, BepInExLoaderInstallation? installation) =>
            inner.CommitLoader(
                transactionId,
                installation is null ? null : installation with { PackageSha256 = packageSha256 });
    }

    private sealed class FixedGameInstallationService(params GameInstallation[] installations) : IGameInstallationService
    {
        /// <summary>The registered installations; a test replaces them to move a registration.</summary>
        public IReadOnlyList<GameInstallation> Installations { get; set; } = installations;

        public GameInstallationSnapshot GetSnapshot() => new(Installations, 0);

        public GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);

        public GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);

        public GamePathOperationResult RegisterManualDiscImage(string gameId, string discImagePath) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);

        public GamePathOperationResult RemoveManualRegistration(string gameId) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);
    }

    private sealed class FixedWorkspaceProvider(string workspace) : IInstallationWorkspaceProvider
    {
        public VerifiedWorkspace GetWorkspaceDirectory(string gameRootPath) => TestWorkspace.Verify(workspace);
    }

    private sealed class PresentRequiredGameDetector : IRequiredGameDetector
    {
        public RequiredGameStatus Check(string gameId) => new(gameId, gameId, RequiredGameState.Present);
    }

    // Uninstalling needs no catalog, download or loader package; reaching one would be a defect.
    private sealed class UnusedCatalogService : ICatalogService
    {
        public CatalogSourceInfo Source { get; } = new(CatalogSourceKind.Remote, "catalog.example.test");

        public Task<CatalogLoadResult> LoadAsync(bool refresh, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Uninstalling must not load a catalog.");
    }

    private sealed class UnusedDownloadQueue : IDownloadQueue
    {
        public event EventHandler<DownloadQueueChangedEventArgs>? Changed
        {
            add { }
            remove { }
        }

        public IReadOnlyList<DownloadSnapshot> GetItems() =>
            throw new InvalidOperationException("Uninstalling must not read the download queue.");

        public DownloadSnapshot Enqueue(PackageDownloadRequest request, string displayName) => throw new NotSupportedException();
        public bool Cancel(Guid id) => false;
        public bool Retry(Guid id) => false;
        public bool Remove(Guid id) => false;
    }

    private sealed class UnusedLoaderPackageSource : IBepInExLoaderPackageSource
    {
        public Task<BepInExLoaderPackageDownload> DownloadAsync(
            BepInExLoaderArchitecture architecture,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Uninstalling must not download a loader package.");
    }
}
