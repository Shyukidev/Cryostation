using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Core.Installations;
using Launcher.Core.Mods;

namespace Launcher.Core.Tests.Installations;

/// <summary>
/// The rules of a repair against scripted verification, install, catalog and download services.
/// No file is touched: the game folder named here does not exist and is only passed on. What the
/// real batch transaction does to files is covered by the installer tests.
/// </summary>
public sealed class ModRepairServiceTests
{
    private const string Game = "inscryption";
    private const string Mod = "sample-mod";
    private const string InstalledHash = "1111111111111111111111111111111111111111111111111111111111111111";
    private const string NewerHash = "2222222222222222222222222222222222222222222222222222222222222222";

    private const System.Reflection.BindingFlags AnyMember =
        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance
        | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "cryostation-repair-fixture-not-created");

    [Fact]
    public async Task TheRepairChecksTwiceThenAppliesOneRepairEntryForTheInstalledRelease()
    {
        var world = new World();
        using var cancellation = new CancellationTokenSource();

        var result = await world.Service.RepairAsync(world.Command, null, cancellation.Token);

        Assert.Equal(ModRepairOutcome.Repaired, result.Outcome);
        Assert.True(result.GameWasChanged);
        // Verified before and after obtaining the package, checked in advance, then one transaction.
        Assert.Equal(["verify", "verify", "check", "apply", "verify"], world.Calls);
        var apply = Assert.Single(world.Mods.Applies);
        Assert.Equal((Game, Root), (apply.Command.GameId, apply.Command.GameRootPath));
        var entry = Assert.Single(apply.Command.Entries);
        Assert.Equal(ModBatchEntryRole.Repair, entry.Role);
        Assert.Equal(Mod, entry.ModId);
        // The catalog's newest release is 2.0.0; a repair installs what was installed, with its own bytes.
        Assert.Equal("1.0.0", entry.Version);
        Assert.Equal("1.0.0", entry.ExpectedVersion);
        Assert.Equal(InstalledHash, entry.ExpectedPackageSha256);
        Assert.Equal(world.InstalledDownload.Id, entry.DownloadId);
        // The advance check is asked about exactly the transaction that follows.
        Assert.Equal(apply.Command, Assert.Single(world.Mods.Checks).Command);
        // O8: the transaction receives the caller's token; it honours it until its files are prepared.
        Assert.Equal(cancellation.Token, apply.Token);
        // The catalog is the one this session has loaded; the source is never asked.
        Assert.Equal(0, world.Catalog.LoadCalls);
        Assert.True(world.Catalog.LoadedReads > 0);
    }

    [Fact]
    public void TheAbsentFileRuleCanOnlyBeAskedForByARepairEntry()
    {
        // O5: the sequential repair path is gone; a normal uninstall cannot carry the rule.
        foreach (var type in new[] { typeof(ModUninstallCommand), typeof(ModUninstallationRequest) })
        {
            Assert.Null(type.GetProperty("ReleaseAbsentFiles", AnyMember));
            Assert.Null(type.GetMethod("ForRepair", AnyMember));
        }

        // The repair entries' factories are internal (security review L2).
        Assert.True(typeof(ModBatchCommandEntry).GetMethod("ForRepair", AnyMember)!.IsAssembly);
        Assert.True(typeof(ModBatchRequestEntry).GetMethod("ForRepair", AnyMember)!.IsAssembly);

        var repair = ModBatchCommandEntry.ForRepair(Mod, "1.0.0", InstalledHash, Guid.NewGuid());
        Assert.Equal(ModBatchEntryRole.Repair, repair.Role);
        Assert.Equal(ModBatchEntryRole.Remove, ModBatchCommandEntry.Remove(Mod, "1.0.0", InstalledHash).Role);
        Assert.Equal(ModBatchEntryRole.Install, ModBatchCommandEntry.Install(Mod, "1.0.0", Guid.NewGuid()).Role);
        // A normal install does not ask for the "must not be installed" refusal.
        Assert.False(new ModInstallCommand(Game, Root, Mod, "1.0.0", Guid.NewGuid()).RequireNotInstalled);
    }

    [Fact]
    public async Task AnInstallationServiceWithoutBatchTransactionsNeverGetsARepair()
    {
        // The interface's own answer for a service without batch transactions is a refusal.
        var world = new World();
        var plain = new WithoutBatch(world.Mods);
        var service = world.ServiceWith(plain);

        var result = await service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome);
        Assert.Equal(ModRepairAvailability.ReinstallWouldFail, result.Availability);
        Assert.Equal(InstallationOutcome.Rejected, result.Preflight!.Outcome);
        Assert.Empty(world.Mods.Applies);
        Assert.Empty(world.Records.Begun);
    }

    [Theory]
    [InlineData(InstallationOutcome.Rejected, ModRepairAvailability.ReinstallWouldFail)]
    [InlineData(InstallationOutcome.Conflict, ModRepairAvailability.ReinstallWouldFail)]
    [InlineData(InstallationOutcome.Busy, ModRepairAvailability.ReinstallWouldFail)]
    [InlineData(InstallationOutcome.RecoveryRequired, ModRepairAvailability.ReinstallWouldFail)]
    [InlineData(InstallationOutcome.Cancelled, ModRepairAvailability.ReinstallWouldFail)]
    [InlineData(InstallationOutcome.RolledBack, ModRepairAvailability.ReinstallWouldFail)]
    [InlineData(InstallationOutcome.PlanChanged, ModRepairAvailability.InstalledVersionChanged)]
    public async Task AnAdvanceCheckThatDoesNotPassEndsTheRepairBeforeTheTransaction(
        InstallationOutcome outcome,
        ModRepairAvailability expected)
    {
        var world = new World();
        var conflict = new InstallationConflict("SampleMod/readme.txt", InstallationConflictKind.UnexpectedDirectory);
        world.Mods.CheckResult = new InstallationResult(outcome, "The check's own message.", null, [conflict]);

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome);
        Assert.Equal(expected, result.Availability);
        Assert.Same(world.Mods.CheckResult, result.Preflight);
        Assert.Equal([conflict], result.BlockingFiles);
        Assert.False(result.GameWasChanged);
        Assert.Equal(["verify", "verify", "check"], world.Calls);
        Assert.Empty(world.Records.Begun);
    }

    [Fact]
    public async Task AnAdvanceCheckThatThrowsIsARefusalReportedByType()
    {
        var world = new World();
        world.Mods.CheckFailure = new IOException("secret detail");

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome);
        Assert.Equal(ModRepairAvailability.ReinstallWouldFail, result.Availability);
        Assert.Equal(typeof(IOException).FullName, result.ExceptionType);
        Assert.DoesNotContain("secret detail", result.Preflight!.Message, StringComparison.Ordinal);
        Assert.Empty(world.Mods.Applies);
    }

    [Fact]
    public async Task ACancelledTokenStopsTheRepairBeforeAnythingIsCalled()
    {
        var world = new World();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var result = await world.Service.RepairAsync(world.Command, null, cancellation.Token);

        Assert.Equal(ModRepairOutcome.Cancelled, result.Outcome);
        Assert.False(result.GameWasChanged);
        Assert.Empty(world.Calls);
    }

    [Theory]
    [InlineData(ModRepairStep.Checking, "verify")]
    [InlineData(ModRepairStep.FetchingPackage, "verify")]
    public async Task StoppingDuringTheChecksIsReportedAsCancelledAndChangesNothing(ModRepairStep stopAt, string lastCall)
    {
        var world = new World();
        using var cancellation = new CancellationTokenSource();
        var steps = new Steps(step =>
        {
            if (step == stopAt)
            {
                cancellation.Cancel();
            }
        });
        // The real verification answers a cancelled call with a result instead of throwing.
        world.Verification.CancelledWhen = () => cancellation.IsCancellationRequested;

        var result = await world.Service.RepairAsync(world.Command, steps, cancellation.Token);

        // "Cancelled", not "the files could not be compared".
        Assert.Equal(ModRepairOutcome.Cancelled, result.Outcome);
        Assert.Equal(lastCall, world.Calls[^1]);
        Assert.Empty(world.Mods.Checks);
        Assert.Empty(world.Mods.Applies);
    }

    [Fact]
    public async Task StoppingDuringTheAdvanceCheckIsReportedAsCancelled()
    {
        var world = new World();
        using var cancellation = new CancellationTokenSource();
        world.Mods.OnCheck = cancellation.Cancel;
        world.Mods.CheckResult = new InstallationResult(InstallationOutcome.Cancelled, "Cancelled.");

        var result = await world.Service.RepairAsync(world.Command, null, cancellation.Token);

        Assert.Equal(ModRepairOutcome.Cancelled, result.Outcome);
        Assert.True(Assert.Single(world.Mods.Checks).Token.CanBeCanceled);
        Assert.Empty(world.Mods.Applies);
        Assert.Empty(world.Records.Begun);
    }

    [Theory]
    [InlineData(VerificationStatus.Intact, ModRepairAvailability.NothingToRepair)]
    [InlineData(VerificationStatus.Busy, ModRepairAvailability.NotVerified)]
    [InlineData(VerificationStatus.RecoveryPending, ModRepairAvailability.NotVerified)]
    [InlineData(VerificationStatus.TargetRejected, ModRepairAvailability.NotVerified)]
    [InlineData(VerificationStatus.NotInstalled, ModRepairAvailability.NotVerified)]
    [InlineData(VerificationStatus.Unavailable, ModRepairAvailability.NotVerified)]
    public async Task OnlyAModThatWasComparedAndFoundDamagedIsRepaired(VerificationStatus status, ModRepairAvailability expected)
    {
        var world = new World();
        world.Verification.Before = status == VerificationStatus.Intact
            ? World.Report(VerificationStatus.Intact)
            : InstallationVerificationReport.WithoutComparison(status);

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome);
        Assert.Equal(expected, result.Availability);
        Assert.Equal(["verify"], world.Calls);
    }

    [Theory]
    [InlineData("1.1.0", InstalledHash)]
    [InlineData("1.0.0", NewerHash)]
    public async Task ARepairConfirmedForOneInstallationIsNotRunOnAnother(string recordedVersion, string recordedHash)
    {
        var world = new World();
        // Between the offer and the repair the records changed: another version, or other bytes.
        world.Verification.Before = World.Report(VerificationStatus.Damaged, World.Missing) with
        {
            Version = recordedVersion,
            PackageSha256 = recordedHash
        };

        var offer = await world.Service.CheckAsync(world.Command, world.Verification.Before, TestContext.Current.CancellationToken);
        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairAvailability.InstalledVersionChanged, offer.Availability);
        Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome);
        Assert.Equal(ModRepairAvailability.InstalledVersionChanged, result.Availability);
        Assert.Equal(["verify"], world.Calls);
        Assert.Empty(world.Mods.Applies);
    }

    [Theory]
    [InlineData("intact", ModRepairAvailability.NothingToRepair)]
    [InlineData("modified", ModRepairAvailability.BlockedByChangedFiles)]
    [InlineData("other-version", ModRepairAvailability.InstalledVersionChanged)]
    [InlineData("catalog-other-package", ModRepairAvailability.PackageDiffers)]
    [InlineData("catalog-moved", ModRepairAvailability.CatalogChanged)]
    [InlineData("catalog-unsigned", ModRepairAvailability.SignedCatalogRequired)]
    public async Task WhatChangesWhileThePackageIsFetchedIsSeenBeforeTheTransaction(string change, ModRepairAvailability expected)
    {
        var world = new World();
        // The package is not in this session; the download ends only after the world has changed.
        world.Queue.Items.Clear();
        world.Queue.OnEnqueue = () =>
        {
            switch (change)
            {
                case "intact":
                    world.Verification.Before = World.Report(VerificationStatus.Intact);
                    break;
                case "modified":
                    world.Verification.Before = World.Report(
                        VerificationStatus.Damaged,
                        new VerificationFinding(VerifiedItemKind.File, "SampleMod/readme.txt", VerifiedItemState.Modified, VerificationDetail.ContentChanged));
                    break;
                case "other-version":
                    world.Verification.Before = World.Report(VerificationStatus.Damaged, World.Missing) with { Version = "1.1.0" };
                    break;
                case "catalog-other-package":
                    world.Catalog.Replace(world.CatalogWith("1.0.0", NewerHash));
                    break;
                case "catalog-moved":
                    world.Catalog.Replace(world.CatalogWith("1.0.0", InstalledHash, "https://catalog.example.test/moved/sample.umod"));
                    break;
                default:
                    world.Catalog.Trust = CatalogTrust.Unsigned;
                    break;
            }
        };

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome);
        Assert.Equal(expected, result.Availability);
        Assert.Equal(["verify", "verify"], world.Calls);
        Assert.Empty(world.Mods.Checks);
        Assert.Empty(world.Mods.Applies);
        Assert.Equal(0, world.Queue.Subscribers);
    }

    [Theory]
    [InlineData(VerifiedItemState.Modified, VerificationDetail.ContentChanged)]
    [InlineData(VerifiedItemState.Modified, VerificationDetail.Replaced)]
    [InlineData(VerifiedItemState.Unexpected, VerificationDetail.Link)]
    [InlineData(VerifiedItemState.Unexpected, VerificationDetail.HardLinked)]
    [InlineData(VerifiedItemState.Unexpected, VerificationDetail.InUse)]
    public async Task AnyFileThatIsNotSimplyMissingBlocksTheRepairBeforeTheTransaction(VerifiedItemState state, VerificationDetail detail)
    {
        var world = new World();
        var blocking = new VerificationFinding(VerifiedItemKind.File, "SampleMod/readme.txt", state, detail);
        var report = World.Report(VerificationStatus.Damaged, World.Missing, blocking);
        world.Verification.Before = report;

        var offer = await world.Service.CheckAsync(world.Command, report, TestContext.Current.CancellationToken);
        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairAvailability.BlockedByChangedFiles, offer.Availability);
        Assert.Equal([blocking], offer.BlockingFindings);
        Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome);
        Assert.Equal(ModRepairAvailability.BlockedByChangedFiles, result.Availability);
        Assert.Empty(world.Mods.Applies);
    }

    [Fact]
    public async Task ACheckReadsOnlyWhatIsAlreadyLoadedAndAFolderFindingAloneDoesNotBlock()
    {
        var world = new World();
        var report = World.Report(
            VerificationStatus.Damaged,
            new VerificationFinding(VerifiedItemKind.CreatedFolder, "SampleMod", VerifiedItemState.Unexpected, VerificationDetail.Replaced));

        var offer = await world.Service.CheckAsync(world.Command, report, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairAvailability.Available, offer.Availability);
        Assert.True(offer.PackageDownloaded);
        Assert.Equal("1.0.0", offer.Version);
        // No verification, no install service, no catalog request, nothing queued.
        Assert.Empty(world.Calls);
        Assert.Equal(0, world.Catalog.LoadCalls);
        Assert.Equal(0, world.Queue.EnqueueCalls);

        // A session that has not loaded a catalog gets no offer, and the check does not load one.
        world.Catalog.Loaded = false;
        var none = await world.Service.CheckAsync(world.Command, report, TestContext.Current.CancellationToken);
        Assert.Equal(ModRepairAvailability.SignedCatalogRequired, none.Availability);
        Assert.Equal(0, world.Catalog.LoadCalls);

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => world.Service.CheckAsync(world.Command, report, cancellation.Token));
    }

    [Fact]
    public async Task PreviewOrUnreadableRecordsAndARequiredGameThatIsGoneNeverAllowARepair()
    {
        var preview = new World { InstalledRecords = new InstalledModsSnapshot([], IsDevelopmentPreview: true) };
        var unreadable = new World { InstalledRecords = new InstalledModsSnapshot([], IsDevelopmentPreview: false, IsAvailable: false) };
        var requiredGameGone = new World { RequiredGame = RequiredGameState.Missing };

        var results = new List<ModRepairResult>();
        foreach (var world in new[] { preview, unreadable, requiredGameGone })
        {
            results.Add(await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken));
            Assert.Empty(world.Mods.Applies);
        }

        Assert.All(results, result => Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome));
        Assert.Equal(
            [ModRepairAvailability.RecordsUnavailable, ModRepairAvailability.RecordsUnavailable, ModRepairAvailability.NotEligible],
            results.Select(result => result.Availability));
    }

    [Fact]
    public async Task ADownloadOfOtherBytesUnderTheSameVersionIsNeverUsed()
    {
        var world = new World();
        // This session holds a completed download of version 1.0.0 with another hash.
        world.Queue.Items.Clear();
        world.Queue.Items.Add(world.InstalledDownload with
        {
            Request = world.InstalledDownload.Request with { PackageSha256 = NewerHash }
        });
        world.Queue.EnqueueReturnsFirstItem = true;

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.PackageUnavailable, result.Outcome);
        Assert.Empty(world.Mods.Applies);
    }

    [Fact]
    public async Task AQueueThatCannotTakeARequestEndsTheRepairBeforeAnythingChanges()
    {
        var world = new World();
        world.Queue.Items.Clear();
        world.Queue.EnqueueFailure = new NotSupportedException();

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.PackageUnavailable, result.Outcome);
        Assert.Empty(world.Mods.Applies);
        Assert.Equal(0, world.Queue.Subscribers);
    }

    [Fact]
    public async Task ATransactionThatThrowsIsReportedByTypeAndClaimsNothing()
    {
        var world = new World();
        world.Mods.ApplyFailure = new IOException("secret detail");

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.RepairFailed, result.Outcome);
        Assert.Equal(typeof(IOException).FullName, result.ExceptionType);
        // The message claims nothing about the game: after an exception nothing is known.
        Assert.Equal("The operation failed unexpectedly.", result.Batch!.Message);
        Assert.False(result.GameWasChanged);
        Assert.Null(result.After);
        // Nothing is retried and no final verification claims a state.
        Assert.Equal(["verify", "verify", "check", "apply"], world.Calls);
    }

    [Theory]
    [InlineData(InstallationOutcome.Conflict, ModRepairOutcome.Blocked)]
    [InlineData(InstallationOutcome.Rejected, ModRepairOutcome.RepairFailed)]
    [InlineData(InstallationOutcome.RolledBack, ModRepairOutcome.RepairFailed)]
    [InlineData(InstallationOutcome.RecoveryRequired, ModRepairOutcome.RepairFailed)]
    [InlineData(InstallationOutcome.Cancelled, ModRepairOutcome.Cancelled)]
    [InlineData(InstallationOutcome.PlanChanged, ModRepairOutcome.NotOffered)]
    public async Task ATransactionThatDoesNotCommitEndsTheRepairWithItsOwnResult(
        InstallationOutcome outcome,
        ModRepairOutcome expected)
    {
        var world = new World();
        var conflict = new InstallationConflict("SampleMod/readme.txt", InstallationConflictKind.ModifiedOwnedFile, Mod);
        world.Mods.ApplyResult = new InstallationResult(outcome, "The transaction's own message.", null, [conflict]);

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(
            outcome == InstallationOutcome.PlanChanged ? ModRepairAvailability.InstalledVersionChanged : ModRepairAvailability.Available,
            result.Availability);
        Assert.Same(world.Mods.ApplyResult, result.Batch);
        Assert.Equal([conflict], result.BlockingFiles);
        Assert.False(result.GameWasChanged);
        Assert.Null(result.After);
        // Nothing is retried and nothing is forced; no final verification claims a state.
        Assert.Single(world.Mods.Applies);
        Assert.Equal(["verify", "verify", "check", "apply"], world.Calls);
    }

    [Fact]
    public async Task ABusyTransactionIsTriedAgainBecauseBusyChangesNothing()
    {
        var world = new World();
        world.Mods.ApplyResults.Enqueue(new InstallationResult(InstallationOutcome.Busy, "Another installation operation is using this game."));

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.Repaired, result.Outcome);
        Assert.Equal(2, world.Mods.Applies.Count);
        Assert.Equal(world.Mods.Applies[0].Command, world.Mods.Applies[1].Command);
    }

    [Fact]
    public async Task TheBusyRetryIsBoundedAndNoOtherResultIsRetried()
    {
        var world = new World();
        world.Mods.ApplyResult = new InstallationResult(InstallationOutcome.Busy, "Another installation operation is using this game.");

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.RepairFailed, result.Outcome);
        Assert.Equal(InstallationOutcome.Busy, result.Batch!.Outcome);
        Assert.False(result.GameWasChanged);
        Assert.Equal(World.BusyAttempts, world.Mods.Applies.Count);

        var rejected = new World();
        rejected.Mods.ApplyResult = new InstallationResult(InstallationOutcome.Rejected, "Refused.");
        await rejected.Service.RepairAsync(rejected.Command, null, TestContext.Current.CancellationToken);
        Assert.Single(rejected.Mods.Applies);
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("busy")]
    [InlineData("unavailable")]
    [InlineData("recovery")]
    public async Task AFinalCheckThatComparedNothingIsNeitherRepairedNorFindings(string finalCheck)
    {
        var world = new World();
        switch (finalCheck)
        {
            case "throws":
                world.Verification.FailAfterApply = true;
                break;
            case "busy":
                world.Verification.After = InstallationVerificationReport.WithoutComparison(VerificationStatus.Busy);
                break;
            case "unavailable":
                world.Verification.After = InstallationVerificationReport.WithoutComparison(VerificationStatus.Unavailable);
                break;
            default:
                world.Verification.After = InstallationVerificationReport.WithoutComparison(VerificationStatus.RecoveryPending);
                break;
        }

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        // The transaction committed, the third verification compared nothing: no claim about the files either way.
        Assert.Equal(["verify", "verify", "check", "apply", "verify"], world.Calls);
        Assert.Equal(ModRepairOutcome.RepairedStateUnconfirmed, result.Outcome);
        Assert.True(result.Batch!.Succeeded);
        Assert.True(result.After is null || !result.After.WasCompared);
    }

    [Fact]
    public async Task ACommittedTransactionWhoseCleanupIsPendingIsReportedInTheRepairResult()
    {
        var world = new World();
        world.Mods.ApplyResult = new InstallationResult(
            InstallationOutcome.Succeeded, "The changes were applied. Cleanup of temporary files will be retried.") { CleanupPending = true };

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.Repaired, result.Outcome);
        Assert.True(result.CleanupPending);
        Assert.True(result.GameWasChanged);

        var clean = new World();
        Assert.False((await clean.Service.RepairAsync(clean.Command, null, TestContext.Current.CancellationToken)).CleanupPending);
    }

    [Fact]
    public async Task ARepairIsCalledRepairedOnlyWhenTheFinalCheckFindsEverythingIntact()
    {
        var world = new World();
        world.Verification.After = World.Report(
            VerificationStatus.Damaged,
            new VerificationFinding(VerifiedItemKind.CreatedFolder, "SampleMod", VerifiedItemState.Unexpected, VerificationDetail.Link));

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.RepairedWithFindings, result.Outcome);
        Assert.Equal(VerificationStatus.Damaged, result.After!.Status);
    }

    [Theory]
    [InlineData(ModRepairStep.Checking)]
    [InlineData(ModRepairStep.FetchingPackage)]
    [InlineData(ModRepairStep.Repairing)]
    [InlineData(ModRepairStep.Verifying)]
    public async Task AFailingProgressListenerNeverEndsARepairBetweenItsSteps(ModRepairStep failAt)
    {
        var world = new World();
        var steps = new Steps(step =>
        {
            if (step == failAt)
            {
                throw new InvalidOperationException("listener");
            }
        });

        var result = await world.Service.RepairAsync(world.Command, steps, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.Repaired, result.Outcome);
        Assert.Single(world.Mods.Applies);
        Assert.Equal(
            [ModRepairStep.Checking, ModRepairStep.FetchingPackage, ModRepairStep.Repairing, ModRepairStep.Verifying],
            steps.Seen);
    }

    // Repair note (UML-F5a) ...........................................................

    [Fact]
    public async Task TheNoteIsWrittenAfterTheAdvanceCheckAndRemovedAfterTheFinalCheck()
    {
        var world = new World();

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.Repaired, result.Outcome);
        Assert.False(result.RecordLeft);
        // Written once every check has passed and before the transaction; removed after the final verification.
        Assert.Equal(["verify", "verify", "check"], world.Records.CallsAtBegin);
        Assert.Equal(["verify", "verify", "check", "apply", "verify"], world.Records.CallsAtComplete);
        Assert.True(world.Records.Disposed);
        var record = Assert.Single(world.Records.Begun);
        Assert.Equal(
            new RepairRecord(Game, Mod, "1.0.0", InstalledHash, "Sample Mod", new DateTimeOffset(2026, 11, 28, 19, 15, 42, TimeSpan.Zero))
            {
                IsOneTransaction = true
            },
            record);
        Assert.True(RepairRecordRules.IsValid(record));
    }

    [Fact]
    public async Task ANoteThatCannotBeWrittenStopsTheRepairBeforeTheTransaction()
    {
        var world = new World();
        world.Records.BeginFailure = new IOException("The data folder is read-only.");

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome);
        Assert.Equal(ModRepairAvailability.RecordUnavailable, result.Availability);
        Assert.False(result.GameWasChanged);
        Assert.Equal(["verify", "verify", "check"], world.Calls);
        Assert.Empty(world.Mods.Applies);
    }

    [Fact]
    public async Task ARepairOfTheSameModInAnotherWindowStopsThisOneBeforeTheTransaction()
    {
        var world = new World();
        world.Records.HeldElsewhere = true;

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.NotOffered, result.Outcome);
        Assert.Equal(ModRepairAvailability.RunningElsewhere, result.Availability);
        Assert.Empty(world.Mods.Applies);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("throws")]
    [InlineData("rolled-back")]
    [InlineData("recovery-required")]
    [InlineData("final-check-throws")]
    public async Task OnceTheNoteIsWrittenItIsRemovedOnEveryEndOfTheRepair(string end)
    {
        var world = new World();
        switch (end)
        {
            case "refused":
                world.Mods.ApplyResult = new InstallationResult(InstallationOutcome.Conflict, "A file was changed.");
                break;
            case "throws":
                world.Mods.ApplyFailure = new IOException("unexpected");
                break;
            case "rolled-back":
                world.Mods.ApplyResult = new InstallationResult(InstallationOutcome.RolledBack, "Rolled back.");
                break;
            case "recovery-required":
                world.Mods.ApplyResult = new InstallationResult(InstallationOutcome.RecoveryRequired, "Recovery is required.");
                break;
            default:
                world.Verification.FailAfterApply = true;
                break;
        }

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.NotEqual(ModRepairOutcome.Repaired, result.Outcome);
        Assert.Single(world.Records.Begun);
        Assert.NotNull(world.Records.CallsAtComplete);
        Assert.True(world.Records.Disposed);
        Assert.False(result.RecordLeft);
    }

    [Fact]
    public async Task ANoteThatCannotBeRemovedIsReportedAndChangesNoOutcome()
    {
        var world = new World();
        world.Records.CompleteFailure = new IOException("The note is in use.");

        var result = await world.Service.RepairAsync(world.Command, null, TestContext.Current.CancellationToken);

        Assert.Equal(ModRepairOutcome.Repaired, result.Outcome);
        Assert.True(result.RecordLeft);
        Assert.True(world.Records.Disposed);
    }

    [Theory]
    [InlineData("intact")]
    [InlineData("cancelled")]
    [InlineData("advance-check-refuses")]
    [InlineData("package-unavailable")]
    public async Task ARepairThatEndsBeforeTheTransactionWritesNoNote(string end)
    {
        var world = new World();
        using var cancellation = new CancellationTokenSource();
        switch (end)
        {
            case "intact":
                world.Verification.Before = World.Report(VerificationStatus.Intact);
                break;
            case "cancelled":
                await cancellation.CancelAsync();
                break;
            case "advance-check-refuses":
                world.Mods.CheckResult = new InstallationResult(InstallationOutcome.Conflict, "In the way.");
                break;
            default:
                // Not in this session's downloads, and the queue cannot obtain it.
                world.Queue.Items.Clear();
                break;
        }

        var result = await world.Service.RepairAsync(world.Command, null, cancellation.Token);

        Assert.False(result.GameWasChanged);
        Assert.Empty(world.Records.Begun);
    }

    [Fact]
    public void TheNoteKeepsOnlyANameThatCanBeShownAsItIsAndWholeSecondsInUtc()
    {
        var now = new DateTimeOffset(2026, 11, 28, 23, 59, 59, 999, TimeSpan.FromHours(-2));

        var record = RepairRecordRules.Create(Game, Mod, "1.0.0", InstalledHash, "Sample Mod", now);

        Assert.Equal(new DateTimeOffset(2026, 11, 29, 1, 59, 59, TimeSpan.Zero), record.StartedUtc);
        Assert.Equal("Sample Mod", record.ModName);
        // A note is of a one-transaction repair (format 2, O6) unless the caller says otherwise.
        Assert.True(record.IsOneTransaction);
        Assert.False(RepairRecordRules.Create(Game, Mod, "1.0.0", InstalledHash, "Sample Mod", now, oneTransaction: false).IsOneTransaction);
        foreach (var name in new[] { "Evil‮edoc", "Line\nbreak", " leading", "trailing ", "", "Half\uD800", "Bell\u0007", new string('x', 129), "Private",
            // Above U+FFFF every code point is checked too: a tag, a musical format character, a
            // private-use plane 15 character, a noncharacter; and invisible Hangul fillers.
            "Tag\U000E0041", "Beam\U0001D173", "Plane\U000F0000", "None\U0002FFFE", "Filler\u3164name", "Choseong\u115Fname" })
        {
            Assert.Null(RepairRecordRules.Create(Game, Mod, "1.0.0", InstalledHash, name, now).ModName);
        }

        Assert.Equal("Snowflake ❄ mod", RepairRecordRules.Create(Game, Mod, "1.0.0", InstalledHash, "Snowflake ❄ mod", now).ModName);
        // An assigned symbol above U+FFFF is still a name that can be shown.
        Assert.Equal("Grin \U0001F600 mod", RepairRecordRules.Create(Game, Mod, "1.0.0", InstalledHash, "Grin \U0001F600 mod", now).ModName);
        Assert.Equal(new string('x', 128), RepairRecordRules.Create(Game, Mod, "1.0.0", InstalledHash, new string('x', 128), now).ModName);
    }

    [Theory]
    [InlineData("Inscryption", Mod, "1.0.0", InstalledHash)]
    [InlineData(Game, "sample--mod", "1.0.0", InstalledHash)]
    [InlineData(Game, Mod, "01.0.0", InstalledHash)]
    [InlineData(Game, Mod, "1.0", InstalledHash)]
    [InlineData(Game, Mod, "1.0.0", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData(Game, Mod, "1.0.0", "111")]
    public void ANoteWithAnInvalidPartIsNotValid(string game, string mod, string version, string hash)
    {
        var valid = new RepairRecord(Game, Mod, "1.0.0", InstalledHash, null, DateTimeOffset.UnixEpoch);
        Assert.True(RepairRecordRules.IsValid(valid));

        Assert.False(RepairRecordRules.IsValid(valid with { GameId = game, ModId = mod, Version = version, PackageSha256 = hash }));
        Assert.False(RepairRecordRules.IsValid(valid with { StartedUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, 5, TimeSpan.Zero) }));
        Assert.False(RepairRecordRules.IsValid(valid with { StartedUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.FromHours(1)) }));
        Assert.False(RepairRecordRules.IsValid(null));
    }

    private sealed class Steps(Action<ModRepairStep>? onStep = null) : IProgress<ModRepairStep>
    {
        public List<ModRepairStep> Seen { get; } = [];

        public void Report(ModRepairStep value)
        {
            Seen.Add(value);
            onStep?.Invoke(value);
        }
    }

    /// <summary>One game with one installed mod (1.0.0) whose signed catalog also lists a newer release.</summary>
    private sealed class World
    {
        public const int BusyAttempts = 4;

        private readonly List<string> _calls = [];

        public World()
        {
            Catalog = new ScriptedCatalog(CatalogWith("1.0.0", InstalledHash));
            var releases = Catalog.Snapshot.Mods[0].Releases;
            InstalledDownload = Completed(PackageDownloadRequest.FromRelease(Mod, releases.Single(release => release.Version.ToString() == "1.0.0")));
            Queue.Items.Add(Completed(PackageDownloadRequest.FromRelease(Mod, releases.Single(release => release.Version.ToString() == "2.0.0"))));
            Queue.Items.Add(InstalledDownload);
            Verification = new ScriptedVerification(_calls) { Before = Report(VerificationStatus.Damaged, Missing) };
            Mods = new ScriptedMods(_calls);
            Records = new ScriptedRecords(_calls);
        }

        public ScriptedRecords Records { get; }

        public static DateTimeOffset Now { get; } = new(2026, 11, 28, 20, 15, 42, 678, TimeSpan.FromHours(1));

        public static VerificationFinding Missing { get; } =
            new(VerifiedItemKind.File, "SampleMod/Sample.dll", VerifiedItemState.Missing, VerificationDetail.None);

        /// <summary>The repair the user confirmed: version 1.0.0 with the installed package.</summary>
        public ModRepairCommand Command { get; } = new(Game, Root, Mod, "1.0.0", InstalledHash);

        public ScriptedCatalog Catalog { get; }

        public ScriptedQueue Queue { get; } = new();

        public ScriptedVerification Verification { get; }

        public ScriptedMods Mods { get; }

        public DownloadSnapshot InstalledDownload { get; }

        public RequiredGameState RequiredGame { get; init; } = RequiredGameState.Present;

        public InstalledModsSnapshot InstalledRecords { get; init; } = new(
            [new InstalledModInfo(Game, Mod, SemanticVersion.Parse("1.0.0"))],
            IsDevelopmentPreview: false);

        public IReadOnlyList<string> Calls => _calls;

        public ModRepairService Service => ServiceWith(Mods);

        public ModRepairService ServiceWith(IModInstallationService mods) => new(
            Verification,
            mods,
            Catalog,
            Queue,
            new FixedRecords(InstalledRecords),
            new ModEligibilityEvaluator(new FixedDetector(RequiredGame)),
            Records,
            () => Now)
        {
            BusyAttempts = BusyAttempts,
            BusyDelay = TimeSpan.FromMilliseconds(1)
        };

        /// <summary>A catalog that lists the given version with the given package, and 2.0.0 as the newest release.</summary>
        public CatalogSnapshot CatalogWith(string version, string hash, string? packageUri = null)
        {
            var now = DateTimeOffset.UnixEpoch;
            ModRelease Release(string releaseVersion, string releaseHash, string uri) => new(
                SemanticVersion.Parse(releaseVersion),
                now,
                new Uri(uri),
                releaseHash,
                1234,
                string.Empty,
                [new GameCompatibility(Game, CompatibilityStatus.Verified, VersionConstraint.Any)],
                [],
                ["cloverpit"]);
            var listed = Release(version, hash, packageUri ?? $"https://catalog.example.test/packages/sample-{version}.umod");
            var newest = Release("2.0.0", NewerHash, "https://catalog.example.test/packages/sample-2.0.0.umod");
            var mod = new CatalogMod(Mod, "Sample Mod", "A test mod.", "Test Publisher", [Game], newest.Version, [newest, listed]);
            return new CatalogSnapshot(1, 1, now, [], [mod]);
        }

        /// <summary>A verification result for the installed release; intact unless findings are given.</summary>
        public static InstallationVerificationReport Report(VerificationStatus status, params VerificationFinding[] findings) => new(
            status,
            "1.0.0",
            InstalledHash,
            new VerificationCounts(3 - findings.Count(finding => finding.Item == VerifiedItemKind.File), 0, 0, 0),
            new VerificationCounts(1, 0, 0, 0),
            VerificationCounts.None,
            findings);

        private static DownloadSnapshot Completed(PackageDownloadRequest request) => new(
            Guid.NewGuid(),
            request,
            "Sample Mod",
            DownloadState.Completed,
            request.PackageSizeBytes,
            request.PackageSizeBytes,
            DownloadFailureKind.None,
            FromCache: true,
            Path.Combine(Root, "cache", request.PackageSha256 + ".umod"));
    }

    private sealed class ScriptedVerification(List<string> calls) : IInstallationVerificationService
    {
        /// <summary>What every verification reports until the transaction has run.</summary>
        public InstallationVerificationReport Before { get; set; } = World.Report(VerificationStatus.Intact);

        /// <summary>What the verification reports once the transaction has run.</summary>
        public InstallationVerificationReport After { get; set; } = World.Report(VerificationStatus.Intact);

        public bool FailAfterApply { get; set; }

        /// <summary>When it returns true, the call is answered like a cancelled real verification: with a result.</summary>
        public Func<bool>? CancelledWhen { get; set; }

        public bool SupportsGame(string gameId) => gameId == Game;

        public Task<InstallationVerificationReport> VerifyModAsync(ModVerificationCommand command, CancellationToken cancellationToken)
        {
            var applied = calls.Contains("apply");
            calls.Add("verify");
            if (applied && FailAfterApply)
            {
                throw new IOException("The final check cannot read the folder.");
            }

            if (CancelledWhen?.Invoke() == true)
            {
                return Task.FromResult(InstallationVerificationReport.WithoutComparison(VerificationStatus.Cancelled));
            }

            return Task.FromResult(applied ? After : Before);
        }

        public Task<InstallationVerificationReport> VerifyLoaderAsync(string gameId, string gameRootPath, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A mod repair never verifies the loader files.");
    }

    private sealed class ScriptedMods(List<string> calls) : IModInstallationService
    {
        public event EventHandler? InstalledStateChanged
        {
            add { }
            remove { }
        }

        public List<(ModBatchCommand Command, CancellationToken Token)> Checks { get; } = [];

        public List<(ModBatchCommand Command, CancellationToken Token)> Applies { get; } = [];

        public InstallationResult CheckResult { get; set; } = new(InstallationOutcome.Succeeded, "The changes can be applied.");

        public InstallationResult ApplyResult { get; set; } = new(InstallationOutcome.Succeeded, "The changes were applied.");

        /// <summary>Results of the next transactions, before <see cref="ApplyResult"/> applies.</summary>
        public Queue<InstallationResult> ApplyResults { get; } = new();

        public Exception? CheckFailure { get; set; }

        public Exception? ApplyFailure { get; set; }

        public Action? OnCheck { get; set; }

        public bool SupportsGame(string gameId) => gameId == Game;

        public Task<InstallationResult> CheckBatchAsync(ModBatchCommand command, CancellationToken cancellationToken)
        {
            calls.Add("check");
            Checks.Add((command, cancellationToken));
            OnCheck?.Invoke();
            return CheckFailure is null ? Task.FromResult(CheckResult) : Task.FromException<InstallationResult>(CheckFailure);
        }

        public Task<InstallationResult> ApplyBatchAsync(ModBatchCommand command, CancellationToken cancellationToken)
        {
            calls.Add("apply");
            Applies.Add((command, cancellationToken));
            return ApplyFailure is not null
                ? Task.FromException<InstallationResult>(ApplyFailure)
                : Task.FromResult(ApplyResults.Count > 0 ? ApplyResults.Dequeue() : ApplyResult);
        }

        // A repair is one batch transaction; the single-mod operations are never used.
        public Task<InstallationResult> InstallAsync(ModInstallCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A repair never installs on its own.");

        public Task<InstallationResult> UninstallAsync(ModUninstallCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A repair never uninstalls on its own.");
    }

    /// <summary>An installation service written before batch transactions existed: it does not implement them.</summary>
    private sealed class WithoutBatch(IModInstallationService inner) : IModInstallationService
    {
        public event EventHandler? InstalledStateChanged
        {
            add { }
            remove { }
        }

        public bool SupportsGame(string gameId) => inner.SupportsGame(gameId);

        public Task<InstallationResult> InstallAsync(ModInstallCommand command, CancellationToken cancellationToken) =>
            inner.InstallAsync(command, cancellationToken);

        public Task<InstallationResult> UninstallAsync(ModUninstallCommand command, CancellationToken cancellationToken) =>
            inner.UninstallAsync(command, cancellationToken);
    }

    private sealed class ScriptedCatalog(CatalogSnapshot snapshot) : ICatalogService
    {
        public CatalogSnapshot Snapshot { get; private set; } = snapshot;

        public CatalogTrust Trust { get; set; } = CatalogTrust.Signed;

        /// <summary>False for a session that has not loaded the catalog yet.</summary>
        public bool Loaded { get; set; } = true;

        public int LoadCalls { get; private set; }

        public int LoadedReads { get; private set; }

        public CatalogSourceInfo Source { get; } = new(CatalogSourceKind.Remote, "catalog.example.test");

        public CatalogLoadResult? LoadedResult
        {
            get
            {
                LoadedReads++;
                return Loaded ? CatalogLoadResult.Loaded(Snapshot, DateTimeOffset.UnixEpoch, Trust) : null;
            }
        }

        public void Replace(CatalogSnapshot replacement) => Snapshot = replacement;

        public Task<CatalogLoadResult> LoadAsync(bool refresh, CancellationToken cancellationToken)
        {
            LoadCalls++;
            return Task.FromResult(CatalogLoadResult.Loaded(Snapshot, DateTimeOffset.UnixEpoch, Trust));
        }
    }

    private sealed class ScriptedQueue : IDownloadQueue
    {
        private EventHandler<DownloadQueueChangedEventArgs>? _changed;

        public event EventHandler<DownloadQueueChangedEventArgs>? Changed
        {
            add
            {
                _changed += value;
                Subscribers++;
            }

            remove
            {
                _changed -= value;
                Subscribers--;
            }
        }

        public List<DownloadSnapshot> Items { get; } = [];

        public bool EnqueueReturnsFirstItem { get; set; }

        public Exception? EnqueueFailure { get; set; }

        /// <summary>When set, a queued request is downloaded at once; this runs before it is listed as completed.</summary>
        public Action? OnEnqueue { get; set; }

        public int EnqueueCalls { get; private set; }

        public int Subscribers { get; private set; }

        public IReadOnlyList<DownloadSnapshot> GetItems() => [.. Items];

        public DownloadSnapshot Enqueue(PackageDownloadRequest request, string displayName)
        {
            EnqueueCalls++;
            if (EnqueueFailure is not null)
            {
                throw EnqueueFailure;
            }

            if (OnEnqueue is not null)
            {
                OnEnqueue();
                var completed = new DownloadSnapshot(
                    Guid.NewGuid(),
                    request,
                    displayName,
                    DownloadState.Completed,
                    request.PackageSizeBytes,
                    request.PackageSizeBytes,
                    DownloadFailureKind.None,
                    FromCache: false,
                    Path.Combine(Root, "cache", request.PackageSha256 + ".umod"));
                Items.Add(completed);
                return completed;
            }

            // A queue that hands back another package than the one that was asked for.
            return EnqueueReturnsFirstItem
                ? Items[0]
                : throw new InvalidOperationException("The package was expected to be in this session's downloads.");
        }

        public bool Cancel(Guid id) => false;

        public bool Retry(Guid id) => false;

        public bool Remove(Guid id) => false;
    }

    private sealed class FixedRecords(InstalledModsSnapshot snapshot) : IInstalledModsSource
    {
        public InstalledModsSnapshot GetSnapshot() => snapshot;
    }

    /// <summary>A note store that records when the note was written and removed, relative to the other calls.</summary>
    private sealed class ScriptedRecords(List<string> calls) : IRepairRecordStore
    {
        public List<RepairRecord> Begun { get; } = [];

        public Exception? BeginFailure { get; set; }

        public Exception? CompleteFailure { get; set; }

        public bool HeldElsewhere { get; set; }

        public IReadOnlyList<string>? CallsAtBegin { get; private set; }

        public IReadOnlyList<string>? CallsAtComplete { get; private set; }

        public bool Disposed { get; private set; }

        public IRepairRecordScope? Begin(RepairRecord record)
        {
            if (BeginFailure is not null)
            {
                throw BeginFailure;
            }

            if (HeldElsewhere)
            {
                return null;
            }

            Begun.Add(record);
            CallsAtBegin = [.. calls];
            return new Scope(this);
        }

        public InterruptedRepairScan FindInterrupted(string gameId) => InterruptedRepairScan.None;

        public bool IsRunningElsewhere(string gameId) => false;

        private List<string> Snapshot() => [.. calls];

        public bool Dismiss(string gameId, InterruptedRepair shown) => false;

        private sealed class Scope(ScriptedRecords owner) : IRepairRecordScope
        {
            public void Complete()
            {
                owner.CallsAtComplete = owner.Snapshot();
                if (owner.CompleteFailure is not null)
                {
                    throw owner.CompleteFailure;
                }
            }

            public void Dispose() => owner.Disposed = true;
        }
    }

    private sealed class FixedDetector(RequiredGameState state) : IRequiredGameDetector
    {
        public RequiredGameStatus Check(string gameId) => new(gameId, gameId, state);
    }
}
