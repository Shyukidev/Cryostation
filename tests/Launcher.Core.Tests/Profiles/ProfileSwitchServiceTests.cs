using Launcher.Core.Catalog;
using Launcher.Core.Installations;
using Launcher.Core.Profiles;

namespace Launcher.Core.Tests.Profiles;

/// <summary>
/// The rules of a profile switch (ADR 0011) as one batch transaction (ADR 0013, phase 3) against
/// scripted services. What the real transaction does to files is covered by the installer
/// fixture and crash tests.
/// </summary>
public sealed class ProfileSwitchServiceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ThePlanListsRemovalsThenVersionChangesThenAdditionsAndChecksThemAsOneTransaction()
    {
        var world = new SwitchWorld();
        world.Install("zeta", "1.0.0");
        world.Install("alpha", "1.0.0");
        world.Install("beta", "2.0.0");
        world.Install("gamma", "1.0.0");
        world.Install("kept", "1.0.0");
        var update = SwitchWorld.Entry("alpha", "1.5.0");
        var downgrade = SwitchWorld.Entry("beta", "1.0.0");
        var replace = SwitchWorld.Entry("gamma", "1.0.0", variant: 1);
        var add = SwitchWorld.Entry("delta", "3.0.0");
        foreach (var entry in new[] { update, downgrade, replace, add })
        {
            world.List(entry);
        }

        var plan = await world.Service.PlanAsync(world.Request(update, downgrade, replace, add, SwitchWorld.Entry("kept", "1.0.0")), Token);

        Assert.Equal(ProfileSwitchAvailability.Available, plan.Availability);
        Assert.Equal(
            [
                (ProfileChangeKind.Remove, "zeta"), (ProfileChangeKind.Update, "alpha"), (ProfileChangeKind.Downgrade, "beta"),
                (ProfileChangeKind.ReplacePackage, "gamma"), (ProfileChangeKind.Add, "delta")
            ],
            plan.Changes.Select(change => (change.Kind, change.ModId)));
        Assert.Equal(1, plan.UnchangedCount);
        // Only the mods that would be removed or changed are verified; the kept one is not touched.
        Assert.Equal(["verify:zeta", "verify:alpha", "verify:beta", "verify:gamma"], world.Calls.Where(call => call.StartsWith("verify", StringComparison.Ordinal)));
        // Every package is downloaded, so the whole transaction was checked in advance, once,
        // with one entry per change and the release each one confirmed.
        var check = Assert.Single(world.Mods.Checks).Command;
        Assert.Equal((SwitchWorld.Game, SwitchWorld.Root), (check.GameId, check.GameRootPath));
        Assert.Equal(
            [
                (ModBatchEntryRole.Remove, "zeta", "1.0.0", null), (ModBatchEntryRole.Change, "alpha", "1.0.0", "1.5.0"),
                (ModBatchEntryRole.Change, "beta", "2.0.0", "1.0.0"), (ModBatchEntryRole.Change, "gamma", "1.0.0", "1.0.0"),
                (ModBatchEntryRole.Install, "delta", null, "3.0.0")
            ],
            check.Entries.Select(entry => (entry.Role, entry.ModId, entry.ExpectedVersion, entry.Version)));
        Assert.Equal(SwitchWorld.Hash("gamma", "1.0.0"), check.Entries.Single(entry => entry.ModId == "gamma").ExpectedPackageSha256);
        Assert.Empty(world.Mods.Batches);
        Assert.Empty(plan.Downloads);
        Assert.Equal(0, world.Catalog.LoadCalls);
    }

    [Fact]
    public async Task ASwitchMakesEveryChangeInOneTransactionAndRecordsIt()
    {
        var world = new SwitchWorld();
        world.Install("old", "1.0.0");
        world.Install("keep", "1.0.0");
        world.Install("up", "1.0.0");
        var up = SwitchWorld.Entry("up", "2.0.0");
        var added = SwitchWorld.Entry("added", "1.0.0");
        world.List(up);
        world.List(added);
        var service = world.Service;
        var target = new[] { SwitchWorld.Entry("keep", "1.0.0"), up, added };
        var plan = await service.PlanAsync(world.Request(target), Token);
        world.Calls.Clear();
        using var cancel = new CancellationTokenSource();

        var result = await service.SwitchAsync(plan, null, cancel.Token);

        Assert.Equal(ProfileSwitchOutcome.Switched, result.Outcome);
        Assert.True(result.GameWasChanged);
        Assert.Equal(InstallationOutcome.Succeeded, result.Batch!.Outcome);
        Assert.True(ProfileRules.SameReleases(target, [.. world.Recorded.Values]));
        // Checked again after the confirmation, recorded, then exactly one transaction.
        Assert.Equal(
            ["check:batch", "record:begin", "apply:batch"],
            world.Calls.Where(call => call is "check:batch" or "record:begin" or "apply:batch"));
        var batch = Assert.Single(world.Mods.Batches);
        Assert.Equal(
            [(ModBatchEntryRole.Remove, "old"), (ModBatchEntryRole.Change, "up"), (ModBatchEntryRole.Install, "added")],
            batch.Command.Entries.Select(entry => (entry.Role, entry.ModId)));
        // A switch never asks for the repair-only absent-file rule.
        Assert.DoesNotContain(batch.Command.Entries, entry => entry.Role == ModBatchEntryRole.Repair);
        // The caller's token reaches the transaction, which honours it only until its files are prepared (O8).
        Assert.Equal(cancel.Token, batch.Token);
        var record = Assert.Single(world.Store.Switches);
        Assert.True(record.IsOneTransaction);
        Assert.Equal(ProfileSwitchState.Completed, record.State);
        Assert.Equal((3, 3), (record.StepsDone, record.StepsTotal));
        Assert.True(ProfileRules.SameReleases(record.Target, target));
        Assert.Equal(["keep", "old", "up"], record.Before.Select(entry => entry.ModId));
        // One update at the end; there is no progress per step any more.
        var update = Assert.Single(world.Store.Updates);
        Assert.Equal((ProfileSwitchState.Completed, 3, "Succeeded"), (update.State, update.Done, update.Outcome));
        // The changed mods were verified at the end.
        Assert.Contains("verify:up", world.Calls);
        Assert.Contains("verify:added", world.Calls);
        Assert.False(world.Store.LockHeldHere);
    }

    [Fact]
    public async Task ATargetThatAlreadyMatchesChangesNothing()
    {
        var world = new SwitchWorld();
        var entry = world.Install("same", "1.0.0");

        var plan = await world.Service.PlanAsync(world.Request(entry), Token);
        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchAvailability.NothingToChange, plan.Availability);
        Assert.Equal(ProfileSwitchOutcome.NotOffered, result.Outcome);
        Assert.Empty(world.Store.Switches);
        Assert.Empty(world.Mods.Checks);
        Assert.Empty(world.Mods.Batches);
    }

    [Theory]
    [InlineData(VerifiedItemState.Modified)]
    [InlineData(VerifiedItemState.Missing)]
    [InlineData(VerifiedItemState.Unexpected)]
    public async Task ChangedMissingOrUnexpectedFilesOfAModThatWouldBeRemovedStopTheSwitchBeforeAnything(VerifiedItemState state)
    {
        var world = new SwitchWorld();
        var old = world.Install("old", "1.0.0");
        world.Verification.Reports["old"] = () => SwitchWorld.ScriptedVerification.Damaged(old, state, "Old/Old.dll");

        var plan = await world.Service.PlanAsync(world.Request(), Token);
        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchAvailability.BlockedByFiles, plan.Availability);
        var blocked = Assert.Single(plan.Blocked);
        Assert.Equal("old", blocked.ModId);
        Assert.Equal("Old/Old.dll", Assert.Single(blocked.Report.Findings).Path);
        Assert.Equal(ProfileSwitchOutcome.NotOffered, result.Outcome);
        Assert.Empty(world.Mods.Batches);
        Assert.Empty(world.Store.Switches);
    }

    [Fact]
    public async Task AMissingFileOfAModThatWouldBeUpdatedStopsTheSwitchToo()
    {
        var world = new SwitchWorld();
        var current = world.Install("mod", "1.0.0");
        var newer = SwitchWorld.Entry("mod", "2.0.0");
        world.List(newer);
        world.Verification.Reports["mod"] = () => SwitchWorld.ScriptedVerification.Damaged(current, VerifiedItemState.Missing, "Mod/Mod.dll");

        var plan = await world.Service.PlanAsync(world.Request(newer), Token);

        Assert.Equal(ProfileSwitchAvailability.BlockedByFiles, plan.Availability);
        Assert.Empty(world.Mods.Checks);
    }

    [Theory]
    [InlineData(VerificationStatus.Busy)]
    [InlineData(VerificationStatus.RecoveryPending)]
    [InlineData(VerificationStatus.Unavailable)]
    public async Task AModThatCannotBeComparedIsNotVerifiedAndBlocks(VerificationStatus status)
    {
        var world = new SwitchWorld();
        world.Install("old", "1.0.0");
        world.Verification.Reports["old"] = () => InstallationVerificationReport.WithoutComparison(status);

        var plan = await world.Service.PlanAsync(world.Request(), Token);

        Assert.Equal(ProfileSwitchAvailability.NotVerified, plan.Availability);
    }

    [Fact]
    public async Task AVerificationOfAnotherInstallationThanTheRecordedOneBlocks()
    {
        var world = new SwitchWorld();
        world.Install("old", "1.0.0");
        world.Verification.Reports["old"] = () => SwitchWorld.ScriptedVerification.Intact(SwitchWorld.Entry("old", "1.0.0", variant: 9));

        var plan = await world.Service.PlanAsync(world.Request(), Token);

        Assert.Equal(ProfileSwitchAvailability.NotVerified, plan.Availability);
    }

    [Fact]
    public async Task AReleaseThatIsNotListedExactlyIsNamedAndNothingIsSubstituted()
    {
        var world = new SwitchWorld();
        var missing = SwitchWorld.Entry("gone", "1.0.0");
        var otherPackage = SwitchWorld.Entry("repacked", "1.0.0");
        world.List(SwitchWorld.Entry("repacked", "1.0.0", variant: 2));
        // A newer release of the missing mod exists; it is not taken instead.
        world.List(SwitchWorld.Entry("gone", "2.0.0"));
        var ineligible = SwitchWorld.Entry("needs", "1.0.0");
        world.List(ineligible, requiredGames: [SwitchWorld.Game, "cloverpit"]);
        world.RequiredGame = Launcher.Core.Mods.RequiredGameState.Missing;

        var plan = await world.Service.PlanAsync(world.Request(missing, otherPackage, ineligible), Token);
        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchAvailability.ReleasesUnavailable, plan.Availability);
        Assert.Equal(
            [
                ("gone", ProfileEntryUnavailableReason.NotInCatalog),
                ("needs", ProfileEntryUnavailableReason.NotEligible),
                ("repacked", ProfileEntryUnavailableReason.PackageDiffers)
            ],
            plan.Unavailable.Select(entry => (entry.Entry.ModId, entry.Reason)));
        Assert.Equal(ProfileSwitchOutcome.NotOffered, result.Outcome);
        Assert.Empty(world.Mods.Batches);
        Assert.Equal(0, world.Queue.EnqueueCalls);
    }

    [Theory]
    [InlineData(CatalogTrust.Unsigned)]
    [InlineData(CatalogTrust.DevelopmentFixture)]
    public async Task AnInstallationNeedsASignedCatalog(CatalogTrust trust)
    {
        var world = new SwitchWorld();
        var entry = SwitchWorld.Entry("mod", "1.0.0");
        world.List(entry);
        world.Catalog.Trust = trust;

        var plan = await world.Service.PlanAsync(world.Request(entry), Token);

        Assert.Equal(ProfileSwitchAvailability.SignedCatalogRequired, plan.Availability);
        Assert.Empty(world.Mods.Checks);
    }

    /// <summary>
    /// Owner decision D4: a switch that installs and finds no signed catalog in this session loads
    /// it itself through the catalog service (no refresh: the same call as the installation
    /// service), reports that it does, and then plans as usual. The confirmed switch does not load
    /// it a second time.
    /// </summary>
    [Fact]
    public async Task ASwitchThatInstallsLoadsTheSignedCatalogItselfWhenNoneIsLoaded()
    {
        var world = new SwitchWorld();
        world.Install("old", "1.0.0");
        var add = SwitchWorld.Entry("new", "1.0.0");
        world.List(add);
        world.Catalog.Loaded = false;
        var progress = new ProgressRecorder();

        var plan = await world.Service.PlanAsync(world.Request(add), progress, Token);

        Assert.Equal(ProfileSwitchAvailability.Available, plan.Availability);
        Assert.Null(plan.CatalogLoad);
        Assert.Equal(1, world.Catalog.LoadCalls);
        Assert.Equal([false], world.Catalog.Refreshes);
        Assert.Equal(
            [ProfileSwitchPhase.LoadingCatalog, ProfileSwitchPhase.Checking],
            progress.Reports.Select(report => report.Phase));
        Assert.Single(world.Mods.Checks);
        // Every release is listed by the loaded catalog, so an undo could put the removed one back.
        Assert.Empty(plan.NotRestorable);

        var result = await world.Service.SwitchAsync(plan, null, Token);
        Assert.Equal(ProfileSwitchOutcome.Switched, result.Outcome);
        Assert.Equal(1, world.Catalog.LoadCalls);
    }

    /// <summary>
    /// Owner decision D5: the switch record is written with the signed catalog's display names of
    /// the mods before and after the switch, so the note after an interruption can name them
    /// without a catalog. A listed mod that the switch does not touch is not named with it.
    /// </summary>
    [Fact]
    public async Task TheSwitchRecordKeepsTheSignedCatalogsNamesOfItsOwnModsOnly()
    {
        var world = new SwitchWorld();
        world.Install("old", "1.0.0");
        var add = SwitchWorld.Entry("new", "1.0.0");
        world.List(add);
        world.List(SwitchWorld.Entry("unrelated", "1.0.0"));

        var plan = await world.Service.PlanAsync(world.Request(add), Token);
        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.Switched, result.Outcome);
        var record = Assert.Single(world.Store.Switches);
        Assert.Equal(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["new"] = "Mod new", ["old"] = "Mod old" },
            world.Store.SwitchNames[record.Id]);
    }

    /// <summary>
    /// Owner decision D5: names come only from a catalog that may authorize installs. A switch
    /// that only removes runs with a catalog that is not signed, or none, and its record is then
    /// written without names (the IDs are shown).
    /// </summary>
    [Theory]
    [InlineData(CatalogTrust.Unsigned)]
    [InlineData(CatalogTrust.DevelopmentFixture)]
    public async Task ACatalogThatIsNotSignedGivesTheSwitchRecordNoNames(CatalogTrust trust)
    {
        var world = new SwitchWorld();
        world.Install("old", "1.0.0");
        world.Catalog.Trust = trust;

        var plan = await world.Service.PlanAsync(world.Request(), Token);
        await world.Service.SwitchAsync(plan, null, Token);

        var record = Assert.Single(world.Store.Switches);
        Assert.Empty(world.Store.SwitchNames[record.Id]!);
    }

    /// <summary>
    /// Owner decision D4: when the switch's own load gives no signed catalog (offline, a signature
    /// that does not verify, a rollback, a catalog that is not signed, no source, an unexpected
    /// failure), the switch is refused with the load's result and nothing is changed: no check, no
    /// download, no switch record, no transaction.
    /// </summary>
    [Theory]
    [InlineData("offline")]
    [InlineData("signature")]
    [InlineData("rollback")]
    [InlineData("cached-unsigned")]
    [InlineData("unsigned")]
    [InlineData("not-configured")]
    [InlineData("throws")]
    public async Task ASwitchWhoseCatalogLoadGivesNoSignedCatalogIsRefusedAndChangesNothing(string kind)
    {
        var world = new SwitchWorld();
        world.Install("old", "1.0.0");
        var add = SwitchWorld.Entry("new", "1.0.0");
        world.List(add);
        world.Catalog.Loaded = false;
        var snapshot = world.Catalog.Snapshot;
        world.Catalog.OnLoad = kind switch
        {
            "offline" => () => CatalogLoadResult.Failed(CatalogFailureKind.Network, CatalogTrust.Unsigned),
            "signature" => () => CatalogLoadResult.Failed(CatalogFailureKind.SignatureInvalid, CatalogTrust.Unsigned),
            "rollback" => () => CatalogLoadResult.Failed(CatalogFailureKind.Rollback, CatalogTrust.Unsigned),
            "cached-unsigned" => () => CatalogLoadResult.CachedAfterFailure(snapshot, DateTimeOffset.UnixEpoch, CatalogFailureKind.SignatureInvalid, CatalogTrust.Unsigned),
            "unsigned" => () => CatalogLoadResult.Loaded(snapshot, DateTimeOffset.UnixEpoch, CatalogTrust.Unsigned),
            "not-configured" => () => CatalogLoadResult.NotConfigured,
            _ => () => throw new HttpRequestException("secret host detail")
        };
        var recordedBefore = world.Recorded.Values.ToList();

        var plan = await world.Service.PlanAsync(world.Request(add), Token);
        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchAvailability.SignedCatalogRequired, plan.Availability);
        var load = Assert.IsType<CatalogLoadResult>(plan.CatalogLoad);
        Assert.False(load.Trust.GrantsInstallAuthority());
        switch (kind)
        {
            case "offline":
                Assert.Equal((CatalogLoadStatus.Failed, CatalogFailureKind.Network), (load.Status, load.Failure));
                break;
            case "signature":
                Assert.Equal((CatalogLoadStatus.Failed, CatalogFailureKind.SignatureInvalid), (load.Status, load.Failure));
                break;
            case "throws":
                Assert.Equal((CatalogLoadStatus.Failed, CatalogFailureKind.None), (load.Status, load.Failure));
                // The exception's type is passed on for the caller's log; its message never is.
                Assert.Equal(typeof(HttpRequestException).FullName, plan.CatalogLoadExceptionType);
                break;
        }

        if (kind != "throws")
        {
            Assert.Null(plan.CatalogLoadExceptionType);
        }

        Assert.Equal(ProfileSwitchOutcome.NotOffered, result.Outcome);
        Assert.Empty(world.Mods.Checks);
        Assert.Empty(world.Mods.Batches);
        Assert.Equal(0, world.Queue.EnqueueCalls);
        Assert.Empty(world.Store.Switches);
        Assert.DoesNotContain("record:begin", world.Calls);
        Assert.Equal(recordedBefore, world.Recorded.Values.ToList());
        Assert.All(world.Catalog.Refreshes, Assert.False);
    }

    /// <summary>
    /// Owner decision D4, parity with the installer: what decides is the trust of the result, not
    /// how it was obtained. A catalog kept from the cache after a failed refresh that is still
    /// signed grants installation, so the switch plans; only one that is not signed is refused.
    /// </summary>
    [Fact]
    public async Task ACachedCatalogThatIsStillSignedLetsTheSwitchPlan()
    {
        var world = new SwitchWorld();
        world.Install("old", "1.0.0");
        var add = SwitchWorld.Entry("new", "1.0.0");
        world.List(add);
        world.Catalog.Loaded = false;
        var snapshot = world.Catalog.Snapshot;
        world.Catalog.OnLoad = () => CatalogLoadResult.CachedAfterFailure(snapshot, DateTimeOffset.UnixEpoch, CatalogFailureKind.Network, CatalogTrust.Signed);

        var plan = await world.Service.PlanAsync(world.Request(add), Token);

        Assert.Equal(ProfileSwitchAvailability.Available, plan.Availability);
        Assert.Null(plan.CatalogLoad);
        Assert.Null(plan.CatalogLoadExceptionType);
        Assert.Equal(1, world.Catalog.LoadCalls);
        Assert.Single(world.Mods.Checks);
        var result = await world.Service.SwitchAsync(plan, null, Token);
        Assert.Equal(ProfileSwitchOutcome.Switched, result.Outcome);
    }

    [Fact]
    public async Task ASwitchThatOnlyRemovesNeedsNoCatalog()
    {
        var world = new SwitchWorld();
        world.Install("old", "1.0.0");
        world.Catalog.Loaded = false;

        var plan = await world.Service.PlanAsync(world.Request(), Token);
        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.Switched, result.Outcome);
        Assert.Empty(world.Recorded);
        // Nothing is installed, so the catalog is not loaded either (owner decision D4).
        Assert.Equal(0, world.Catalog.LoadCalls);
        Assert.Equal(ModBatchEntryRole.Remove, Assert.Single(Assert.Single(world.Mods.Batches).Command.Entries).Role);
        // Without a catalog nothing that is removed could be put back by an undo, and the plan says so.
        Assert.Equal("old", Assert.Single(plan.NotRestorable).ModId);
    }

    [Fact]
    public async Task UnreadableRecordsAnotherFolderAndAnInvalidTargetAreRefused()
    {
        var world = new SwitchWorld();
        world.Releases.Available = false;
        Assert.Equal(ProfileSwitchAvailability.RecordsUnavailable, (await world.Service.PlanAsync(world.Request(), Token)).Availability);

        world.Releases.Available = true;
        world.Releases.RootPath = Path.Combine(SwitchWorld.Root, "elsewhere");
        Assert.Equal(ProfileSwitchAvailability.GameUnavailable, (await world.Service.PlanAsync(world.Request(), Token)).Availability);

        world.Releases.RootPath = SwitchWorld.Root;
        var invalid = new ProfileEntry("Not An Id", "1.0.0", SwitchWorld.Hash("x", "1"));
        Assert.Equal(ProfileSwitchAvailability.InvalidTarget, (await world.Service.PlanAsync(world.Request(invalid), Token)).Availability);
        var duplicate = SwitchWorld.Entry("dup", "1.0.0");
        Assert.Equal(
            ProfileSwitchAvailability.InvalidTarget,
            (await world.Service.PlanAsync(world.Request(duplicate, duplicate with { Version = "2.0.0" }), Token)).Availability);
    }

    [Theory]
    [InlineData(InstallationConflictKind.OwnedByOtherMod, "kept")]
    [InlineData(InstallationConflictKind.UnmanagedFile, null)]
    [InlineData(InstallationConflictKind.ReparsePoint, null)]
    [InlineData(InstallationConflictKind.DuplicateDestinationInBatch, null)]
    [InlineData(InstallationConflictKind.PathKindChangeInBatch, null)]
    public async Task ARefusalOfTheTransactionsAdvanceCheckStopsTheSwitchBeforeAnything(InstallationConflictKind kind, string? owner)
    {
        var world = new SwitchWorld();
        world.Install("old", "1.0.0");
        world.Install("kept", "1.0.0");
        var added = SwitchWorld.Entry("new", "1.0.0");
        world.List(added);
        world.Mods.CheckResult = new InstallationResult(
            InstallationOutcome.Conflict, "A file is in the way.", null, [new InstallationConflict("New/New.dll", kind, owner, "new")]);

        var plan = await world.Service.PlanAsync(world.Request(added, SwitchWorld.Entry("kept", "1.0.0")), Token);
        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchAvailability.InstallCheckFailed, plan.Availability);
        Assert.Equal("new", plan.CheckFailureModId);
        Assert.Equal(InstallationOutcome.Conflict, plan.CheckFailure!.Outcome);
        Assert.Equal(ProfileSwitchOutcome.NotOffered, result.Outcome);
        Assert.Empty(world.Mods.Batches);
        Assert.Empty(world.Store.Switches);
    }

    [Fact]
    public async Task ARefusalThatNamesSeveralChangesNamesNoSingleMod()
    {
        var world = new SwitchWorld();
        var first = SwitchWorld.Entry("first", "1.0.0");
        var second = SwitchWorld.Entry("second", "1.0.0");
        world.List(first);
        world.List(second);
        world.Mods.CheckResult = new InstallationResult(
            InstallationOutcome.Conflict,
            "Two entries place the same file.",
            null,
            [
                new InstallationConflict("Shared/Shared.dll", InstallationConflictKind.DuplicateDestinationInBatch, null, "first"),
                new InstallationConflict("Shared/Shared.dll", InstallationConflictKind.DuplicateDestinationInBatch, null, "second")
            ]);

        var plan = await world.Service.PlanAsync(world.Request(first, second), Token);

        Assert.Equal(ProfileSwitchAvailability.InstallCheckFailed, plan.Availability);
        Assert.Null(plan.CheckFailureModId);
        Assert.Equal(2, plan.CheckFailure!.Conflicts.Count);
    }

    [Fact]
    public async Task PackagesThatAreNotDownloadedAreListedThenQueuedAfterTheConfirmationAndCheckedAgain()
    {
        var world = new SwitchWorld();
        var added = SwitchWorld.Entry("new", "1.0.0");
        world.List(added, downloaded: false);
        var service = world.Service;

        var plan = await service.PlanAsync(world.Request(added), Token);

        Assert.Equal(ProfileSwitchAvailability.Available, plan.Availability);
        var download = Assert.Single(plan.Downloads);
        Assert.Equal(("new", "1.0.0", 2048L), (download.ModId, download.Version, download.SizeBytes));
        // Nothing could be checked in advance yet, and nothing was queued before the confirmation.
        Assert.Empty(world.Mods.Checks);
        Assert.Equal(0, world.Queue.EnqueueCalls);

        var result = await service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.Switched, result.Outcome);
        Assert.Equal(1, world.Queue.EnqueueCalls);
        Assert.Single(world.Mods.Checks);
        Assert.True(world.Calls.IndexOf("check:batch") < world.Calls.IndexOf("apply:batch"));
    }

    [Fact]
    public async Task AFailedDownloadEndsTheSwitchWithNothingChanged()
    {
        var world = new SwitchWorld();
        world.Install("old", "1.0.0");
        var added = SwitchWorld.Entry("new", "1.0.0");
        world.List(added, downloaded: false);
        world.Queue.Succeeds = false;
        var plan = await world.Service.PlanAsync(world.Request(added), Token);

        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.PackagesUnavailable, result.Outcome);
        Assert.False(result.GameWasChanged);
        Assert.Null(result.Batch);
        Assert.Empty(world.Mods.Batches);
        Assert.Empty(world.Store.Switches);
    }

    [Fact]
    public async Task RecordsThatChangedAfterTheConfirmationChangeNothing()
    {
        var world = new SwitchWorld();
        world.Install("old", "1.0.0");
        var plan = await world.Service.PlanAsync(world.Request(), Token);
        world.Install("appeared", "1.0.0");

        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.PlanChanged, result.Outcome);
        Assert.False(result.GameWasChanged);
        Assert.Empty(world.Mods.Batches);
    }

    [Fact]
    public async Task AnAdvanceCheckThatFindsTheRecordsChangedReportsAChangedPlanAndRecordsNothing()
    {
        var world = new SwitchWorld();
        world.Install("old", "1.0.0");
        var plan = await world.Service.PlanAsync(world.Request(), Token);
        world.Mods.CheckResult = new InstallationResult(InstallationOutcome.PlanChanged, "The records changed.");

        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.PlanChanged, result.Outcome);
        Assert.False(result.GameWasChanged);
        Assert.Empty(world.Mods.Batches);
        Assert.Empty(world.Store.Switches);
    }

    [Fact]
    public async Task AKeptModChangedAfterTheAdvanceCheckIsFoundBeforeAnythingIsRecorded()
    {
        var world = new SwitchWorld();
        world.Install("old", "1.0.0");
        var kept = world.Install("kept", "1.0.0");
        var plan = await world.Service.PlanAsync(world.Request(kept), Token);
        // Another window updates the mod the switch keeps; it is no entry of the transaction.
        world.Mods.AfterCheck = () => world.Recorded["kept"] = SwitchWorld.Entry("kept", "2.0.0");

        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.PlanChanged, result.Outcome);
        Assert.Empty(world.Mods.Batches);
        Assert.Empty(world.Store.Switches);
    }

    [Fact]
    public async Task ACatalogThatChangedWhileThePackagesDownloadChangesNothing()
    {
        var world = new SwitchWorld();
        var added = SwitchWorld.Entry("new", "1.0.0");
        world.List(added, downloaded: false);
        world.Queue.OnEnqueue = () => world.Catalog.Revision++;
        var plan = await world.Service.PlanAsync(world.Request(added), Token);

        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.PlanChanged, result.Outcome);
        Assert.Empty(world.Mods.Batches);
        Assert.Empty(world.Mods.Checks);
    }

    [Theory]
    [InlineData(InstallationOutcome.Conflict, ProfileSwitchOutcome.SwitchFailed, ProfileSwitchState.NotApplied)]
    [InlineData(InstallationOutcome.Rejected, ProfileSwitchOutcome.SwitchFailed, ProfileSwitchState.NotApplied)]
    [InlineData(InstallationOutcome.RolledBack, ProfileSwitchOutcome.SwitchFailed, ProfileSwitchState.NotApplied)]
    [InlineData(InstallationOutcome.Busy, ProfileSwitchOutcome.SwitchFailed, ProfileSwitchState.NotApplied)]
    [InlineData(InstallationOutcome.Cancelled, ProfileSwitchOutcome.Cancelled, ProfileSwitchState.Cancelled)]
    [InlineData(InstallationOutcome.PlanChanged, ProfileSwitchOutcome.PlanChanged, ProfileSwitchState.NotApplied)]
    [InlineData(InstallationOutcome.RecoveryRequired, ProfileSwitchOutcome.SwitchFailed, ProfileSwitchState.Failed)]
    public async Task ATransactionThatDoesNotCommitLeavesNoHalfSwitchedGame(
        InstallationOutcome outcome,
        ProfileSwitchOutcome expected,
        ProfileSwitchState state)
    {
        var world = new SwitchWorld();
        world.Install("a", "1.0.0");
        world.Install("b", "1.0.0");
        world.Install("c", "1.0.0");
        var before = world.Recorded.Values.ToList();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            world.Mods.BatchResults.Enqueue(new InstallationResult(outcome, "The transaction's own message."));
        }

        var plan = await world.Service.PlanAsync(world.Request(), Token);

        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(expected, result.Outcome);
        Assert.False(result.GameWasChanged);
        Assert.Equal(outcome, result.Batch!.Outcome);
        Assert.Null(result.ExceptionType);
        // Nothing but the whole transaction: no step was made on its own.
        Assert.True(ProfileRules.SameReleases(before, [.. world.Recorded.Values]));
        Assert.True(ProfileRules.SameReleases(before, result.After!));
        Assert.Empty(result.Differences);
        var record = Assert.Single(world.Store.Switches);
        Assert.True(record.IsOneTransaction);
        Assert.Equal(state, record.State);
        Assert.Equal(0, record.StepsDone);
        Assert.Equal(outcome.ToString(), record.LastOutcome);
        // Only recovery required keeps the record open: the journal still holds the transaction.
        Assert.Equal(outcome == InstallationOutcome.RecoveryRequired, record.IsOpen);
    }

    [Fact]
    public async Task ATransactionThatThrowsIsReportedByTypeWithoutItsMessageAndKeepsTheRecordOpen()
    {
        var world = new SwitchWorld();
        world.Install("a", "1.0.0");
        world.Mods.BatchFailure = new IOException("C:\\Users\\someone\\secret");
        var plan = await world.Service.PlanAsync(world.Request(), Token);

        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.SwitchFailed, result.Outcome);
        Assert.Equal(typeof(IOException).FullName, result.ExceptionType);
        Assert.DoesNotContain("secret", result.Batch!.Message, StringComparison.Ordinal);
        Assert.False(result.GameWasChanged);
        // Nothing is known about the transaction, so the record stays open for the next start.
        var record = Assert.Single(world.Store.Switches);
        Assert.Equal(ProfileSwitchState.Failed, record.State);
        Assert.Equal(nameof(ProfileSwitchOutcome.SwitchFailed), record.LastOutcome);
    }

    [Fact]
    public async Task CancellingWhileThePackagesDownloadChangesNothingAndRecordsNothing()
    {
        var world = new SwitchWorld();
        var added = SwitchWorld.Entry("new", "1.0.0");
        world.List(added, downloaded: false);
        using var cancel = new CancellationTokenSource();
        world.Queue.OnEnqueue = cancel.Cancel;
        var plan = await world.Service.PlanAsync(world.Request(added), Token);

        var result = await world.Service.SwitchAsync(plan, null, cancel.Token);

        Assert.Equal(ProfileSwitchOutcome.Cancelled, result.Outcome);
        Assert.Empty(world.Store.Switches);
        Assert.Empty(world.Mods.Batches);
    }

    [Fact]
    public async Task CancellingAfterTheRecordWasWrittenAndBeforeTheTransactionChangesNothing()
    {
        var world = new SwitchWorld();
        world.Install("a", "1.0.0");
        using var cancel = new CancellationTokenSource();
        world.Store.AfterBegin = cancel.Cancel;
        var plan = await world.Service.PlanAsync(world.Request(), Token);

        var result = await world.Service.SwitchAsync(plan, null, cancel.Token);

        Assert.Equal(ProfileSwitchOutcome.Cancelled, result.Outcome);
        Assert.False(result.GameWasChanged);
        Assert.Empty(world.Mods.Batches);
        var record = Assert.Single(world.Store.Switches);
        Assert.Equal(ProfileSwitchState.Cancelled, record.State);
        Assert.False(record.IsOpen);
    }

    [Fact]
    public async Task ABusyTransactionIsTriedAgainForABoundedTime()
    {
        var busy = new InstallationResult(InstallationOutcome.Busy, "Busy.");
        var world = new SwitchWorld();
        world.Install("a", "1.0.0");
        world.Mods.BatchResults.Enqueue(busy);
        world.Mods.BatchResults.Enqueue(busy);
        var plan = await world.Service.PlanAsync(world.Request(), Token);
        Assert.Equal(ProfileSwitchOutcome.Switched, (await world.Service.SwitchAsync(plan, null, Token)).Outcome);
        Assert.Equal(3, world.Mods.Batches.Count);

        var exhausted = new SwitchWorld();
        exhausted.Install("a", "1.0.0");
        for (var attempt = 0; attempt < 4; attempt++)
        {
            exhausted.Mods.BatchResults.Enqueue(busy);
        }

        var second = await exhausted.Service.PlanAsync(exhausted.Request(), Token);
        var result = await exhausted.Service.SwitchAsync(second, null, Token);
        Assert.Equal(ProfileSwitchOutcome.SwitchFailed, result.Outcome);
        Assert.Equal(InstallationOutcome.Busy, result.Batch!.Outcome);
        Assert.Equal(3, exhausted.Mods.Batches.Count);
    }

    [Fact]
    public async Task RecordsChangedByOthersAfterTheCommitAreReportedNotHidden()
    {
        var world = new SwitchWorld();
        world.Install("a", "1.0.0");
        world.Install("b", "1.0.0");
        world.Mods.AfterBatch = () => world.Recorded["intruder"] = SwitchWorld.Entry("intruder", "1.0.0");
        var plan = await world.Service.PlanAsync(world.Request(), Token);

        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.PlanChanged, result.Outcome);
        Assert.True(result.GameWasChanged);
        Assert.Equal(["intruder"], result.After!.Select(entry => entry.ModId));
        // The transaction committed, so nothing of the switch is left open: the record is closed
        // with the last outcome PlanChanged, and a reload offers no "finishes or undoes it" banner.
        Assert.True(result.RecordClosed);
        var record = Assert.Single(world.Store.Switches);
        Assert.Equal(ProfileSwitchState.Completed, record.State);
        Assert.Equal((record.Id, ProfileSwitchState.Completed, plan.Changes.Count, (string?)nameof(ProfileSwitchOutcome.PlanChanged)), world.Store.Updates[^1]);
        var reloaded = world.Store.Load(SwitchWorld.Game);
        Assert.Null(reloaded.OpenSwitch);
        Assert.False(reloaded.SwitchRecordDamaged);
    }

    [Fact]
    public async Task AFolderThatIsNoLongerRegisteredAfterTheCommitIsReportedAsUnknownNotAsDone()
    {
        var world = new SwitchWorld();
        world.Install("a", "1.0.0");
        world.Mods.AfterBatch = () => world.Releases.RootPath = Path.Combine(SwitchWorld.Root, "moved");
        var plan = await world.Service.PlanAsync(world.Request(), Token);

        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.PlanChanged, result.Outcome);
        Assert.True(result.GameWasChanged);
        // Not an empty list (which would read as "everything removed"): what is installed is unknown.
        Assert.Null(result.After);
        // The transaction committed: the record is closed, not left open as if it needed recovery.
        Assert.Equal(ProfileSwitchState.Completed, Assert.Single(world.Store.Switches).State);
        Assert.Null(world.Store.Load(SwitchWorld.Game).OpenSwitch);
    }

    [Fact]
    public async Task ASwitchLockHeldByAnotherWindowChangesNothing()
    {
        var world = new SwitchWorld();
        world.Install("a", "1.0.0");
        var plan = await world.Service.PlanAsync(world.Request(), Token);
        world.Store.LockHeldElsewhere = true;

        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.BusyElsewhere, result.Outcome);
        Assert.Empty(world.Mods.Batches);
        Assert.Empty(world.Store.Switches);
    }

    [Fact]
    public async Task ARecordThatCannotBeWrittenBeforeTheTransactionChangesNothing()
    {
        var world = new SwitchWorld();
        world.Install("a", "1.0.0");
        world.Store.BeginFailure = new IOException("disk full");
        var plan = await world.Service.PlanAsync(world.Request(), Token);

        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.RecordUnavailable, result.Outcome);
        Assert.Equal(typeof(IOException).FullName, result.ExceptionType);
        Assert.Empty(world.Mods.Batches);
    }

    [Fact]
    public async Task AnEndThatCannotBeRecordedStillReportsTheCommittedSwitch()
    {
        var world = new SwitchWorld();
        world.Install("a", "1.0.0");
        world.Install("b", "1.0.0");
        world.Store.FailUpdate = 1;
        var plan = await world.Service.PlanAsync(world.Request(), Token);

        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.Switched, result.Outcome);
        Assert.False(result.RecordClosed);
        Assert.Single(world.Mods.Batches);
        Assert.Empty(world.Recorded);
    }

    [Fact]
    public async Task TheFinalCheckDecidesBetweenSwitchedWithFindingsAndUnconfirmed()
    {
        var world = new SwitchWorld();
        var added = SwitchWorld.Entry("new", "1.0.0");
        world.List(added);
        world.Verification.After["new"] = SwitchWorld.ScriptedVerification.Damaged(added, VerifiedItemState.Modified, "New/New.dll");
        var plan = await world.Service.PlanAsync(world.Request(added), Token);
        var findings = await world.Service.SwitchAsync(plan, null, Token);
        Assert.Equal(ProfileSwitchOutcome.SwitchedWithFindings, findings.Outcome);
        Assert.Equal("new", Assert.Single(findings.Differences).ModId);

        var other = new SwitchWorld();
        other.List(added);
        other.Verification.After["new"] = InstallationVerificationReport.WithoutComparison(VerificationStatus.Busy);
        var second = await other.Service.PlanAsync(other.Request(added), Token);
        var unconfirmed = await other.Service.SwitchAsync(second, null, Token);
        Assert.Equal(ProfileSwitchOutcome.SwitchedUnconfirmed, unconfirmed.Outcome);
        Assert.False(unconfirmed.FilesCompared);
    }

    [Fact]
    public async Task AFailingProgressListenerDoesNotEndASwitch()
    {
        var world = new SwitchWorld();
        world.Install("a", "1.0.0");
        var plan = await world.Service.PlanAsync(world.Request(), Token);

        var result = await world.Service.SwitchAsync(plan, new ProgressRecorder(_ => throw new InvalidOperationException("listener")), Token);

        Assert.Equal(ProfileSwitchOutcome.Switched, result.Outcome);
    }

    [Fact]
    public async Task ProgressNamesThePhasesAndTheNumberOfChangesWithoutSteps()
    {
        var world = new SwitchWorld();
        world.Install("a", "1.0.0");
        world.Install("b", "1.0.0");
        var plan = await world.Service.PlanAsync(world.Request(), Token);
        var progress = new ProgressRecorder();

        await world.Service.SwitchAsync(plan, progress, Token);

        Assert.Equal(
            [(ProfileSwitchPhase.Checking, 2), (ProfileSwitchPhase.Changing, 2), (ProfileSwitchPhase.Verifying, 2)],
            progress.Reports.Select(report => (report.Phase, report.Total)));
    }

    [Fact]
    public async Task AnUndoRecordsNoProfileAndTargetsTheEarlierMods()
    {
        var world = new SwitchWorld();
        var earlier = world.Install("a", "1.0.0");
        world.Recorded.Clear();
        var request = new ProfileSwitchRequest(SwitchWorld.Game, SwitchWorld.Root, ProfileSwitchOrigin.Undo, null, "Challenge run", [earlier]);
        var plan = await world.Service.PlanAsync(request, Token);

        var result = await world.Service.SwitchAsync(plan, null, Token);

        Assert.Equal(ProfileSwitchOutcome.Switched, result.Outcome);
        var record = Assert.Single(world.Store.Switches);
        Assert.Null(record.ProfileId);
        Assert.Equal([earlier], record.Target);
    }
}
