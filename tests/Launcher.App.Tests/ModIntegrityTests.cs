using System.Collections.Concurrent;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Controls;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Core.Catalog;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// "Verify files" and "Repair": the result, the repair offer and its confirmation in the view
/// model, the two-way gate with the other game-changing actions, and the wiring in the real
/// game overview. The services are scripted; what they do to files is tested in the installer tests.
/// </summary>
public sealed class ModIntegrityTests
{
    private const string GameId = "inscryption";
    private const string ModId = "cryostation-sample";
    private static readonly string RootPath = Path.Combine(Path.GetTempPath(), "uml-test-game-integrity");
    private static readonly InstalledModInfo Sample = new(GameId, ModId, SemanticVersion.Parse("1.0.0"));

    // Verify ..........................................................................

    [AvaloniaFact]
    public async Task VerifyingAnIntactModShowsTheCountsAndOffersNoRepair()
    {
        var verification = new ScriptedVerificationService { Gate = new TaskCompletionSource() };
        var repair = new ScriptedRepairService();
        var gate = new GameChangeGate();
        var viewModel = Create(verification, repair, gate);
        Assert.False(viewModel.IsVisible);
        Assert.True(viewModel.CanVerify);
        Assert.Equal(AppStrings.ModVerifyFilesHelp, viewModel.VerifyHelp);

        var run = viewModel.VerifyAsync(Sample, "Cryostation Sample");

        // While the files are compared the panel is busy and "Remove all mods" cannot start.
        Assert.True(viewModel.IsVisible);
        Assert.True(viewModel.IsVerifying);
        Assert.False(viewModel.CanVerify);
        Assert.Equal(AppStrings.VerifyBusyHelp, viewModel.VerifyHelp);
        Assert.Equal(AppStrings.VerifyChecking, viewModel.BusyText);
        Assert.False(viewModel.CanClose);
        Assert.True(gate.IsGameOperationRunning);
        Assert.False(gate.BlocksGameActions);
        Assert.Equal(new ModVerificationCommand(GameId, RootPath, ModId), Assert.Single(verification.ModCalls));

        verification.Gate.SetResult();
        await run;

        Assert.False(viewModel.IsBusy);
        Assert.False(gate.IsGameOperationRunning);
        Assert.Equal("Cryostation Sample", viewModel.SubjectTitle);
        Assert.Equal("Version 1.0.0", viewModel.SubjectDetail);
        var report = Assert.IsType<VerificationReportViewModel>(viewModel.Report);
        Assert.Equal(StatusTone.Success, report.Tone);
        Assert.Equal(AppStrings.VerifyIntactTitle, report.Title);
        Assert.Equal("Checked 3 files and 2 created folders. Everything matches what Cryostation installed.", report.Message);
        Assert.Equal(
            [("Intact: 3", StatusTone.Success), ("Changed: 0", StatusTone.Neutral), ("Missing: 0", StatusTone.Neutral), ("Unexpected: 0", StatusTone.Neutral)],
            report.Counts.Select(row => (row.Text, row.Tone)));
        Assert.False(report.HasFindings);
        Assert.False(viewModel.ShowRepair);
        Assert.False(viewModel.CanRequestRepair);
        Assert.Equal(0, repair.CheckCalls);
        Assert.True(viewModel.CanVerify);

        viewModel.CloseCommand.Execute(null);
        Assert.False(viewModel.IsVisible);
        Assert.False(viewModel.HasReport);
    }

    [AvaloniaFact]
    public async Task ADamagedModListsCountsPerClassAndEveryFindingWithItsState()
    {
        var verification = new ScriptedVerificationService
        {
            ModReport = VerificationReports.Damaged(
                1,
                VerificationReports.MissingFile("SampleMod/Sample.dll"),
                VerificationReports.ChangedFile("SampleMod/readme.txt"),
                new VerificationFinding(VerifiedItemKind.File, "SampleMod/copy.dll", VerifiedItemState.Modified, VerificationDetail.Replaced),
                new VerificationFinding(VerifiedItemKind.File, "SampleMod/linked.dll", VerifiedItemState.Unexpected, VerificationDetail.HardLinked),
                new VerificationFinding(VerifiedItemKind.File, "SampleMod/held.dll", VerifiedItemState.Unexpected, VerificationDetail.InUse),
                new VerificationFinding(VerifiedItemKind.File, "SampleMod/folder.dll", VerifiedItemState.Unexpected, VerificationDetail.WrongKind),
                new VerificationFinding(VerifiedItemKind.File, "SampleMod/denied.dll", VerifiedItemState.Unexpected, VerificationDetail.Unreadable),
                VerificationReports.MissingFolder("SampleMod/config"),
                new VerificationFinding(VerifiedItemKind.CreatedFolder, "SampleMod/link", VerifiedItemState.Unexpected, VerificationDetail.Link),
                new VerificationFinding(VerifiedItemKind.CreatedFolder, "SampleMod/other", VerifiedItemState.Unexpected, VerificationDetail.Replaced),
                new VerificationFinding(VerifiedItemKind.CreatedFolder, "SampleMod/file", VerifiedItemState.Unexpected, VerificationDetail.WrongKind),
                new VerificationFinding(VerifiedItemKind.OriginalBackup, "winhttp.dll", VerifiedItemState.Modified, VerificationDetail.ContentChanged))
        };
        var viewModel = Create(verification, new ScriptedRepairService());

        await viewModel.VerifyAsync(Sample, "Cryostation Sample");

        var report = Assert.IsType<VerificationReportViewModel>(viewModel.Report);
        Assert.Equal(StatusTone.Warning, report.Tone);
        Assert.Equal(AppStrings.VerifyDamagedTitle, report.Title);
        Assert.Equal("12 of 14 recorded items are not intact. The check changed nothing.", report.Message);
        Assert.Equal(
            [
                ("Intact: 1", StatusTone.Success),
                ("Changed: 2", StatusTone.Warning),
                ("Missing: 1", StatusTone.Warning),
                ("Unexpected: 4", StatusTone.Danger),
                ("Folders missing: 1", StatusTone.Warning),
                ("Folders unexpected: 3", StatusTone.Danger),
                ("Saved originals not intact: 1", StatusTone.Danger)
            ],
            report.Counts.Select(row => (row.Text, row.Tone)));
        Assert.Equal(
            [
                ("SampleMod/Sample.dll", "Missing", StatusTone.Warning),
                ("SampleMod/config", "Folder missing", StatusTone.Warning),
                ("SampleMod/copy.dll", "Replaced by another file", StatusTone.Warning),
                ("SampleMod/denied.dll", "Not readable", StatusTone.Danger),
                ("SampleMod/file", "A file, not a folder", StatusTone.Danger),
                ("SampleMod/folder.dll", "A folder, not a file", StatusTone.Danger),
                ("SampleMod/held.dll", "In use", StatusTone.Danger),
                ("SampleMod/link", "Link, not read", StatusTone.Danger),
                ("SampleMod/linked.dll", "Has a second hard link", StatusTone.Danger),
                ("SampleMod/other", "Another folder", StatusTone.Danger),
                ("SampleMod/readme.txt", "Changed", StatusTone.Warning),
                ("winhttp.dll", "Saved original: Changed", StatusTone.Warning)
            ],
            report.Findings.Select(row => (row.Path, row.StateText, row.Tone)));
        Assert.False(report.HasMoreFindings);
    }

    [AvaloniaFact]
    public void ALongListOfFindingsIsCappedAndSaysHowManyMoreThereAre()
    {
        var findings = Enumerable.Range(1, VerificationReportViewModel.MaxFindingsShown + 3)
            .Select(index => VerificationReports.MissingFile($"SampleMod/file-{index:00}.dll"))
            .ToArray();

        var report = VerificationReportViewModel.For(VerificationReports.Damaged(0, findings), isLoader: false);

        Assert.Equal(VerificationReportViewModel.MaxFindingsShown, report.Findings.Count);
        Assert.True(report.HasMoreFindings);
        Assert.Equal("and 3 more", report.MoreFindingsText);
        Assert.Equal("Missing: 15", report.Counts[2].Text);
    }

    [AvaloniaTheory]
    [InlineData(VerificationStatus.NotInstalled, StatusTone.Neutral, "Nothing to verify")]
    [InlineData(VerificationStatus.Busy, StatusTone.Warning, "The game is in use by another operation")]
    [InlineData(VerificationStatus.RecoveryPending, StatusTone.Warning, "An interrupted operation is recorded")]
    [InlineData(VerificationStatus.TargetRejected, StatusTone.Danger, "The game folder was not read")]
    [InlineData(VerificationStatus.Unavailable, StatusTone.Danger, "The files could not be verified")]
    [InlineData(VerificationStatus.Cancelled, StatusTone.Neutral, "The check was cancelled")]
    public async Task AVerificationThatComparedNothingSaysWhyAndOffersNoRepair(
        VerificationStatus status,
        StatusTone tone,
        string title)
    {
        var verification = new ScriptedVerificationService { ModReport = InstallationVerificationReport.WithoutComparison(status) };
        var repair = new ScriptedRepairService();
        var viewModel = Create(verification, repair);

        await viewModel.VerifyAsync(Sample, "Cryostation Sample");

        var report = Assert.IsType<VerificationReportViewModel>(viewModel.Report);
        Assert.Equal(tone, report.Tone);
        Assert.Equal(title, report.Title);
        Assert.False(string.IsNullOrWhiteSpace(report.Message));
        Assert.False(report.HasCounts);
        Assert.False(report.HasFindings);
        Assert.False(viewModel.ShowRepair);
        Assert.Equal(0, repair.CheckCalls);
        Assert.Equal(
            AppStrings.VerifyLoaderNotManagedMessage,
            VerificationReportViewModel.For(InstallationVerificationReport.WithoutComparison(VerificationStatus.NotInstalled), isLoader: true).Message);
    }

    [AvaloniaFact]
    public async Task AFailingVerificationIsShownAsUnavailableAndLoggedByTypeOnly()
    {
        var logger = new CapturingLogger();
        var gate = new GameChangeGate();
        var verification = new ScriptedVerificationService { Failure = new IOException(@"C:\Users\someone\secret detail") };
        var viewModel = Create(verification, new ScriptedRepairService(), gate, logger: logger);

        await viewModel.VerifyAsync(Sample, "Cryostation Sample");

        Assert.False(viewModel.IsBusy);
        Assert.False(gate.IsGameOperationRunning);
        Assert.Equal(AppStrings.VerifyUnavailableTitle, viewModel.Report!.Title);
        Assert.False(viewModel.ShowRepair);
        var entry = Assert.Single(logger.Entries);
        Assert.Contains(typeof(IOException).FullName!, entry, StringComparison.Ordinal);
        Assert.DoesNotContain("secret detail", entry, StringComparison.Ordinal);
        Assert.DoesNotContain("someone", entry, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task VerifyIsDisabledWithItsReasonWithoutAServiceAFolderOrUsableRecords()
    {
        var none = ModIntegrityViewModel.Unavailable(GameId, "Inscryption");
        Assert.False(none.CanVerify);
        Assert.Equal(AppStrings.VerifyUnavailable, none.VerifyHelp);
        await none.VerifyAsync(Sample, "Cryostation Sample");
        Assert.False(none.IsVisible);

        var verification = new ScriptedVerificationService();
        var noFolder = Create(verification, null, rootPath: () => null, reason: () => AppStrings.InstallationGameUnavailable);
        Assert.False(noFolder.CanVerify);
        Assert.Equal(AppStrings.InstallationGameUnavailable, noFolder.VerifyHelp);

        var preview = Create(verification, null, canUseRecords: () => false, reason: () => AppStrings.InstallationPreviewReadOnly);
        Assert.False(preview.CanVerify);
        Assert.Equal(AppStrings.InstallationPreviewReadOnly, preview.VerifyHelp);
        await preview.VerifyAsync(Sample, "Cryostation Sample");

        var unsupported = new ModIntegrityViewModel(
            "shadow-tower-abyss", "Shadow Tower Abyss", () => RootPath, verification, null, () => true, () => string.Empty, null, NullLogger.Instance);
        Assert.False(unsupported.CanVerify);
        Assert.Equal(AppStrings.InstallationUnsupportedGame, unsupported.VerifyHelp);
        Assert.Empty(verification.ModCalls);
    }

    // Repair ..........................................................................

    [AvaloniaFact]
    public async Task RepairIsOfferedForMissingFilesAsksForConfirmationAndReportsEachStep()
    {
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService { Gate = new TaskCompletionSource(), StepGate = new TaskCompletionSource() };
        var gate = new GameChangeGate();
        var gateChanges = 0;
        gate.Changed += (_, _) => gateChanges++;
        var logger = new CapturingLogger();
        var viewModel = Create(verification, repair, gate, logger: logger);

        await viewModel.VerifyAsync(Sample, "Cryostation Sample");

        Assert.True(viewModel.ShowRepair);
        Assert.True(viewModel.CanRequestRepair);
        Assert.Equal(AppStrings.RepairHelp, viewModel.RepairHelp);
        Assert.Equal(1, repair.CheckCalls);
        Assert.False(viewModel.ShowRepairConfirmation);

        // Confirming without a pending confirmation does nothing.
        viewModel.ConfirmRepairCommand.Execute(null);
        Assert.Equal(0, repair.RepairCalls);

        viewModel.RequestRepairCommand.Execute(null);

        Assert.True(viewModel.ShowRepairConfirmation);
        Assert.False(viewModel.CanRequestRepair);
        Assert.True(viewModel.CanConfirmRepair);
        Assert.Null(viewModel.ConfirmRepairHelp);
        Assert.Equal(
            "Repair installs Cryostation Sample 1.0.0 in Inscryption again from the signed catalog, with the same checks as a normal "
            + "installation, as one change: it either completes or is undone. Missing files are put back. A file you changed is "
            + "never overwritten: if one is found, the repair stops before anything is changed. If anything fails, every step is "
            + "undone and the mod stays installed as it is now.",
            viewModel.RepairConfirmationText);
        Assert.Equal(0, repair.RepairCalls);
        Assert.False(gate.IsRepairRunning);

        viewModel.CancelRepairCommand.Execute(null);
        Assert.False(viewModel.ShowRepairConfirmation);
        Assert.True(viewModel.CanRequestRepair);
        Assert.Equal(0, repair.RepairCalls);

        viewModel.RequestRepairCommand.Execute(null);
        viewModel.ConfirmRepairCommand.Execute(null);

        // From the confirmation on, the gate is closed for every other game-changing action.
        Assert.Equal(1, repair.RepairCalls);
        // The command names the version and the package that were verified and confirmed.
        Assert.Equal(new ModRepairCommand(GameId, RootPath, ModId, "1.0.0", VerificationReports.PackageSha256), repair.LastCommand);
        Assert.True(viewModel.IsRepairing);
        Assert.False(viewModel.ShowRepairConfirmation);
        Assert.True(gate.IsRepairRunning);
        Assert.True(gate.BlocksGameActions);
        Assert.True(gate.IsGameOperationRunning);
        Assert.Equal(AppStrings.RepairBlocksActions, gate.BlockedReason);
        Assert.Equal(1, gateChanges);
        Assert.Equal(AppStrings.RepairStepFetching, viewModel.BusyText);
        Assert.True(viewModel.CanCancelRepairRun);
        Assert.False(viewModel.CanVerify);
        Assert.False(viewModel.CanClose);

        repair.Gate.SetResult();
        await HeadlessInput.WaitUntilAsync(() => viewModel.BusyText == AppStrings.RepairStepApplying);

        // Once the repair transaction has started the window offers no Stop: the transaction
        // decides itself how far a cancellation is honoured (ADR 0013, O8).
        Assert.False(viewModel.CanCancelRepairRun);
        viewModel.CancelRepairCommand.Execute(null);
        Assert.False(repair.RunToken.IsCancellationRequested);

        repair.StepGate.SetResult();
        await HeadlessInput.WaitUntilAsync(() => !viewModel.IsBusy);

        Assert.False(gate.IsRepairRunning);
        Assert.False(gate.BlocksGameActions);
        Assert.False(gate.IsGameOperationRunning);
        Assert.Equal(2, gateChanges);
        Assert.True(viewModel.HasRepairResult);
        Assert.Equal(StatusTone.Success, viewModel.RepairResultTone);
        Assert.Equal(AppStrings.RepairDoneTitle, viewModel.RepairResultTitle);
        Assert.Equal("Cryostation Sample 1.0.0 was installed again as one change. Every file is intact.", viewModel.RepairResultMessage);
        Assert.False(viewModel.HasReport);
        Assert.False(viewModel.ShowRepair);
        Assert.True(viewModel.CanVerify);

        // The log names the IDs and the outcomes, never a file.
        var entry = Assert.Single(logger.Entries);
        Assert.Contains("ModId=cryostation-sample", entry, StringComparison.Ordinal);
        Assert.Contains("Outcome=Repaired", entry, StringComparison.Ordinal);
        Assert.Contains("BlockingFiles=0", entry, StringComparison.Ordinal);
        Assert.DoesNotContain("Sample.dll", entry, StringComparison.Ordinal);
        Assert.DoesNotContain(RootPath, entry, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact]
    public async Task AChangedFileBlocksTheRepairAndTheExplanationNamesItAndSaysWhatTheUserCanDo()
    {
        var blocking = VerificationReports.ChangedFile("SampleMod/readme.txt");
        var verification = new ScriptedVerificationService
        {
            ModReport = VerificationReports.Damaged(1, VerificationReports.MissingFile("SampleMod/Sample.dll"), blocking)
        };
        var repair = new ScriptedRepairService
        {
            Offer = new ModRepairOffer(ModRepairAvailability.BlockedByChangedFiles, "1.0.0", true, [blocking])
        };
        var viewModel = Create(verification, repair);

        await viewModel.VerifyAsync(Sample, "Cryostation Sample");

        Assert.True(viewModel.ShowRepair);
        Assert.False(viewModel.CanRequestRepair);
        Assert.Equal(
            "Repair is not possible while the files listed below are changed. Cryostation never overwrites or deletes "
            + "a file that was changed. If you do not need your changes, delete those files yourself and verify again; "
            + "Repair then puts the original files back.\n\u2022 \u2066SampleMod/readme.txt\u2069",
            viewModel.RepairHelp);

        viewModel.RequestRepairCommand.Execute(null);
        viewModel.ConfirmRepairCommand.Execute(null);

        Assert.False(viewModel.ShowRepairConfirmation);
        Assert.Equal(0, repair.RepairCalls);
    }

    [AvaloniaTheory]
    [InlineData(ModRepairAvailability.SignedCatalogRequired, "Repair needs a signed catalog that this session has already loaded. Open Browse Mods to load it, then verify again.")]
    [InlineData(ModRepairAvailability.VersionNotInCatalog, "The signed catalog does not list version 1.0.0 of this mod for this game, so it cannot be installed again. Repair is not offered.")]
    [InlineData(ModRepairAvailability.PackageDiffers, "The signed catalog lists version 1.0.0 with a different package than the one that was installed. Repair is not offered.")]
    [InlineData(ModRepairAvailability.NotEligible, "This version may not be installed on this game right now (the mod's page says why), so Repair is not offered.")]
    [InlineData(ModRepairAvailability.InstalledVersionChanged, "The installed version or package of this mod is no longer the one that was verified. Verify the files again.")]
    [InlineData(ModRepairAvailability.CatalogChanged, "The signed catalog changed while the repair was being prepared. Verify the files again.")]
    [InlineData(ModRepairAvailability.RecordsUnavailable, "Installation records are unavailable. Install and uninstall are disabled to protect existing files.")]
    public async Task WhenTheSameVersionCannotBeInstalledAgainRepairIsDisabledWithTheReason(
        ModRepairAvailability availability,
        string reason)
    {
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService { Offer = new ModRepairOffer(availability, "1.0.0", false, []) };
        var viewModel = Create(verification, repair);

        await viewModel.VerifyAsync(Sample, "Cryostation Sample");

        // Verify still works and shows its result; only the repair is unavailable.
        Assert.Equal(AppStrings.VerifyDamagedTitle, viewModel.Report!.Title);
        Assert.True(viewModel.ShowRepair);
        Assert.False(viewModel.CanRequestRepair);
        Assert.Equal(reason, viewModel.RepairHelp);
        viewModel.RequestRepairCommand.Execute(null);
        Assert.False(viewModel.ShowRepairConfirmation);
        Assert.Equal(0, repair.RepairCalls);
    }

    [AvaloniaFact]
    public async Task AMissingPackageIsAnnouncedInTheConfirmationAndWithoutARepairServiceNothingIsOffered()
    {
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService { Offer = new ModRepairOffer(ModRepairAvailability.Available, "1.0.0", false, []) };
        var viewModel = Create(verification, repair);
        await viewModel.VerifyAsync(Sample, "Cryostation Sample");
        viewModel.RequestRepairCommand.Execute(null);

        Assert.EndsWith(
            "the mod stays installed as it is now. The package of this version is downloaded and verified first.",
            viewModel.RepairConfirmationText,
            StringComparison.Ordinal);

        var readOnly = Create(verification, null);
        await readOnly.VerifyAsync(Sample, "Cryostation Sample");
        Assert.True(readOnly.ShowRepair);
        Assert.False(readOnly.CanRequestRepair);
        Assert.Equal(AppStrings.InstallationActionsUnavailable, readOnly.RepairHelp);
    }

    [AvaloniaFact]
    public async Task ARepairThatDidNotCompleteSaysTheModIsInstalledAsBeforeOrThatRecoveryIsNeeded()
    {
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService
        {
            Result = () => new ModRepairResult(
                ModRepairOutcome.RepairFailed,
                ModRepairAvailability.Available,
                MissingOnly(),
                new InstallationResult(InstallationOutcome.RolledBack, "The operation failed and every change was rolled back."),
                null,
                [])
        };
        var gate = new GameChangeGate();
        var viewModel = Create(verification, repair, gate);
        await RepairAsync(viewModel);

        // One transaction: a failure is undone, and the mod is never left uninstalled.
        Assert.Equal(StatusTone.Warning, viewModel.RepairResultTone);
        Assert.Equal("The repair did not complete", viewModel.RepairResultTitle);
        Assert.Equal(
            "The operation failed and every change was rolled back. Every step was undone; the mod is installed as it was before the repair.",
            viewModel.RepairResultMessage);
        Assert.DoesNotContain("no longer installed", viewModel.RepairResultMessage, StringComparison.Ordinal);
        // The result from before the repair still describes the files; a new offer needs a new verification.
        Assert.Equal(AppStrings.VerifyDamagedTitle, viewModel.Report!.Title);
        Assert.False(viewModel.CanRequestRepair);
        Assert.False(gate.BlocksGameActions);

        // The rollback itself could not finish: the game waits for "Recover now", and the page is
        // asked to bring that banner into view (only for this result).
        var pointedToRecovery = 0;
        viewModel.RecoveryPointedTo += (_, _) => pointedToRecovery++;
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.RepairFailed,
            ModRepairAvailability.Available,
            MissingOnly(),
            new InstallationResult(InstallationOutcome.RecoveryRequired, "The operation failed and could not be fully rolled back."),
            null,
            []);
        await RepairAsync(viewModel);

        Assert.Equal(StatusTone.Danger, viewModel.RepairResultTone);
        Assert.Equal("The repair did not complete", viewModel.RepairResultTitle);
        Assert.Equal(
            "The operation failed and could not be fully rolled back. Cryostation could not undo every step safely, so it changes "
            + "nothing more in this game until the interrupted change is recovered. Use Recover now on this page.",
            viewModel.RepairResultMessage);
        Assert.Equal(1, pointedToRecovery);

        // A changed plan gets the launcher's own words, never a raw outcome name.
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.RepairFailed,
            ModRepairAvailability.Available,
            MissingOnly(),
            new InstallationResult(InstallationOutcome.PlanChanged, "PlanChanged"),
            null,
            []);
        await RepairAsync(viewModel);

        Assert.Equal(StatusTone.Warning, viewModel.RepairResultTone);
        Assert.Equal(AppStrings.Format(AppStrings.RepairRefusedMessage, AppStrings.InstallationPlanChanged), viewModel.RepairResultMessage);
        Assert.DoesNotContain("PlanChanged", viewModel.RepairResultMessage, StringComparison.Ordinal);
        Assert.Equal(1, pointedToRecovery);
    }

    [AvaloniaFact]
    public async Task ARepairThatChangedNothingSaysSoForEveryWayItCanStop()
    {
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService();
        var logger = new CapturingLogger();
        var viewModel = Create(verification, repair, logger: logger);

        // The repair transaction refused a file that was changed after the check.
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.Blocked,
            ModRepairAvailability.Available,
            MissingOnly(),
            new InstallationResult(
                InstallationOutcome.Conflict,
                "The operation would affect files that the launcher cannot prove it owns. Nothing was changed.",
                null,
                [new InstallationConflict("SampleMod/readme.txt", InstallationConflictKind.ModifiedOwnedFile, ModId)]),
            null,
            [new InstallationConflict("SampleMod/readme.txt", InstallationConflictKind.ModifiedOwnedFile, ModId)]);
        await RepairAsync(viewModel);
        Assert.Equal(StatusTone.Warning, viewModel.RepairResultTone);
        Assert.Equal("The repair stopped: changed files", viewModel.RepairResultTitle);
        Assert.Equal(
            "The repair refused because of the files listed below. Nothing was changed. Cryostation never overwrites "
            + "or deletes a file that was changed. If you do not need your changes, delete those files yourself, then verify and repair again."
            + "\n\u2022 \u2066SampleMod/readme.txt\u2069",
            viewModel.RepairResultMessage);
        // The earlier result stays visible, and a new offer needs a new verification.
        Assert.Equal(AppStrings.VerifyDamagedTitle, viewModel.Report!.Title);
        Assert.True(viewModel.ShowRepair);
        Assert.False(viewModel.CanRequestRepair);
        Assert.Equal(AppStrings.RepairNotCheckedHelp, viewModel.RepairHelp);
        Assert.Contains("BlockingFiles=1", logger.Entries.Last(), StringComparison.Ordinal);
        Assert.DoesNotContain("readme", logger.Entries.Last(), StringComparison.Ordinal);

        // The game stayed busy.
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.RepairFailed,
            ModRepairAvailability.Available,
            MissingOnly(),
            new InstallationResult(InstallationOutcome.Busy, "Another installation operation is using this game."),
            null,
            []);
        await RepairAsync(viewModel);
        Assert.Equal("The repair did not complete", viewModel.RepairResultTitle);
        Assert.Equal("Another installation operation is using this game. Nothing was changed.", viewModel.RepairResultMessage);

        // The transaction failed and rolled back.
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.RepairFailed,
            ModRepairAvailability.Available,
            MissingOnly(),
            new InstallationResult(InstallationOutcome.RolledBack, "The operation failed and every change was rolled back."),
            null,
            []);
        await RepairAsync(viewModel);
        Assert.Equal(
            "The operation failed and every change was rolled back. Every step was undone; the mod is installed as it was before the repair.",
            viewModel.RepairResultMessage);

        // The package could not be obtained.
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.PackageUnavailable, ModRepairAvailability.Available, MissingOnly(), null, null, []);
        await RepairAsync(viewModel);
        Assert.Equal("The repair did not start", viewModel.RepairResultTitle);
        Assert.Equal(
            "The verified package of version 1.0.0 could not be obtained. Nothing was changed. Check the Downloads page and try again.",
            viewModel.RepairResultMessage);

        // The state changed between the check and the repair, which verified again itself.
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.NotOffered, ModRepairAvailability.NothingToRepair, VerificationReports.Intact(), null, null, []);
        await RepairAsync(viewModel);
        Assert.Equal("Every file is intact, so there is nothing to repair. Nothing was changed.", viewModel.RepairResultMessage);
        Assert.Equal(AppStrings.VerifyIntactTitle, viewModel.Report!.Title);
        Assert.False(viewModel.ShowRepair);
    }

    [AvaloniaFact]
    public async Task AFinalCheckThatComparedNothingARollbackAndAPendingCleanupEachGetTheirOwnWords()
    {
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService();
        var viewModel = Create(verification, repair);

        // Installed again, but the final check could not compare: not "repaired", not "findings",
        // and the result from before the repair is not shown again.
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.RepairedStateUnconfirmed,
            ModRepairAvailability.Available,
            MissingOnly(),
            new InstallationResult(InstallationOutcome.Succeeded, "The changes were applied."),
            InstallationVerificationReport.WithoutComparison(VerificationStatus.Busy),
            []);
        await RepairAsync(viewModel);
        Assert.Equal(StatusTone.Warning, viewModel.RepairResultTone);
        Assert.Equal("Installed again; the files could not be checked afterwards", viewModel.RepairResultTitle);
        Assert.Equal(
            "Cryostation Sample 1.0.0 was installed again, but the final check could not compare the files, "
            + "so nothing is said about them. Verify the files again.",
            viewModel.RepairResultMessage);
        Assert.False(viewModel.HasReport);
        Assert.False(viewModel.ShowRepair);

        // With findings: the list is the one of the final check.
        var after = VerificationReports.Damaged(2, VerificationReports.MissingFolder("SampleMod/other"));
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.RepairedWithFindings,
            ModRepairAvailability.Available,
            MissingOnly(),
            new InstallationResult(InstallationOutcome.Succeeded, "The changes were applied."),
            after,
            []);
        await RepairAsync(viewModel);
        Assert.Equal(AppStrings.RepairDoneWithFindingsTitle, viewModel.RepairResultTitle);
        Assert.Equal(["\u2066SampleMod/other\u2069"], viewModel.Report!.Findings.Select(row => row.Path));
        Assert.Equal(["Plugin:"], viewModel.Report!.Findings.Select(row => row.RootLabel));

        // A rolled-back transaction: everything is as before the repair, and the text says exactly that.
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.RepairFailed,
            ModRepairAvailability.Available,
            MissingOnly(),
            new InstallationResult(InstallationOutcome.RolledBack, "The operation failed and every change was rolled back."),
            null,
            []);
        await RepairAsync(viewModel);
        Assert.Equal(
            "The operation failed and every change was rolled back. Every step was undone; the mod is installed as it was before the repair.",
            viewModel.RepairResultMessage);

        // The advance check found files in the way: up to five are named, then the count of the rest.
        var conflicts = Enumerable.Range(1, 7)
            .Select(index => new InstallationConflict($"SampleMod/file-{index}.dll", InstallationConflictKind.UnexpectedDirectory))
            .ToList();
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.NotOffered, ModRepairAvailability.ReinstallWouldFail, MissingOnly(), null, null, conflicts)
        {
            Preflight = new InstallationResult(
                InstallationOutcome.Conflict,
                "The operation would affect files that the launcher cannot prove it owns. Nothing was changed.",
                null,
                conflicts)
        };
        await RepairAsync(viewModel);
        Assert.Equal(
            "Cryostation checked the repair in advance, and it would not succeed: "
            + "The operation would affect files that the launcher cannot prove it owns. Nothing was changed. "
            + "The mod was left as it is. In the way:"
            + "\n\u2022 \u2066SampleMod/file-1.dll\u2069\n\u2022 \u2066SampleMod/file-2.dll\u2069\n\u2022 \u2066SampleMod/file-3.dll\u2069"
            + "\n\u2022 \u2066SampleMod/file-4.dll\u2069\n\u2022 \u2066SampleMod/file-5.dll\u2069\nand 2 more",
            viewModel.RepairResultMessage);

        // The transaction committed but could not remove its temporary files.
        var logger = new CapturingLogger();
        var flagged = Create(verification, repair, logger: logger);
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.RepairedStateUnconfirmed,
            ModRepairAvailability.Available,
            MissingOnly(),
            new InstallationResult(InstallationOutcome.Succeeded, "The changes were applied.") { CleanupPending = true },
            InstallationVerificationReport.WithoutComparison(VerificationStatus.RecoveryPending),
            []);
        await RepairAsync(flagged);
        Assert.EndsWith(
            "Temporary files of the operation could not be removed yet. The next change to this game tries again first and is refused until that works.",
            flagged.RepairResultMessage,
            StringComparison.Ordinal);
        Assert.Contains("CleanupPending=True", logger.Entries.Last(), StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task DuringARepairTheCatalogIsNotRefreshedNoDownloadIsRemovedAndNoGameIsReRegistered()
    {
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService { Gate = new TaskCompletionSource() };
        var catalog = new CountingCatalog();
        var queue = new OneDownloadQueue();
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(RootPath),
            catalog,
            queue,
            installedMods: new RecordedInstalledMods(new InstalledModsSnapshot([Sample], IsDevelopmentPreview: false)),
            installation: new HeldInstallationService(),
            verification: verification,
            modRepair: repair);
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        var integrity = game.Mods.Integrity;
        viewModel.SelectedPage = viewModel.Pages[2];
        var downloads = Assert.IsType<DownloadsScreenViewModel>(viewModel.CurrentScreen);
        var row = Assert.Single(downloads.Items);
        viewModel.SelectedPage = viewModel.Pages[1];
        var browse = Assert.IsType<BrowseModsScreenViewModel>(viewModel.CurrentScreen);
        await HeadlessInput.WaitUntilAsync(() => !browse.IsLoading && catalog.Loads > 0);

        // Before the repair everything is available.
        Assert.True(browse.CanRefresh);
        Assert.Equal(AppStrings.BrowseRefreshName, browse.RefreshHelp);
        Assert.True(row.IsRemoveEnabled);
        Assert.Equal(AppStrings.DownloadRemoveHelp, row.RemoveHelp);
        Assert.True(game.CanChangeRegistration);
        Assert.True(game.Mods.CanCheckForUpdates);

        await integrity.VerifyAsync(Sample, "Cryostation Sample");
        integrity.RequestRepairCommand.Execute(null);
        integrity.ConfirmRepairCommand.Execute(null);
        Assert.True(integrity.IsRepairing);
        var refreshes = catalog.Refreshes;

        // A repair's install is checked against the loaded catalog and installs from the download it
        // found, at the registered folder: none of the three may change under it.
        Assert.False(browse.CanRefresh);
        Assert.Equal(AppStrings.RepairBlocksActions, browse.RefreshHelp);
        browse.RefreshCommand.Execute(null);
        Assert.False(game.Mods.CanCheckForUpdates);
        Assert.Equal(AppStrings.RepairBlocksActions, game.Mods.CheckForUpdatesHelp);
        game.Mods.CheckForUpdatesCommand.Execute(null);
        Assert.Equal(refreshes, catalog.Refreshes);

        Assert.True(row.CanRemove);
        Assert.False(row.IsRemoveEnabled);
        Assert.Equal(AppStrings.RepairBlocksActions, row.RemoveHelp);
        row.RemoveCommand.Execute(null);
        Assert.Equal(0, queue.Removals);

        Assert.False(game.CanChangeRegistration);
        Assert.Equal(AppStrings.RepairBlocksActions, game.LocateGameHelp);
        Assert.Equal(AppStrings.RepairBlocksActions, game.RemoveGamePathHelp);
        Assert.Equal(AppStrings.RepairBlocksActions, game.SelectExecutableHelp);
        game.RegisterManualDirectory(@"D:\Another\Inscryption");
        Assert.Equal(AppStrings.RepairBlocksActions, game.PathErrorMessage);
        game.RegisterManualExecutable(@"D:\Another\Inscryption\Inscryption.exe");
        game.RemoveManualRegistration();
        Assert.Equal(AppStrings.RepairBlocksActions, game.PathErrorMessage);
        Assert.Equal(RootPath, game.InstallationRootPath);

        repair.Gate.SetResult();
        await HeadlessInput.WaitUntilAsync(() => !integrity.IsBusy);

        // Afterwards all of it is available again.
        Assert.True(browse.CanRefresh);
        Assert.Equal(AppStrings.BrowseRefreshName, browse.RefreshHelp);
        Assert.True(game.Mods.CanCheckForUpdates);
        Assert.True(row.IsRemoveEnabled);
        Assert.True(game.CanChangeRegistration);
        Assert.Equal(AppStrings.LocateGameUnavailable, game.LocateGameHelp);
        browse.RefreshCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => catalog.Refreshes == refreshes + 1);
        row.RemoveCommand.Execute(null);
        Assert.Equal(1, queue.Removals);
    }

    [AvaloniaFact]
    public async Task AnAdvanceRefusalAChangedPlanAndAnUnknownStateAreEachReportedAsWhatTheyAre()
    {
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService();
        var viewModel = Create(verification, repair);

        // The repair transaction was checked first and would fail: nothing was changed.
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.NotOffered, ModRepairAvailability.ReinstallWouldFail, MissingOnly(), null, null, [])
        {
            Preflight = new InstallationResult(
                InstallationOutcome.Rejected, "The downloaded package failed validation; no game files were changed.")
        };
        await RepairAsync(viewModel);
        Assert.Equal(StatusTone.Warning, viewModel.RepairResultTone);
        Assert.Equal("The repair did not start", viewModel.RepairResultTitle);
        Assert.Equal(
            "Cryostation checked the repair in advance, and it would not succeed: "
            + "The downloaded package failed validation; no game files were changed. The mod was left as it is.",
            viewModel.RepairResultMessage);
        Assert.Equal(AppStrings.VerifyDamagedTitle, viewModel.Report!.Title);

        // Something else changed the installed mod before the transaction: the records no longer
        // list the confirmed release, so the transaction changed nothing (PlanChanged).
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.NotOffered,
            ModRepairAvailability.InstalledVersionChanged,
            MissingOnly(),
            new InstallationResult(InstallationOutcome.PlanChanged, "PlanChanged"),
            null,
            []);
        await RepairAsync(viewModel);
        Assert.Equal(StatusTone.Warning, viewModel.RepairResultTone);
        Assert.Equal("The repair did not start", viewModel.RepairResultTitle);
        Assert.Equal(
            AppStrings.Format(AppStrings.RepairNothingChanged, AppStrings.RepairInstalledVersionChanged),
            viewModel.RepairResultMessage);

        // The transaction threw: nothing is known about the game, so the text does not say "nothing was changed".
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.RepairFailed,
            ModRepairAvailability.Available,
            MissingOnly(),
            new InstallationResult(InstallationOutcome.Rejected, "The operation failed unexpectedly."),
            null,
            [],
            typeof(IOException).FullName);
        await RepairAsync(viewModel);
        Assert.Equal(StatusTone.Danger, viewModel.RepairResultTone);
        Assert.Equal(AppStrings.RepairFailedTitle, viewModel.RepairResultTitle);
        Assert.Equal(AppStrings.RepairFailedMessage, viewModel.RepairResultMessage);
        Assert.DoesNotContain("Nothing was changed", viewModel.RepairResultMessage, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task AnOfferIsDroppedWhenTheInstallationRecordsChangeAndTheConfirmationSaysWhatIsTrueWhenItOpens()
    {
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService { Gate = new TaskCompletionSource() };
        var viewModel = Create(verification, repair);
        await viewModel.VerifyAsync(Sample, "Cryostation Sample");
        Assert.True(viewModel.CanRequestRepair);
        Assert.Equal(1, repair.CheckCalls);

        // Since the files were verified, the package has left this session's downloads.
        repair.Offer = new ModRepairOffer(ModRepairAvailability.Available, "1.0.0", false, []);
        viewModel.RequestRepairCommand.Execute(null);

        // The offer is read again when the confirmation opens, so its text is true at that moment.
        Assert.Equal(2, repair.CheckCalls);
        Assert.True(viewModel.ShowRepairConfirmation);
        Assert.EndsWith("The package of this version is downloaded and verified first.", viewModel.RepairConfirmationText, StringComparison.Ordinal);

        // Something was installed or uninstalled: the offer belonged to the records before that.
        viewModel.OnInstalledStateChanged();

        Assert.False(viewModel.ShowRepairConfirmation);
        Assert.False(viewModel.CanRequestRepair);
        Assert.False(viewModel.CanConfirmRepair);
        Assert.Equal(AppStrings.RepairNotCheckedHelp, viewModel.RepairHelp);
        viewModel.RequestRepairCommand.Execute(null);
        viewModel.ConfirmRepairCommand.Execute(null);
        Assert.Equal(0, repair.RepairCalls);
        // The verification result itself stays; verifying again brings a new offer.
        Assert.Equal(AppStrings.VerifyDamagedTitle, viewModel.Report!.Title);
        await viewModel.VerifyAsync(Sample, "Cryostation Sample");
        Assert.True(viewModel.CanRequestRepair);

        // An offer that is no longer available when the confirmation would open is not confirmed.
        repair.Offer = new ModRepairOffer(ModRepairAvailability.SignedCatalogRequired, "1.0.0", false, []);
        viewModel.RequestRepairCommand.Execute(null);
        Assert.False(viewModel.ShowRepairConfirmation);
        Assert.Equal(AppStrings.RepairSignedCatalogRequired, viewModel.RepairHelp);

        // A running repair is not disturbed by the changes it makes itself.
        repair.Offer = new ModRepairOffer(ModRepairAvailability.Available, "1.0.0", true, []);
        await viewModel.VerifyAsync(Sample, "Cryostation Sample");
        viewModel.RequestRepairCommand.Execute(null);
        viewModel.ConfirmRepairCommand.Execute(null);
        Assert.True(viewModel.IsRepairing);
        viewModel.OnInstalledStateChanged();
        Assert.True(viewModel.IsRepairing);
        repair.Gate.SetResult();
        await HeadlessInput.WaitUntilAsync(() => !viewModel.IsBusy);
        Assert.Equal(AppStrings.RepairDoneTitle, viewModel.RepairResultTitle);
    }

    [AvaloniaFact]
    public async Task InTheComposedLauncherAChangeOfTheRecordsDropsTheOfferAndAGameOpenedDuringARepairAsksTheLoaderNothing()
    {
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService { Gate = new TaskCompletionSource() };
        var installation = new RaisingInstallationService();
        var loader = new ScriptedLoaderService(BepInExLoaderState.InstalledExternally);
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(RootPath),
            installedMods: new RecordedInstalledMods(new InstalledModsSnapshot([Sample], IsDevelopmentPreview: false)),
            installation: installation,
            loaderService: loader,
            verification: verification,
            modRepair: repair);
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        var integrity = game.Mods.Integrity;
        viewModel.SelectedGame = game;
        await HeadlessInput.WaitUntilAsync(() => loader.StatusCalls == 1);

        // Another operation installs or uninstalls something: the offer is withdrawn.
        game.Mods.InstalledMods.Single().VerifyCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => integrity.CanRequestRepair);
        integrity.RequestRepairCommand.Execute(null);
        Assert.True(integrity.ShowRepairConfirmation);
        installation.RaiseInstalledStateChanged();
        await HeadlessInput.WaitUntilAsync(() => !integrity.ShowRepairConfirmation);
        Assert.False(integrity.CanRequestRepair);
        Assert.Equal(AppStrings.RepairNotCheckedHelp, integrity.RepairHelp);

        // A repair is running; the game is left and opened again.
        game.Mods.InstalledMods.Single().VerifyCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => integrity.CanRequestRepair);
        integrity.RequestRepairCommand.Execute(null);
        integrity.ConfirmRepairCommand.Execute(null);
        Assert.True(integrity.IsRepairing);
        var statusCalls = loader.StatusCalls;
        viewModel.SelectedGame = null;
        viewModel.SelectedGame = game;
        Dispatcher.UIThread.RunJobs();
        var overview = Assert.IsType<GameOverviewViewModel>(viewModel.CurrentScreen);

        // The new loader panel does not read the loader state while the gate is closed: that read
        // takes the game's lock and could make the repair's next step "busy".
        Assert.Equal(statusCalls, loader.StatusCalls);
        Assert.Equal(AppStrings.RepairBlocksActions, overview.BepInExLoader.Description);
        Assert.False(overview.BepInExLoader.CanRequestInstall);

        repair.Gate.SetResult();
        await HeadlessInput.WaitUntilAsync(() => !integrity.IsBusy);
        // When the gate opens, the panel reads the state it skipped.
        await HeadlessInput.WaitUntilAsync(() => loader.StatusCalls > statusCalls);
        Assert.Equal(AppStrings.LoaderStatusExternal, overview.BepInExLoader.StatusText);
    }

    [AvaloniaFact]
    public async Task ARepairCanBeStoppedWhileItStillObtainsItsPackageAndThenChangesNothing()
    {
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService { Gate = new TaskCompletionSource() };
        var gate = new GameChangeGate();
        var viewModel = Create(verification, repair, gate);
        await viewModel.VerifyAsync(Sample, "Cryostation Sample");
        viewModel.RequestRepairCommand.Execute(null);
        viewModel.ConfirmRepairCommand.Execute(null);
        Assert.True(viewModel.CanCancelRepairRun);
        Assert.False(repair.RunToken.IsCancellationRequested);

        viewModel.CancelRepairCommand.Execute(null);

        Assert.True(repair.RunToken.IsCancellationRequested);
        Assert.False(viewModel.CanCancelRepairRun);
        await HeadlessInput.WaitUntilAsync(() => !viewModel.IsBusy);
        Assert.Equal(StatusTone.Neutral, viewModel.RepairResultTone);
        Assert.Equal("The repair was cancelled", viewModel.RepairResultTitle);
        Assert.Equal("It stopped before any file of the game was changed.", viewModel.RepairResultMessage);
        Assert.False(gate.BlocksGameActions);
        Assert.False(gate.IsGameOperationRunning);
    }

    [AvaloniaFact]
    public async Task AFailingRepairServiceIsReportedTheGateIsReleasedAndOnlyTheTypeIsLogged()
    {
        var logger = new CapturingLogger();
        var gate = new GameChangeGate();
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService { Failure = new IOException(@"C:\Users\someone\secret detail") };
        var viewModel = Create(verification, repair, gate, logger: logger);

        await RepairAsync(viewModel);

        Assert.False(viewModel.IsBusy);
        Assert.False(gate.IsRepairRunning);
        Assert.False(gate.IsGameOperationRunning);
        Assert.Equal(StatusTone.Danger, viewModel.RepairResultTone);
        Assert.Equal("The repair failed unexpectedly", viewModel.RepairResultTitle);
        Assert.Equal("Verify the files again to see the mod's current state.", viewModel.RepairResultMessage);
        Assert.False(viewModel.CanRequestRepair);
        var entry = Assert.Single(logger.Entries);
        Assert.Contains(typeof(IOException).FullName!, entry, StringComparison.Ordinal);
        Assert.DoesNotContain("secret detail", entry, StringComparison.Ordinal);
    }

    // The gate ........................................................................

    [AvaloniaFact]
    public async Task DuringRemoveAllNothingCanBeVerifiedOrRepairedAndAnOpenConfirmationIsWithdrawn()
    {
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService();
        var gate = new GameChangeGate();
        var viewModel = Create(verification, repair, gate);
        await viewModel.VerifyAsync(Sample, "Cryostation Sample");
        viewModel.RequestRepairCommand.Execute(null);
        Assert.True(viewModel.ShowRepairConfirmation);

        gate.SetRemoveAllRunning(true);

        Assert.False(viewModel.ShowRepairConfirmation);
        Assert.False(viewModel.CanRequestRepair);
        Assert.Equal(AppStrings.RemoveAllBlocksActions, viewModel.RepairHelp);
        Assert.False(viewModel.CanVerify);
        Assert.Equal(AppStrings.RemoveAllBlocksActions, viewModel.VerifyHelp);
        viewModel.RequestRepairCommand.Execute(null);
        viewModel.ConfirmRepairCommand.Execute(null);
        await viewModel.VerifyAsync(Sample, "Cryostation Sample");
        Assert.Equal(0, repair.RepairCalls);
        Assert.Single(verification.ModCalls);

        gate.SetRemoveAllRunning(false);

        Assert.True(viewModel.CanVerify);
        Assert.True(viewModel.CanRequestRepair);
        Assert.Equal(AppStrings.RepairHelp, viewModel.RepairHelp);
    }

    [AvaloniaFact]
    public async Task WhileAnotherOperationChangesAGameARepairCanBeNeitherRequestedNorConfirmed()
    {
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService();
        var gate = new GameChangeGate();
        var viewModel = Create(verification, repair, gate);
        await viewModel.VerifyAsync(Sample, "Cryostation Sample");

        // A mod installation, an uninstall or a loader operation is in flight.
        var operation = gate.BeginGameOperation(GameId);

        Assert.False(viewModel.CanRequestRepair);
        Assert.Equal(AppStrings.RepairBlockedByGameOperation, viewModel.RepairHelp);
        viewModel.RequestRepairCommand.Execute(null);
        Assert.False(viewModel.ShowRepairConfirmation);

        operation.Dispose();
        viewModel.RequestRepairCommand.Execute(null);
        Assert.True(viewModel.CanConfirmRepair);

        // An operation that starts while the confirmation is open disables confirming; the confirmation waits.
        operation = gate.BeginGameOperation(GameId);
        Assert.True(viewModel.ShowRepairConfirmation);
        Assert.False(viewModel.CanConfirmRepair);
        Assert.Equal(AppStrings.RepairBlockedByGameOperation, viewModel.ConfirmRepairHelp);
        viewModel.ConfirmRepairCommand.Execute(null);
        Assert.Equal(0, repair.RepairCalls);

        operation.Dispose();
        Assert.True(viewModel.CanConfirmRepair);
        viewModel.ConfirmRepairCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => !viewModel.IsBusy);
        Assert.Equal(1, repair.RepairCalls);
    }

    [Fact]
    public void TheGateCountsARepairAsAGameOperationAndReleasesBothEvenWhenAListenerFails()
    {
        var gate = new GameChangeGate();
        Assert.Equal(AppStrings.RepairBlocksActions, gate.BlockedReason);
        var changes = 0;
        var operations = 0;
        gate.Changed += (_, _) => changes++;
        gate.GameOperationsChanged += (_, _) => operations++;

        var repair = gate.BeginRepair();

        Assert.True(gate.IsRepairRunning);
        Assert.True(gate.BlocksGameActions);
        Assert.True(gate.IsGameOperationRunning);
        Assert.False(gate.IsRemoveAllRunning);
        Assert.Equal((1, 1), (changes, operations));

        repair.Dispose();
        repair.Dispose();

        Assert.False(gate.IsRepairRunning);
        Assert.False(gate.BlocksGameActions);
        Assert.False(gate.IsGameOperationRunning);
        Assert.Equal((2, 2), (changes, operations));

        // "Remove all mods" names its own reason.
        gate.SetRemoveAllRunning(true);
        Assert.Equal(AppStrings.RemoveAllBlocksActions, gate.BlockedReason);
        gate.SetRemoveAllRunning(false);

        // A listener that fails when the repair starts leaves nothing counted.
        var failing = new GameChangeGate();
        failing.Changed += (_, _) => throw new InvalidOperationException("listener");
        Assert.Throws<InvalidOperationException>(() => failing.BeginRepair());
        Assert.False(failing.IsRepairRunning);
        Assert.False(failing.IsGameOperationRunning);

        // A listener that fails when the repair ends still releases the game operation.
        var late = new GameChangeGate();
        var scope = late.BeginRepair();
        late.Changed += (_, _) => throw new InvalidOperationException("listener");
        Assert.Throws<InvalidOperationException>(scope.Dispose);
        Assert.False(late.IsRepairRunning);
        Assert.False(late.IsGameOperationRunning);
    }

    // The composed launcher and the real view .........................................

    [AvaloniaFact]
    public async Task VerifyAndRepairAreWiredInTheGameOverviewAndARepairDisablesTheOtherGameActions()
    {
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService { Gate = new TaskCompletionSource() };
        var installation = new HeldInstallationService();
        var loader = new ScriptedLoaderService(BepInExLoaderState.InstalledByCryostation);
        var removal = new FakeModRemovalService
        {
            Plan = new ManagedModRemovalPlan(true, [new ManagedGameContent(GameId, [ModId], HasManagedLoader: true)])
        };
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(RootPath),
            installedMods: new RecordedInstalledMods(new InstalledModsSnapshot([Sample], IsDevelopmentPreview: false)),
            installation: installation,
            loaderService: loader,
            modRemoval: removal,
            verification: verification,
            modRepair: repair);
        var window = new MainWindow(viewModel) { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            viewModel.SelectedPage = viewModel.Pages[3];
            var removeAll = Assert.IsType<InstalledModsScreenViewModel>(viewModel.CurrentScreen).RemoveAll;
            var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
            viewModel.SelectedGame = game;
            Dispatcher.UIThread.RunJobs();
            await HeadlessInput.WaitUntilAsync(
                () => window.GetVisualDescendants().OfType<GameOverviewView>().Any(view => ReferenceEquals(view.DataContext, viewModel.CurrentScreen)));
            var overview = Assert.IsType<GameOverviewViewModel>(viewModel.CurrentScreen);
            await HeadlessInput.WaitUntilAsync(() => !overview.BepInExLoader.IsBusy);
            var view = window.GetVisualDescendants().OfType<GameOverviewView>().Single();
            var panel = Assert.IsType<Border>(view.FindControl<Border>("ModIntegrityPanel"));
            var verify = HeadlessInput.ByAutomationId<Button>(window, "InstalledModVerifyButton");
            var uninstall = HeadlessInput.ByAutomationId<Button>(window, "InstalledModUninstallButton");

            // Before anything is verified there is no panel; the button says what it does.
            Assert.False(panel.IsVisible);
            Assert.True(verify.IsEffectivelyEnabled);
            Assert.Equal(AppStrings.ModVerifyFilesHelp, ToolTip.GetTip(verify));
            Assert.Equal(AppStrings.ModVerifyFilesHelp, AutomationProperties.GetHelpText(verify));
            Assert.Equal("Verify the files of cryostation-sample", AutomationProperties.GetName(verify));

            HeadlessInput.Click(window, verify);
            await HeadlessInput.WaitUntilAsync(() => game.Mods.Integrity.HasReport);

            Assert.Equal(new ModVerificationCommand(GameId, RootPath, ModId), Assert.Single(verification.ModCalls));
            Assert.True(panel.IsEffectivelyVisible);
            var result = Within<InfoBar>(view.FindControl<ContentControl>("ModVerificationReport")!, "VerificationResult");
            Assert.Equal(StatusTone.Warning, result.Severity);
            Assert.Equal(AppStrings.VerifyDamagedTitle, result.Title);
            var counts = view.FindControl<ContentControl>("ModVerificationReport")!
                .GetVisualDescendants().OfType<StatusBadge>().Select(badge => badge.Text).ToList();
            Assert.Equal(
                ["Intact: 2", "Changed: 0", "Missing: 1", "Unexpected: 0", "Folders missing: 1", "Missing", "Folder missing"],
                counts);
            var paths = view.FindControl<ContentControl>("ModVerificationReport")!
                .GetVisualDescendants().OfType<ItemsControl>()
                .Single(items => AutomationProperties.GetAutomationId(items) == "VerificationFindings")
                .GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text).ToList();
            // The root label is its own text element beside each isolated path (q78, L3).
            Assert.Contains("\u2066SampleMod/Sample.dll\u2069", paths);
            Assert.Contains("\u2066SampleMod/config\u2069", paths);
            Assert.Equal(2, paths.Count(text => text == "Plugin:"));

            // Repair asks first and states what will happen.
            var repairButton = HeadlessInput.ByAutomationId<Button>(window, "ModRepairButton");
            Assert.True(repairButton.IsEffectivelyEnabled);
            Assert.Equal(AppStrings.RepairHelp, ToolTip.GetTip(repairButton));
            HeadlessInput.Click(window, repairButton);
            Assert.Equal(0, repair.RepairCalls);
            var confirmation = HeadlessInput.ByAutomationId<TextBlock>(window, "ModRepairConfirmation");
            Assert.True(confirmation.IsEffectivelyVisible);
            Assert.Contains("installs cryostation-sample 1.0.0 in Inscryption again", confirmation.Text, StringComparison.Ordinal);
            Assert.Contains("never overwritten", confirmation.Text, StringComparison.Ordinal);
            Assert.False(repairButton.IsEffectivelyVisible);

            HeadlessInput.Click(window, HeadlessInput.ByAutomationId<Button>(window, "ModRepairCancelButton"));
            Assert.False(confirmation.IsEffectivelyVisible);
            Assert.Equal(0, repair.RepairCalls);

            HeadlessInput.Click(window, repairButton);
            HeadlessInput.Click(window, HeadlessInput.ByAutomationId<Button>(window, "ModRepairConfirmButton"));

            // While the repair runs: every other game-changing action is disabled and says why.
            Assert.Equal(1, repair.RepairCalls);
            Assert.True(game.Mods.Integrity.IsRepairing);
            var progress = HeadlessInput.ByAutomationId<TextBlock>(window, "ModIntegrityProgress");
            Assert.True(progress.IsEffectivelyVisible);
            Assert.Equal(AppStrings.RepairStepFetching, progress.Text);
            Assert.False(verify.IsEffectivelyEnabled);
            Assert.False(uninstall.IsEffectivelyEnabled);
            Assert.Equal(AppStrings.RepairBlocksActions, ToolTip.GetTip(uninstall));
            Assert.False(removeAll.CanRequest);
            Assert.Equal(AppStrings.RemoveAllBlockedByGameOperation, removeAll.RequestHelp);
            Assert.False(overview.BepInExLoader.CanRequestUninstall);
            Assert.Equal(AppStrings.RepairBlocksActions, overview.BepInExLoader.Description);
            var loaderVerify = HeadlessInput.ByAutomationId<Button>(window, "VerifyBepInExLoaderButton");
            Assert.False(loaderVerify.IsEffectivelyEnabled);
            Assert.Equal(AppStrings.RepairBlocksActions, ToolTip.GetTip(loaderVerify));
            var row = game.Mods.InstalledMods.Single();
            row.RequestUninstallCommand.Execute(null);
            row.ConfirmUninstallCommand.Execute(null);
            Assert.Equal(0, installation.UninstallCalls);
            Assert.False(HeadlessInput.ByAutomationId<Button>(window, "ModIntegrityCloseButton").IsEffectivelyEnabled);

            repair.Gate.SetResult();
            await HeadlessInput.WaitUntilAsync(() => !game.Mods.Integrity.IsBusy);

            var summary = HeadlessInput.ByAutomationId<InfoBar>(window, "ModRepairResult");
            Assert.True(summary.IsEffectivelyVisible);
            Assert.Equal(StatusTone.Success, summary.Severity);
            Assert.Equal(AppStrings.RepairDoneTitle, summary.Title);
            Assert.True(verify.IsEffectivelyEnabled);
            Assert.True(uninstall.IsEffectivelyEnabled);
            Assert.True(removeAll.CanRequest);
            Assert.True(loaderVerify.IsEffectivelyEnabled);

            // The loader has its own "Verify files"; its result appears in the loader panel.
            HeadlessInput.Click(window, loaderVerify);
            await HeadlessInput.WaitUntilAsync(() => overview.BepInExLoader.HasVerificationReport);
            Assert.Equal((GameId, RootPath), Assert.Single(verification.LoaderCalls));
            var loaderResult = Within<InfoBar>(view.FindControl<ContentControl>("LoaderVerificationReport")!, "VerificationResult");
            Assert.Equal(StatusTone.Success, loaderResult.Severity);
            Assert.Equal(
                "Checked 14 files and 2 saved original game files. Everything matches what Cryostation installed.",
                loaderResult.Message);

            // The result belongs to the game, so it is still there after leaving and reopening it.
            viewModel.SelectedGame = null;
            viewModel.SelectedGame = game;
            Dispatcher.UIThread.RunJobs();
            Assert.True(game.Mods.Integrity.HasRepairResult);

            HeadlessInput.Click(window, HeadlessInput.ByAutomationId<Button>(window, "ModIntegrityCloseButton"));
            Assert.False(game.Mods.Integrity.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task WhileRemoveAllRunsVerifyIsDisabledInTheViewAndWithoutAServiceItExplainsWhy()
    {
        var verification = new ScriptedVerificationService();
        var removalGate = new TaskCompletionSource();
        var removal = new FakeModRemovalService
        {
            Plan = new ManagedModRemovalPlan(true, [new ManagedGameContent(GameId, [ModId], HasManagedLoader: false)]),
            Gate = removalGate
        };
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(RootPath),
            installedMods: new RecordedInstalledMods(new InstalledModsSnapshot([Sample], IsDevelopmentPreview: false)),
            installation: new HeldInstallationService(),
            modRemoval: removal,
            verification: verification);
        var window = new MainWindow(viewModel) { Width = 760, Height = 540 };
        window.Show();
        try
        {
            viewModel.SelectedPage = viewModel.Pages[3];
            var removeAll = Assert.IsType<InstalledModsScreenViewModel>(viewModel.CurrentScreen).RemoveAll;
            var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
            viewModel.SelectedGame = game;
            Dispatcher.UIThread.RunJobs();
            var verify = HeadlessInput.ByAutomationId<Button>(window, "InstalledModVerifyButton");
            Assert.True(verify.IsEffectivelyEnabled);

            await removeAll.RequestAsync();
            var run = removeAll.ConfirmAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.False(verify.IsEffectivelyEnabled);
            Assert.Equal(AppStrings.RemoveAllBlocksActions, ToolTip.GetTip(verify));
            Assert.True(ToolTip.GetShowOnDisabled(verify));
            HeadlessInput.Click(window, verify);
            Assert.Empty(verification.ModCalls);

            removalGate.SetResult();
            await run;
            Dispatcher.UIThread.RunJobs();
            Assert.True(verify.IsEffectivelyEnabled);
        }
        finally
        {
            window.Close();
        }

        // A session without installation records: the button is there, disabled, with the reason.
        using var plain = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(RootPath),
            installedMods: new RecordedInstalledMods(new InstalledModsSnapshot([Sample], IsDevelopmentPreview: false)));
        var integrity = plain.Games.Single(candidate => candidate.Id == GameId).Mods.Integrity;
        Assert.False(integrity.CanVerify);
        Assert.Equal(AppStrings.VerifyUnavailable, integrity.VerifyHelp);
    }

    [AvaloniaFact]
    public async Task TheLoaderOffersVerifyOnlyForALoaderThatCryostationInstalled()
    {
        var verification = new ScriptedVerificationService
        {
            LoaderReport = new InstallationVerificationReport(
                VerificationStatus.Damaged,
                "5.4.23.6",
                null,
                new VerificationCounts(13, 1, 0, 0),
                VerificationCounts.None,
                new VerificationCounts(1, 0, 1, 0),
                [
                    new VerificationFinding(VerifiedItemKind.OriginalBackup, "doorstop_config.ini", VerifiedItemState.Missing, VerificationDetail.None),
                    VerificationReports.ChangedFile("winhttp.dll")
                ])
        };
        var gate = new GameChangeGate();
        var managed = Loader(BepInExLoaderState.Modified, verification, gate);
        await managed.RefreshAsync();

        Assert.True(managed.ShowVerifyFiles);
        Assert.True(managed.CanVerifyFiles);
        Assert.Equal(AppStrings.LoaderVerifyFilesHelp, managed.VerifyFilesHelp);

        managed.VerifyFilesCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => managed.HasVerificationReport);

        Assert.Equal((GameId, RootPath), Assert.Single(verification.LoaderCalls));
        var report = managed.VerificationReport!;
        Assert.Equal(AppStrings.VerifyDamagedTitle, report.Title);
        Assert.Equal(
            ["Intact: 13", "Changed: 1", "Missing: 0", "Unexpected: 0", "Saved originals not intact: 1"],
            report.Counts.Select(row => row.Text));
        Assert.Equal(
            [("doorstop_config.ini", "Saved original: Missing"), ("winhttp.dll", "Changed")],
            report.Findings.Select(row => (row.Path, row.StateText)));
        Assert.False(gate.IsGameOperationRunning);

        // During "Remove all mods" or a repair the action is disabled with that reason.
        using (gate.BeginRepair())
        {
            Assert.False(managed.CanVerifyFiles);
            Assert.Equal(AppStrings.RepairBlocksActions, managed.VerifyFilesHelp);
        }

        // An external loader has no record, so there is nothing to offer.
        var external = Loader(BepInExLoaderState.InstalledExternally, verification, gate);
        await external.RefreshAsync();
        Assert.False(external.ShowVerifyFiles);
        Assert.False(external.CanVerifyFiles);
        external.VerifyFilesCommand.Execute(null);
        Assert.Single(verification.LoaderCalls);

        // Without a verification service the managed loader's button explains why it is disabled.
        var without = Loader(BepInExLoaderState.InstalledByCryostation, null, gate);
        await without.RefreshAsync();
        Assert.True(without.ShowVerifyFiles);
        Assert.False(without.CanVerifyFiles);
        Assert.Equal(AppStrings.VerifyUnavailable, without.VerifyFilesHelp);

        // A failing check is shown as unavailable and releases the gate.
        verification.Failure = new IOException("secret detail");
        managed.VerifyFilesCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => !managed.IsVerifyingFiles && managed.HasVerificationReport);
        Assert.Equal(AppStrings.VerifyUnavailableTitle, managed.VerificationReport!.Title);
        Assert.False(gate.IsGameOperationRunning);
    }

    // q97: a sentence added to a repair result (temporary files left, note left) comes before the
    // list of files, which always ends the message; it never lands on the last file's line.
    [AvaloniaFact]
    public async Task ARefusedRepairNamesItsFilesAfterTheCleanupAndNoteSentences()
    {
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService();
        var viewModel = Create(verification, repair);
        var conflict = new InstallationConflict("SampleMod/readme.txt", InstallationConflictKind.ModifiedOwnedFile, ModId);
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.Blocked,
            ModRepairAvailability.Available,
            MissingOnly(),
            new InstallationResult(
                InstallationOutcome.Conflict,
                "The operation would affect files that the launcher cannot prove it owns. Nothing was changed.",
                null,
                [conflict]) { CleanupPending = true },
            null,
            [conflict])
        {
            RecordLeft = true
        };

        await RepairAsync(viewModel);

        Assert.Equal(
            AppStrings.RepairBlockedMessage + " " + AppStrings.RepairCleanupPending + " " + AppStrings.RepairRecordLeft
            + "\n• ⁦SampleMod/readme.txt⁩",
            viewModel.RepairResultMessage);
        var sentences = ListAssert.ListIsLast(viewModel.RepairResultMessage, 1);
        Assert.EndsWith(AppStrings.RepairRecordLeft, sentences, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task ARepairWhoseAdvanceCheckFailedNamesTheFilesInTheWayAfterTheNoteSentence()
    {
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService();
        var viewModel = Create(verification, repair);
        var conflicts = Enumerable.Range(1, 7)
            .Select(index => new InstallationConflict($"SampleMod/file-{index}.dll", InstallationConflictKind.UnexpectedDirectory))
            .ToList();
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.NotOffered, ModRepairAvailability.ReinstallWouldFail, MissingOnly(), null, null, conflicts)
        {
            Preflight = new InstallationResult(InstallationOutcome.Conflict, "The check refused.", null, conflicts),
            RecordLeft = true
        };

        await RepairAsync(viewModel);

        Assert.Equal(
            AppStrings.Format(AppStrings.RepairReinstallWouldFail, "The check refused.") + " " + AppStrings.RepairRecordLeft
            + " In the way:"
            + "\n• ⁦SampleMod/file-1.dll⁩\n• ⁦SampleMod/file-2.dll⁩\n• ⁦SampleMod/file-3.dll⁩"
            + "\n• ⁦SampleMod/file-4.dll⁩\n• ⁦SampleMod/file-5.dll⁩\nand 2 more",
            viewModel.RepairResultMessage);
        var sentences = ListAssert.ListIsLast(viewModel.RepairResultMessage, 5, more: 2);
        Assert.EndsWith(AppStrings.RepairRecordLeft + " In the way:", sentences, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task ARepairNotOfferedForChangedFilesNamesThemAfterTheNoteSentence()
    {
        var blocking = VerificationReports.ChangedFile("SampleMod/readme.txt");
        var verification = new ScriptedVerificationService { ModReport = MissingOnly() };
        var repair = new ScriptedRepairService();
        var viewModel = Create(verification, repair);
        repair.Result = () => new ModRepairResult(
            ModRepairOutcome.NotOffered,
            ModRepairAvailability.BlockedByChangedFiles,
            VerificationReports.Damaged(1, VerificationReports.MissingFile("SampleMod/Sample.dll"), blocking),
            null,
            null,
            [])
        {
            RecordLeft = true
        };

        await RepairAsync(viewModel);

        Assert.Equal(
            AppStrings.Format(AppStrings.RepairNothingChanged, AppStrings.RepairBlockedByChangedFiles) + " " + AppStrings.RepairRecordLeft
            + "\n• ⁦SampleMod/readme.txt⁩",
            viewModel.RepairResultMessage);
        ListAssert.ListIsLast(viewModel.RepairResultMessage, 1);
    }

    // Helpers .........................................................................

    private static InstallationVerificationReport MissingOnly() => VerificationReports.Damaged(
        2,
        VerificationReports.MissingFile("SampleMod/Sample.dll"),
        VerificationReports.MissingFolder("SampleMod/config"));

    private static T Within<T>(Avalonia.Visual root, string automationId)
        where T : Control =>
        Assert.Single(
            root.GetVisualDescendants().OfType<T>(),
            control => AutomationProperties.GetAutomationId(control) == automationId);

    /// <summary>Verifies the sample, requests the repair and confirms it.</summary>
    private static async Task RepairAsync(ModIntegrityViewModel viewModel)
    {
        await viewModel.VerifyAsync(Sample, "Cryostation Sample");
        viewModel.RequestRepairCommand.Execute(null);
        Assert.True(viewModel.ShowRepairConfirmation);
        viewModel.ConfirmRepairCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => !viewModel.IsBusy);
    }

    private static ModIntegrityViewModel Create(
        IInstallationVerificationService? verification,
        IModRepairService? repair,
        GameChangeGate? gate = null,
        Func<string?>? rootPath = null,
        Func<bool>? canUseRecords = null,
        Func<string>? reason = null,
        ILogger? logger = null) => new(
        GameId,
        "Inscryption",
        rootPath ?? (() => RootPath),
        verification,
        repair,
        canUseRecords ?? (() => true),
        reason ?? (() => AppStrings.VerifyUnavailable),
        gate,
        logger ?? NullLogger.Instance);

    private static BepInExLoaderViewModel Loader(
        BepInExLoaderState state,
        IInstallationVerificationService? verification,
        GameChangeGate gate)
    {
        var library = new RegisteredGameLibrarySource(RootPath);
        var game = new GameViewModel(
            library.GetGames().Single(candidate => candidate.Id == GameId),
            _ => { },
            library,
            null,
            NullLogger.Instance,
            GameModsViewModel.None(GameId, "Inscryption"));
        return new BepInExLoaderViewModel(game, new ScriptedLoaderService(state), NullLogger.Instance, gate, verification);
    }

    /// <summary>A catalog that is configured but empty, and counts how often it is loaded and refreshed.</summary>
    private sealed class CountingCatalog : Launcher.Core.Catalog.ICatalogService
    {
        public int Loads { get; private set; }

        public int Refreshes { get; private set; }

        public CatalogSourceInfo Source { get; } = new(CatalogSourceKind.Remote, "catalog.example.test");

        public Task<CatalogLoadResult> LoadAsync(bool refresh, CancellationToken cancellationToken)
        {
            Loads++;
            if (refresh)
            {
                Refreshes++;
            }

            return Task.FromResult(CatalogLoadResult.Loaded(
                new CatalogSnapshot(1, 1, DateTimeOffset.UnixEpoch, [], []), DateTimeOffset.UnixEpoch, CatalogTrust.Signed));
        }
    }

    /// <summary>A download list with one finished item that counts removals.</summary>
    private sealed class OneDownloadQueue : Launcher.Core.Downloads.IDownloadQueue
    {
        private readonly Launcher.Core.Downloads.DownloadSnapshot _item = new(
            Guid.NewGuid(),
            new Launcher.Core.Downloads.PackageDownloadRequest(
                ModId, SemanticVersion.Parse("1.0.0"), new Uri("https://catalog.example.test/sample.umod"), VerificationReports.PackageSha256, 1234),
            "Cryostation Sample",
            Launcher.Core.Downloads.DownloadState.Completed,
            1234,
            1234,
            Launcher.Core.Downloads.DownloadFailureKind.None,
            FromCache: true,
            Path.Combine(Path.GetTempPath(), "uml-test-package.umod"));

        public event EventHandler<Launcher.Core.Downloads.DownloadQueueChangedEventArgs>? Changed
        {
            add { }
            remove { }
        }

        public int Removals { get; private set; }

        public IReadOnlyList<Launcher.Core.Downloads.DownloadSnapshot> GetItems() => [_item];

        public Launcher.Core.Downloads.DownloadSnapshot Enqueue(Launcher.Core.Downloads.PackageDownloadRequest request, string displayName) => _item;

        public bool Cancel(Guid id) => false;

        public bool Retry(Guid id) => false;

        public bool Remove(Guid id)
        {
            Removals++;
            return true;
        }
    }

    /// <summary>An installation service whose only behaviour is to announce that the records changed.</summary>
    private sealed class RaisingInstallationService : IModInstallationService
    {
        public event EventHandler? InstalledStateChanged;

        public bool SupportsGame(string gameId) => gameId is "inscryption" or "skul";

        public void RaiseInstalledStateChanged() => InstalledStateChanged?.Invoke(this, EventArgs.Empty);

        public Task<InstallationResult> InstallAsync(ModInstallCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Nothing is installed in this test.");

        public Task<InstallationResult> UninstallAsync(ModUninstallCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Nothing is uninstalled in this test.");
    }

    private sealed class CapturingLogger : ILogger
    {
        private readonly ConcurrentQueue<string> _entries = new();

        public IReadOnlyCollection<string> Entries => _entries;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(" ", pairs.Select(pair => $"{pair.Key}={pair.Value}"))
                : string.Empty;
            _entries.Enqueue($"{formatter(state, exception)} | {values} | {exception}");
        }
    }
}
