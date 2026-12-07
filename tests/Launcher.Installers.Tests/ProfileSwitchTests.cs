using Launcher.Catalog;
using Launcher.Core;
using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Launcher.Core.Profiles;
using Launcher.Infrastructure.Installations;
using Launcher.Infrastructure.Profiles;
using Microsoft.Data.Sqlite;

namespace Launcher.Installers.Tests;

/// <summary>
/// Named-profile switches (ADR 0011) as one batch transaction (ADR 0013, phase 3) over the real
/// installation and verification services, the real handle-based file system, the real SQLite
/// ownership store and the real profiles file, against one temporary fixture game with an external
/// BepInEx 5. The signed catalog and the download queue are scripted; every game-file change is
/// made by the one transaction.
/// </summary>
public sealed class ProfileSwitchTests : IDisposable
{
    private const string Other = "other-mod";
    private const string Third = "third-mod";
    private const string OtherDll = "OtherMod/Other.dll";
    private const string ThirdDll = "ThirdMod/Third.dll";

    private readonly InstallerHarness _harness = new();
    private readonly WindowsInstallationFileSystem _fileSystem = new();
    private readonly Games _games;
    private readonly Catalog _catalog = new();
    private readonly Queue _queue = new();
    private readonly SqliteInstalledModsSource _records;
    private readonly BepInExInstallationService _mods;
    private readonly Hooked _hooked;
    private readonly BepInExVerificationService _verification;
    private readonly SqliteModProfileStore _profiles;
    private readonly ProfileSwitchService _switch;
    private readonly ModProfileService _management;
    private readonly TestPackage _sampleV1;
    private readonly TestPackage _sampleV2;
    private readonly TestPackage _other;
    private readonly TestPackage _third;

    public ProfileSwitchTests()
    {
        File.WriteAllText(_harness.PluginPath("UserPlugin.dll"), "installed by the user");
        _games = new Games(new GameInstallation(InstallerHarness.GameId, _harness.GameRoot, GameInstallationOrigin.Manual, isAvailable: true));
        var detector = new Present();
        _records = new SqliteInstalledModsSource(() => _harness.Store, _games, _fileSystem, new RecordingLogger<SqliteInstalledModsSource>());
        _mods = new BepInExInstallationService(
            () => _harness.Store,
            _fileSystem,
            new Workspace(_harness.Workspace),
            _games,
            detector,
            _catalog,
            _queue,
            new UmodPackageInspector(),
            new ModEligibilityEvaluator(detector),
            _records,
            new RecordingLogger<BepInExInstallationService>());
        _hooked = new Hooked(_mods);
        _verification = new BepInExVerificationService(
            () => _harness.Store, () => _harness.Store, _fileSystem, _games, _ => _harness.Workspace, new RecordingLogger<BepInExVerificationService>());
        _profiles = new SqliteModProfileStore(Path.Combine(_harness.Root, "profiles"), new RecordingLogger<SqliteModProfileStore>());
        _switch = new ProfileSwitchService(_verification, _hooked, _catalog, _queue, _records, new ModEligibilityEvaluator(detector), _profiles)
        {
            BusyDelay = TimeSpan.FromMilliseconds(20)
        };
        _management = new ModProfileService(_profiles, _records);

        _sampleV1 = _harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1());
        _sampleV2 = _harness.Package("2.0.0", BepInExInstallerLifecycleTests.Version2());
        _other = _harness.Package("1.0.0", new Dictionary<string, byte[]> { [OtherDll] = InstallerHarness.Content("other v1") }, modId: Other);
        _third = _harness.Package("1.0.0", new Dictionary<string, byte[]> { [ThirdDll] = InstallerHarness.Content("third v1") }, modId: Third);
        foreach (var package in new[] { _sampleV1, _sampleV2, _other, _third })
        {
            _catalog.List(package);
            _queue.AddCompleted(_catalog.Request(package), package.Path);
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _harness.Dispose();
    }

    [Fact]
    public async Task ASwitchRemovesUpdatesAndAddsAndEveryHashEqualsTheTargetState()
    {
        await InstallAsync(_sampleV1);
        await InstallAsync(_other);
        var target = EntriesOf(_sampleV2, _third);
        var expected = await ExpectedStateAsync(_sampleV2, _third);
        var plan = await PlanAsync(target);
        Assert.Equal(ProfileSwitchAvailability.Available, plan.Availability);
        Assert.Equal(
            [(ProfileChangeKind.Remove, Other), (ProfileChangeKind.Update, InstallerHarness.ModId), (ProfileChangeKind.Add, Third)],
            plan.Changes.Select(change => (change.Kind, change.ModId)));

        var result = await _switch.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.Switched, result.Outcome);
        Assert.Equal(expected, Hashes());
        Assert.Equal("installed by the user", File.ReadAllText(_harness.PluginPath("UserPlugin.dll")));
        Assert.True(ProfileRules.SameReleases(target, Current()));
        Assert.Null(_profiles.Load(InstallerHarness.GameId).OpenSwitch);
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
        // Checked in advance when planned and again after the confirmation, then one transaction.
        Assert.Equal(["check:batch", "check:batch", "apply:batch"], _hooked.Calls);
        Assert.Equal(InstallationTransactionKind.Batch, result.Batch!.Kind);
    }

    [Fact]
    public async Task ADowngradeInstallsTheOlderPinnedReleaseInPlace()
    {
        await InstallAsync(_sampleV2);
        var expected = await ExpectedStateAsync(_sampleV1);
        var plan = await PlanAsync(EntriesOf(_sampleV1));
        Assert.Equal(ProfileChangeKind.Downgrade, Assert.Single(plan.Changes).Kind);

        var result = await _switch.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.Switched, result.Outcome);
        Assert.Equal(expected, Hashes());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangedOrMissingFileOfAModThatWouldBeRemovedStopsTheSwitchAndStaysAsItIs(bool delete)
    {
        await InstallAsync(_sampleV1);
        await InstallAsync(_other);
        var path = _harness.PluginPath(OtherDll);
        if (delete)
        {
            File.Delete(path);
        }
        else
        {
            File.WriteAllText(path, "edited by the user");
        }

        var game = _harness.SnapshotGame();

        var plan = await PlanAsync(EntriesOf(_sampleV1, _third));
        var result = await _switch.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchAvailability.BlockedByFiles, plan.Availability);
        Assert.Equal(OtherDll, Assert.Single(Assert.Single(plan.Blocked).Report.Findings).Path);
        Assert.Equal(ProfileSwitchOutcome.NotOffered, result.Outcome);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equal(delete, !File.Exists(path));
        Assert.Empty(_hooked.Calls);
    }

    [Fact]
    public async Task AFileChangedAfterTheConfirmationIsFoundByThePlanBeforeTheFirstChange()
    {
        await InstallAsync(_other);
        var plan = await PlanAsync(EntriesOf(_third));
        _hooked.Calls.Clear();
        File.WriteAllText(_harness.PluginPath(OtherDll), "edited after the confirmation");
        var game = _harness.SnapshotGame();

        var result = await _switch.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.NotOffered, result.Outcome);
        Assert.Equal(ProfileSwitchAvailability.BlockedByFiles, result.Plan.Availability);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Empty(_hooked.Calls);
    }

    [Fact]
    public async Task AFileChangedAfterTheLastCheckIsRefusedByTheTransactionAndNothingIsChanged()
    {
        await InstallAsync(_sampleV1);
        await InstallAsync(_other);
        var plan = await PlanAsync(EntriesOf(_third));
        Assert.Equal([Other, InstallerHarness.ModId, Third], plan.Changes.Select(change => change.ModId));
        // After the record is written and immediately before the transaction, the user edits a file
        // of the second mod to be removed. A step-by-step switch would have removed the first mod by
        // now; the transaction changes nothing at all.
        _hooked.BeforeApply = () => File.WriteAllText(_harness.PluginPath("SampleMod/readme.txt"), "edited during the switch");
        _hooked.Calls.Clear();

        var result = await _switch.SwitchAsync(plan, null, Token);
        var game = _harness.SnapshotGame();

        Assert.Equal(ProfileSwitchOutcome.SwitchFailed, result.Outcome);
        Assert.False(result.GameWasChanged);
        Assert.Contains(result.Batch!.Outcome, new[] { InstallationOutcome.Conflict, InstallationOutcome.RolledBack });
        Assert.Equal("edited during the switch", File.ReadAllText(_harness.PluginPath("SampleMod/readme.txt")));
        Assert.True(File.Exists(_harness.PluginPath(OtherDll)));
        Assert.True(File.Exists(_harness.PluginPath("SampleMod/Sample.dll")));
        Assert.False(File.Exists(_harness.PluginPath(ThirdDll)));
        Assert.True(ProfileRules.SameReleases(plan.Before, Current()));
        Assert.Equal(["check:batch", "apply:batch"], _hooked.Calls);
        // Nothing was changed, so the record is closed as "not applied" and no banner is left.
        var loaded = _management.Load(InstallerHarness.GameId);
        Assert.Null(loaded.OpenSwitch);
        Assert.False(loaded.IsInterrupted);
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));

        // With the file back as it was, the same switch succeeds in full.
        _hooked.BeforeApply = null;
        File.WriteAllText(_harness.PluginPath("SampleMod/readme.txt"), "Sample readme.\n");
        var again = await _switch.SwitchAsync(await PlanAsync(EntriesOf(_third)), null, Token);
        Assert.Equal(ProfileSwitchOutcome.Switched, again.Outcome);
        Assert.Equal(await ExpectedStateAsync(_third), Hashes());
        Assert.NotEqual(game, _harness.SnapshotGame());
    }

    [Theory]
    [InlineData("BeforeCommit", false)]
    [InlineData("Committed", true)]
    public async Task ASwitchWhoseProcessEndsInTheTransactionIsSeenAsOneAndRecoveryFinishesOrUndoesItAsAWhole(string boundary, bool committed)
    {
        await InstallAsync(_sampleV1);
        await InstallAsync(_other);
        var before = Hashes();
        var target = EntriesOf(_sampleV2, _third);
        var expected = await ExpectedStateAsync(_sampleV2, _third);
        var plan = await PlanAsync(target);
        Assert.Equal(
            [(ProfileChangeKind.Remove, Other), (ProfileChangeKind.Update, InstallerHarness.ModId), (ProfileChangeKind.Add, Third)],
            plan.Changes.Select(change => (change.Kind, change.ModId)));
        // What the switch writes before its transaction (ADR 0013, O6), then the same transaction run
        // in the crash host and ended by the system at the boundary: the process is gone.
        var now = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        var record = new ProfileSwitchRecord(
            ProfileRules.NewId(), InstallerHarness.GameId, ProfileRules.NewId(), "Target", ProfileSwitchState.Running,
            plan.Changes.Count, 0, null, plan.Before, target, now, now, IsOneTransaction: true);
        _profiles.BeginSwitch(record);
        List<ModBatchRequestEntry> entries =
        [
            BatchFixtures.Remove(_other), BatchFixtures.Change(_sampleV1, _sampleV2), BatchFixtures.Add(_third)
        ];
        await CrashHost.KillAtAsync(BatchFixtures.Arguments(_harness, entries), boundary, $"BLOCKED {boundary} -1");
        Assert.Equal(InstallationTransactionKind.Batch, Assert.Single(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId)).Kind);

        // The next start: an interrupted one-transaction switch, never a half-done one with steps.
        var restarted = new ModProfileService(new SqliteModProfileStore(Path.Combine(_harness.Root, "profiles"), new RecordingLogger<SqliteModProfileStore>()), _records);
        var loaded = restarted.Load(InstallerHarness.GameId);
        Assert.True(loaded.IsInterrupted);
        Assert.True(loaded.OpenSwitch!.IsOneTransaction);
        Assert.Equal((ProfileSwitchState.Running, 0), (loaded.OpenSwitch.State, loaded.OpenSwitch.StepsDone));
        // No further change, a switch included, starts before the transaction is recovered.
        var blocked = await PlanAsync(target);
        Assert.False(blocked.IsAvailable);

        Assert.Equal(InstallationOutcome.Succeeded, await CrashHost.RunAsync(CrashHost.Recover(_harness)));

        // Recovery finishes or undoes the whole transaction: the target or the state before, nothing between.
        Assert.Equal(committed ? expected : before, Hashes());
        Assert.True(ProfileRules.SameReleases(committed ? target : plan.Before, Current()));
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
        // "Dismiss" closes the note and changes nothing in the game.
        var game = _harness.SnapshotGame();
        Assert.True(restarted.KeepCurrentMods(InstallerHarness.GameId));
        Assert.Null(restarted.Load(InstallerHarness.GameId).OpenSwitch);
        Assert.Equal(game, _harness.SnapshotGame());

        var next = await PlanAsync(target);
        Assert.Equal(committed ? ProfileSwitchAvailability.NothingToChange : ProfileSwitchAvailability.Available, next.Availability);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("package")]
    [InlineData("unsigned")]
    [InlineData("fixture")]
    public async Task AReleaseThatIsNotExactlySignedAndListedChangesNothing(string kind)
    {
        await InstallAsync(_other);
        var game = _harness.SnapshotGame();
        var entry = EntriesOf(_third)[0];
        switch (kind)
        {
            case "missing":
                _catalog.Remove(Third);
                break;
            case "package":
                entry = entry with { PackageSha256 = new string('a', 64) };
                break;
            case "unsigned":
                _catalog.Trust = CatalogTrust.Unsigned;
                break;
            default:
                _catalog.Trust = CatalogTrust.DevelopmentFixture;
                break;
        }

        var plan = await PlanAsync([entry]);
        var result = await _switch.SwitchAsync(plan, null, Token);

        Assert.Equal(
            kind is "missing" or "package" ? ProfileSwitchAvailability.ReleasesUnavailable : ProfileSwitchAvailability.SignedCatalogRequired,
            plan.Availability);
        Assert.Equal(ProfileSwitchOutcome.NotOffered, result.Outcome);
        Assert.Equal(game, _harness.SnapshotGame());
    }

    [Fact]
    public async Task APackageThatIsNotDownloadedIsFetchedThroughTheQueueAndAFailedDownloadChangesNothing()
    {
        await InstallAsync(_other);
        _queue.Clear();
        _queue.Downloader = request => request.ModId == Third ? _third.Path : null;
        var plan = await PlanAsync(EntriesOf(_third));
        Assert.Single(plan.Downloads);

        var result = await _switch.SwitchAsync(plan, null, Token);
        Assert.Equal(ProfileSwitchOutcome.Switched, result.Outcome);
        Assert.Equal(1, _queue.EnqueueCalls);
        Assert.True(File.Exists(_harness.PluginPath(ThirdDll)));

        _queue.Clear();
        _queue.Downloader = _ => null;
        var game = _harness.SnapshotGame();
        var back = await PlanAsync(EntriesOf(_other));
        var failed = await _switch.SwitchAsync(back, null, Token);
        Assert.Equal(ProfileSwitchOutcome.PackagesUnavailable, failed.Outcome);
        Assert.Equal(game, _harness.SnapshotGame());
    }

    [Fact]
    public async Task ADestinationOwnedByAModThatIsRemovedFirstIsFreeForTheNewMod()
    {
        await InstallAsync(_other);
        var takesOver = _harness.Package("1.0.0", new Dictionary<string, byte[]> { [OtherDll] = InstallerHarness.Content("takes over") }, modId: Third);
        _catalog.List(takesOver);
        _queue.AddCompleted(_catalog.Request(takesOver), takesOver.Path);

        var plan = await PlanAsync(EntriesOf(takesOver));
        var result = await _switch.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.Switched, result.Outcome);
        Assert.Equal("takes over", File.ReadAllText(_harness.PluginPath(OtherDll)));
    }

    [Fact]
    public async Task AnUnmanagedFileAtADestinationStopsTheSwitchBeforeTheFirstChange()
    {
        await InstallAsync(_other);
        Directory.CreateDirectory(Path.GetDirectoryName(_harness.PluginPath(ThirdDll))!);
        File.WriteAllText(_harness.PluginPath(ThirdDll), "the user's own file");
        var game = _harness.SnapshotGame();

        var plan = await PlanAsync(EntriesOf(_third));
        var result = await _switch.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchAvailability.InstallCheckFailed, plan.Availability);
        Assert.Equal(Third, plan.CheckFailureModId);
        Assert.Equal(ProfileSwitchOutcome.NotOffered, result.Outcome);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equal("the user's own file", File.ReadAllText(_harness.PluginPath(ThirdDll)));
    }

    [Fact]
    public async Task AnotherInstallerChangingAModOfTheSwitchAfterTheCheckMakesTheTransactionChangeNothing()
    {
        await InstallAsync(_sampleV1);
        await InstallAsync(_other);
        var plan = await PlanAsync([]);
        // Another launcher window removes a mod this switch would remove, after the last check.
        _hooked.BeforeApply = () => Assert.Equal(InstallationOutcome.Succeeded, _harness.Uninstall(Other).Outcome);

        var result = await _switch.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.PlanChanged, result.Outcome);
        Assert.Equal(InstallationOutcome.PlanChanged, result.Batch!.Outcome);
        Assert.False(result.GameWasChanged);
        Assert.True(File.Exists(_harness.PluginPath("SampleMod/Sample.dll")));
        Assert.False(File.Exists(_harness.PluginPath(OtherDll)));
        Assert.Null(_profiles.Load(InstallerHarness.GameId).OpenSwitch);
    }

    [Fact]
    public async Task AnotherInstallerAddingAModOutsideTheSwitchIsReportedAfterTheCommitNotHidden()
    {
        await InstallAsync(_sampleV1);
        await InstallAsync(_other);
        var plan = await PlanAsync([]);
        // Another launcher window installs a mod the switch does not touch, after the last check.
        _hooked.BeforeApply = () => Assert.Equal(InstallationOutcome.Succeeded, _harness.Install(_third).Outcome);

        var result = await _switch.SwitchAsync(plan, null, Token);

        // The transaction committed its own entries; the records afterwards are not the target.
        Assert.Equal(ProfileSwitchOutcome.PlanChanged, result.Outcome);
        Assert.True(result.GameWasChanged);
        Assert.Equal([Third], result.After!.Select(entry => entry.ModId));
        Assert.False(File.Exists(_harness.PluginPath("SampleMod/Sample.dll")));
        Assert.False(File.Exists(_harness.PluginPath(OtherDll)));
        Assert.True(File.Exists(_harness.PluginPath(ThirdDll)));
        Assert.True(result.RecordClosed);

        // After a restart (a new store and service on the same file) no open switch is left, so
        // the page shows no "Cryostation finishes or undoes it" banner for a committed switch.
        var restarted = new ModProfileService(new SqliteModProfileStore(Path.Combine(_harness.Root, "profiles"), new RecordingLogger<SqliteModProfileStore>()), _records);
        var reloaded = restarted.Load(InstallerHarness.GameId);
        Assert.Equal(ProfileStoreState.Available, reloaded.State);
        Assert.Null(reloaded.OpenSwitch);
        Assert.False(reloaded.SwitchRecordDamaged);
        Assert.False(reloaded.IsInterrupted);
        Assert.Null(_profiles.Load(InstallerHarness.GameId).OpenSwitch);

        // Stored as completed, with what happened after the commit kept as the last outcome.
        using var connection = new SqliteConnection($"Data Source={Path.Combine(_harness.Root, "profiles", SqliteModProfileStore.DatabaseFileName)};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT state || '/' || last_outcome || '/' || format FROM profile_switches;";
        Assert.Equal("Completed/PlanChanged/2", command.ExecuteScalar());
    }

    [Fact]
    public async Task ATamperedProfileEntryCannotInstallAnUnsignedPackage()
    {
        // A package that is on disk and hash-correct but not in the signed catalog.
        var rogue = _harness.Package("9.9.9", new Dictionary<string, byte[]> { ["Rogue/Rogue.dll"] = InstallerHarness.Content("rogue") }, modId: "rogue-mod");
        var created = _profiles.Create(InstallerHarness.GameId, "Tampered", [new ProfileEntry("rogue-mod", "9.9.9", rogue.Sha256)]);
        var profile = created.Profile!;

        var plan = await PlanAsync(profile.Entries);
        var result = await _switch.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchAvailability.ReleasesUnavailable, plan.Availability);
        Assert.Equal(ProfileSwitchOutcome.NotOffered, result.Outcome);
        Assert.False(Directory.Exists(Path.Combine(_harness.Plugins, "Rogue")));
    }

    [Fact]
    public async Task AProfileCreatedFromTheCurrentModsMatchesThemAndHoldsNoPath()
    {
        await InstallAsync(_sampleV1);
        await InstallAsync(_other);

        var created = _management.CreateFromCurrent(InstallerHarness.GameId, "Current");

        Assert.True(created.Succeeded);
        Assert.Equal("Current", _management.Load(InstallerHarness.GameId).Matching!.Name);
        var bytes = File.ReadAllBytes(Path.Combine(_harness.Root, "profiles", SqliteModProfileStore.DatabaseFileName));
        Assert.Equal(-1, bytes.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(_harness.GameRoot)));
    }

    // q84: a switch that installs a preloader patcher shows the notice and is bound to the
    // packages its confirmation described.
    [Fact]
    public async Task ASwitchThatInstallsAPreloaderPatcherNeedsItsAcknowledgementAndSendsTheCheckedPackage()
    {
        await InstallAsync(_other);
        var patcher = ListPatcherPackage(downloaded: true);
        var game = _harness.SnapshotGame();

        var plan = await PlanAsync(EntriesOf(patcher));
        Assert.Equal(ProfileSwitchAvailability.Available, plan.Availability);
        Assert.True(plan.HasPreloaderPatchers);
        Assert.Equal([new InstallationCheckedPackage(patcher.ModId, patcher.Sha256, 1)], plan.CheckedPackages);
        Assert.False(plan.PreloaderPatchersAcknowledged);

        // A confirmation that did not show the notice changes nothing and asks for it.
        var unacknowledged = await _switch.SwitchAsync(plan, null, Token);
        Assert.Equal(ProfileSwitchOutcome.ConfirmationRequired, unacknowledged.Outcome);
        Assert.False(unacknowledged.GameWasChanged);
        Assert.True(unacknowledged.Plan.HasPreloaderPatchers);
        Assert.False(unacknowledged.Plan.PreloaderPatchersAcknowledged);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.DoesNotContain("apply:batch", _hooked.Calls);
        Assert.Null(_profiles.Load(InstallerHarness.GameId).OpenSwitch);

        var result = await _switch.SwitchAsync(plan with { PreloaderPatchersAcknowledged = true }, null, Token);

        Assert.Equal(ProfileSwitchOutcome.Switched, result.Outcome);
        var entry = Assert.Single(_hooked.LastApply!.Entries, item => item.ModId == patcher.ModId);
        Assert.Equal(patcher.Sha256, entry.AcknowledgedPackageSha256);
        Assert.True(entry.AcknowledgedPreloaderPatchers);
        Assert.True(File.Exists(Path.Combine(_harness.GameRoot, "BepInEx", "patchers", patcher.ModId, "Sample.Preloader.dll")));
        Assert.False(File.Exists(_harness.PluginPath(OtherDll)));
    }

    [Fact]
    public async Task APreloaderPatcherDownloadedAfterTheConfirmationIsConfirmedAgainBeforeAnyChange()
    {
        await InstallAsync(_other);
        var patcher = ListPatcherPackage(downloaded: false);
        _queue.Downloader = request => request.ModId == patcher.ModId ? patcher.Path : null;
        var game = _harness.SnapshotGame();

        var plan = await PlanAsync(EntriesOf(patcher));
        Assert.Single(plan.Downloads);
        // Nothing could be checked before the download, so the first confirmation shows no notice.
        Assert.False(plan.HasPreloaderPatchers);

        var first = await _switch.SwitchAsync(plan with { PreloaderPatchersAcknowledged = true }, null, Token);

        Assert.Equal(ProfileSwitchOutcome.ConfirmationRequired, first.Outcome);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.DoesNotContain("apply:batch", _hooked.Calls);
        Assert.True(first.Plan.HasPreloaderPatchers);
        Assert.Empty(first.Plan.Downloads);

        var second = await _switch.SwitchAsync(first.Plan with { PreloaderPatchersAcknowledged = true }, null, Token);

        Assert.Equal(ProfileSwitchOutcome.Switched, second.Outcome);
        Assert.True(File.Exists(Path.Combine(_harness.GameRoot, "BepInEx", "patchers", patcher.ModId, "Sample.Preloader.dll")));
    }

    [Fact]
    public async Task APlainPackageDownloadedAfterTheConfirmationIsBoundToTheConfirmedReleaseWithoutAskingAgain()
    {
        await InstallAsync(_other);
        _queue.Clear();
        _queue.Downloader = request => request.ModId == Third ? _third.Path : null;

        var plan = await PlanAsync(EntriesOf(_third));
        var result = await _switch.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.Switched, result.Outcome);
        var entry = Assert.Single(_hooked.LastApply!.Entries, item => item.Role == ModBatchEntryRole.Install);
        Assert.Equal(Third, entry.ModId);
        Assert.Equal(_third.Sha256, entry.AcknowledgedPackageSha256);
        Assert.False(entry.AcknowledgedPreloaderPatchers);
    }

    [Fact]
    public async Task AnotherCountOfUnmanagedPatcherFilesThanTheConfirmationNamedIsConfirmedAgain()
    {
        var patcher = ListPatcherPackage(downloaded: true);
        var plan = await PlanAsync(EntriesOf(patcher));
        Assert.Equal(0, plan.UnmanagedPatcherEntries);
        var patchers = Directory.CreateDirectory(Path.Combine(_harness.GameRoot, "BepInEx", "patchers")).FullName;
        File.WriteAllText(Path.Combine(patchers, "Someone.Else.dll"), "not Cryostation's");
        var game = _harness.SnapshotGame();

        var result = await _switch.SwitchAsync(plan with { PreloaderPatchersAcknowledged = true }, null, Token);

        Assert.Equal(ProfileSwitchOutcome.ConfirmationRequired, result.Outcome);
        Assert.Equal(1, result.Plan.UnmanagedPatcherEntries);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.DoesNotContain("apply:batch", _hooked.Calls);
    }

    [Fact]
    public async Task PackageBytesChangedAfterTheLastCheckAreRefusedByTheTransactionAndNothingIsChanged()
    {
        await InstallAsync(_other);
        var patcher = ListPatcherPackage(downloaded: true);
        var plan = await PlanAsync(EntriesOf(patcher));
        var game = _harness.SnapshotGame();
        // After the switch's last check, the completed download is replaced on disk.
        _hooked.BeforeApply = () => File.Copy(_sampleV2.Path, patcher.Path, overwrite: true);

        var result = await _switch.SwitchAsync(plan with { PreloaderPatchersAcknowledged = true }, null, Token);

        Assert.Equal(ProfileSwitchOutcome.SwitchFailed, result.Outcome);
        Assert.Equal(InstallationOutcome.Rejected, result.Batch!.Outcome);
        Assert.Equal("The downloaded package does not match the signed release; no game files were changed.", result.Batch.Message);
        Assert.False(result.GameWasChanged);
        Assert.Equal(game, _harness.SnapshotGame());
    }

    /// <summary>A signed package of a new mod with one preloader patcher file, completed in the queue when asked.</summary>
    private TestPackage ListPatcherPackage(bool downloaded)
    {
        var patcher = PatcherPackagePhase2Tests.Package(
            _harness,
            "1.0.0",
            new Dictionary<string, byte[]> { ["PatchMod/Patch.dll"] = InstallerHarness.Content("patch v1") },
            modId: "patch-mod");
        _catalog.List(patcher);
        if (downloaded)
        {
            _queue.AddCompleted(_catalog.Request(patcher), patcher.Path);
        }

        return patcher;
    }

    private async Task<ProfileSwitchPlan> PlanAsync(IReadOnlyList<ProfileEntry> target) =>
        await _switch.PlanAsync(
            new ProfileSwitchRequest(InstallerHarness.GameId, _harness.GameRoot, ProfileSwitchOrigin.Profile, ProfileRules.NewId(), "Target", target),
            Token);

    private async Task InstallAsync(TestPackage package)
    {
        var download = _queue.GetItems().Single(item => item.Request == _catalog.Request(package));
        var result = await _mods.InstallAsync(
            new ModInstallCommand(InstallerHarness.GameId, _harness.GameRoot, package.ModId, package.Version, download.Id)
            {
                AcknowledgedPackageSha256 = package.Sha256
            },
            Token);
        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
    }

    /// <summary>The game as it is when exactly these packages are installed on a fresh copy of the fixture.</summary>
    private async Task<SortedDictionary<string, (string, string?)>> ExpectedStateAsync(params TestPackage[] packages)
    {
        using var other = new InstallerHarness();
        File.WriteAllText(other.PluginPath("UserPlugin.dll"), "installed by the user");
        foreach (var package in packages)
        {
            Assert.Equal(InstallationOutcome.Succeeded, other.Install(package).Outcome);
        }

        await Task.CompletedTask;
        return Hashes(other);
    }

    private SortedDictionary<string, (string, string?)> Hashes() => Hashes(_harness);

    private static SortedDictionary<string, (string, string?)> Hashes(InstallerHarness harness)
    {
        var result = new SortedDictionary<string, (string, string?)>(StringComparer.Ordinal);
        foreach (var (path, entry) in harness.SnapshotGame())
        {
            result.Add(path, (entry.Kind, entry.Sha256));
        }

        return result;
    }

    private List<ProfileEntry> Current() =>
        _records.GetReleases().ForGame(InstallerHarness.GameId)!.Releases.Select(release => release.ToEntry()).ToList();

    private static List<ProfileEntry> EntriesOf(params TestPackage[] packages) =>
        packages.Select(package => new ProfileEntry(package.ModId, package.Version, package.Sha256)).ToList();

    /// <summary>
    /// The real installation service, logging the batch calls a switch makes. Any single-mod
    /// operation fails the test: a switch is one transaction (ADR 0013, phase 3).
    /// </summary>
    private sealed class Hooked(IModInstallationService inner) : IModInstallationService
    {
        public event EventHandler? InstalledStateChanged
        {
            add => inner.InstalledStateChanged += value;
            remove => inner.InstalledStateChanged -= value;
        }

        public List<string> Calls { get; } = [];

        /// <summary>Runs after the switch's last check and record, immediately before the transaction.</summary>
        public Action? BeforeApply { get; set; }

        /// <summary>The last transaction the switch sent.</summary>
        public ModBatchCommand? LastApply { get; private set; }

        public bool SupportsGame(string gameId) => inner.SupportsGame(gameId);

        public Task<InstallationResult> CheckInstallAsync(ModInstallCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A switch checks its one transaction, not single installs.");

        public Task<InstallationResult> InstallAsync(ModInstallCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A switch never installs a single mod.");

        public Task<InstallationResult> UninstallAsync(ModUninstallCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A switch never uninstalls a single mod.");

        public Task<InstallationResult> CheckBatchAsync(ModBatchCommand command, CancellationToken cancellationToken)
        {
            Calls.Add("check:batch");
            return inner.CheckBatchAsync(command, cancellationToken);
        }

        public Task<InstallationResult> ApplyBatchAsync(ModBatchCommand command, CancellationToken cancellationToken)
        {
            Calls.Add("apply:batch");
            LastApply = command;
            BeforeApply?.Invoke();
            return inner.ApplyBatchAsync(command, cancellationToken);
        }
    }

    private sealed class Catalog : ICatalogService
    {
        private readonly List<CatalogMod> _mods = [];
        private readonly DateTimeOffset _published = DateTimeOffset.UtcNow;

        public CatalogTrust Trust { get; set; } = CatalogTrust.Signed;

        public CatalogSourceInfo Source { get; } = new(CatalogSourceKind.Remote, "catalog.example.test");

        public CatalogLoadResult? LoadedResult => CatalogLoadResult.Loaded(Snapshot, _published, Trust);

        private CatalogSnapshot Snapshot => new(1, 1, _published, [], _mods);

        public void List(TestPackage package)
        {
            var release = Release(package);
            var index = _mods.FindIndex(mod => mod.Id == package.ModId);
            if (index < 0)
            {
                _mods.Add(new CatalogMod(package.ModId, package.ModId, "A test package.", "Test", [InstallerHarness.GameId], release.Version, [release]));
            }
            else
            {
                _mods[index] = _mods[index] with
                {
                    Releases = [.. _mods[index].Releases.Where(existing => existing.Version != release.Version), release]
                };
            }
        }

        public void Remove(string modId) => _mods.RemoveAll(mod => mod.Id == modId);

        public PackageDownloadRequest Request(TestPackage package) => PackageDownloadRequest.FromRelease(package.ModId, Release(package));

        public Task<CatalogLoadResult> LoadAsync(bool refresh, CancellationToken cancellationToken) =>
            Task.FromResult(CatalogLoadResult.Loaded(Snapshot, _published, Trust));

        private ModRelease Release(TestPackage package) => new(
            SemanticVersion.Parse(package.Version),
            _published,
            new Uri($"https://catalog.example.test/packages/{package.ModId}-{package.Version}-{package.Sha256[..8]}.umod"),
            package.Sha256,
            package.Size,
            string.Empty,
            [new GameCompatibility(InstallerHarness.GameId, CompatibilityStatus.Verified, VersionConstraint.Any)],
            []);
    }

    private sealed class Queue : IDownloadQueue
    {
        private readonly Lock _sync = new();
        private readonly List<DownloadSnapshot> _items = [];

        public event EventHandler<DownloadQueueChangedEventArgs>? Changed;

        public Func<PackageDownloadRequest, string?> Downloader { get; set; } = _ => null;

        public int EnqueueCalls { get; private set; }

        public void Clear()
        {
            lock (_sync)
            {
                _items.Clear();
            }
        }

        public void AddCompleted(PackageDownloadRequest request, string path)
        {
            lock (_sync)
            {
                _items.RemoveAll(existing => existing.Request == request);
                _items.Add(new DownloadSnapshot(
                    Guid.NewGuid(), request, request.ModId, DownloadState.Completed, request.PackageSizeBytes, request.PackageSizeBytes,
                    DownloadFailureKind.None, FromCache: true, path));
            }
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
                queued = new DownloadSnapshot(
                    Guid.NewGuid(), request, displayName, DownloadState.Downloading, 0, request.PackageSizeBytes,
                    DownloadFailureKind.None, FromCache: false, PackagePath: null);
                _items.Add(queued);
            }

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
                }

                Changed?.Invoke(this, new DownloadQueueChangedEventArgs(finished, removed: false));
            });
            return queued;
        }

        public bool Cancel(Guid id) => false;

        public bool Retry(Guid id) => false;

        public bool Remove(Guid id) => false;
    }

    private sealed class Games(params GameInstallation[] installations) : IGameInstallationService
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

    private sealed class Workspace(string workspace) : IInstallationWorkspaceProvider
    {
        public VerifiedWorkspace GetWorkspaceDirectory(string gameRootPath) => TestWorkspace.Verify(workspace);
    }

    private sealed class Present : IRequiredGameDetector
    {
        public RequiredGameStatus Check(string gameId) => new(gameId, gameId, RequiredGameState.Present);
    }
}
