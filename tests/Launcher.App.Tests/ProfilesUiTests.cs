using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Core.Catalog;
using Launcher.Core.Installations;
using Launcher.Core.Launching;
using Launcher.Core.Profiles;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>Named profiles on the game overview (ADR 0011): view models, the gate and headless clicks.</summary>
public sealed partial class ProfilesUiTests
{
    private const string GameId = "inscryption";
    private const string SecretName = "Secret Name 42";
    private static readonly string RootPath = Path.Combine(Path.GetTempPath(), "uml-test-game-profiles");

    [AvaloniaFact]
    public void TheSectionExistsOnlyWithAProfileServiceAndTheSingleSetNoteOnlyWithout()
    {
        var unavailable = GameProfilesViewModel.Unavailable(GameId, "Inscryption");
        Assert.False(unavailable.IsAvailable);
        Assert.True(unavailable.ShowSingleProfileNote);

        var available = Create(new ScriptedProfileService(), new ScriptedSwitchService());
        Assert.True(available.IsAvailable);
        Assert.False(available.ShowSingleProfileNote);
    }

    [AvaloniaFact]
    public void AProfileIsCreatedFromTheCurrentModsWithTheNameRulesExplained()
    {
        var profiles = new ScriptedProfileService();
        var viewModel = Create(profiles, new ScriptedSwitchService());
        viewModel.Reload();
        Assert.True(viewModel.ShowEmpty);
        Assert.Equal(AppStrings.ProfilesCurrentNoMatch, viewModel.CurrentText);

        viewModel.RequestCreateCommand.Execute(null);
        Assert.True(viewModel.IsCreating);
        viewModel.NewName = "two  spaces";
        viewModel.SaveCreateCommand.Execute(null);
        Assert.Equal(AppStrings.ProfileNameDoubleSpace, viewModel.NameError);
        Assert.True(viewModel.IsCreating);

        viewModel.NewName = "Vanilla+";
        viewModel.SaveCreateCommand.Execute(null);

        Assert.False(viewModel.IsCreating);
        var row = Assert.Single(viewModel.Rows);
        Assert.Equal("Vanilla+", row.Name);
        Assert.True(row.IsCurrent);
        Assert.Equal(AppStrings.Format(AppStrings.ProfilesCurrentMatch, "Vanilla+"), viewModel.CurrentText);
        Assert.StartsWith(AppStrings.Format(AppStrings.ProfileModCountMany, 2), row.Detail, StringComparison.Ordinal);

        viewModel.RequestCreateCommand.Execute(null);
        viewModel.NewName = "VANILLA+";
        viewModel.SaveCreateCommand.Execute(null);
        Assert.Equal(AppStrings.ProfileNameTaken, viewModel.NameError);
    }

    [AvaloniaTheory]
    [InlineData(ProfileWriteOutcome.LimitReached)]
    [InlineData(ProfileWriteOutcome.StoreUnavailable)]
    [InlineData(ProfileWriteOutcome.RecordsUnavailable)]
    [InlineData(ProfileWriteOutcome.InvalidEntries)]
    public void AWriteThatFailsSaysWhyAndChangesNothing(ProfileWriteOutcome outcome)
    {
        var profiles = new ScriptedProfileService { NextWrite = new ProfileWriteResult(outcome) };
        var viewModel = Create(profiles, new ScriptedSwitchService());
        viewModel.Reload();
        viewModel.RequestCreateCommand.Execute(null);
        viewModel.NewName = "Run";

        viewModel.SaveCreateCommand.Execute(null);

        Assert.True(viewModel.HasEditResult);
        Assert.Equal(outcome == ProfileWriteOutcome.StoreUnavailable ? StatusTone.Danger : StatusTone.Warning, viewModel.EditResultTone);
        Assert.Empty(viewModel.Rows);
    }

    [AvaloniaFact]
    public void RenameSaveCurrentAndDeleteCarryTheRevisionAndAConflictIsExplained()
    {
        var profiles = new ScriptedProfileService();
        var profile = profiles.Add("Run", ScriptedProfileService.Entry("cryostation-sample", "1.0.0"));
        var viewModel = Create(profiles, new ScriptedSwitchService());
        viewModel.Reload();
        var row = Assert.Single(viewModel.Rows);

        row.RequestRenameCommand.Execute(null);
        Assert.True(row.IsRenaming);
        Assert.Equal("Run", row.RenameText);
        row.RenameText = "bad\u202Ename";
        row.SaveRenameCommand.Execute(null);
        Assert.Equal(AppStrings.ProfileNameInvalidCharacter, row.RenameError);
        row.RenameText = "Run 2";
        row.SaveRenameCommand.Execute(null);
        Assert.Contains($"rename:{profile.Id}:1:Run 2", profiles.Calls);
        row = Assert.Single(viewModel.Rows);
        Assert.Equal("Run 2", row.Name);

        profiles.NextWrite = new ProfileWriteResult(ProfileWriteOutcome.Conflict);
        row.SaveCurrentCommand.Execute(null);
        Assert.Equal(AppStrings.ProfileConflict, viewModel.EditResultMessage);
        Assert.Contains($"save-current:{profile.Id}:2", profiles.Calls);

        row = Assert.Single(viewModel.Rows);
        row.RequestDeleteCommand.Execute(null);
        Assert.True(row.IsConfirmingDelete);
        Assert.Equal(AppStrings.Format(AppStrings.ProfileDeleteConfirmTitle, "Run 2"), row.DeleteConfirmTitle);
        row.ConfirmDeleteCommand.Execute(null);
        Assert.Contains($"delete:{profile.Id}:2", profiles.Calls);
        Assert.Empty(viewModel.Rows);
    }

    [AvaloniaFact]
    public void ADamagedProfileIsListedAndCanOnlyBeDeleted()
    {
        var profiles = new ScriptedProfileService();
        profiles.Damaged.Add("00000000-0000-4000-8000-000000000999");
        var viewModel = Create(profiles, new ScriptedSwitchService());
        viewModel.Reload();
        var row = Assert.Single(viewModel.Rows);

        Assert.True(row.IsDamaged);
        Assert.False(row.CanSwitch);
        Assert.False(row.CanEditProfile);
        Assert.True(row.CanEdit);
        row.RequestDeleteCommand.Execute(null);
        row.ConfirmDeleteCommand.Execute(null);
        Assert.Contains("delete:00000000-0000-4000-8000-000000000999:any", profiles.Calls);
    }

    [AvaloniaFact]
    public async Task TheConfirmationListsEveryChangeAndTheSwitchClosesTheGateForItsWholeRun()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Challenge run", ScriptedProfileService.Entry("new-mod", "0.3.0"));
        var switcher = new ScriptedSwitchService
        {
            Hold = new TaskCompletionSource(),
            HeldProgress = new ProfileSwitchProgress(ProfileSwitchPhase.Downloading, 4)
        };
        var gate = new GameChangeGate();
        var viewModel = Create(profiles, switcher, gate);
        viewModel.Reload();

        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);

        Assert.True(viewModel.ShowConfirmation);
        Assert.Equal(AppStrings.Format(AppStrings.ProfileConfirmTitle, "Inscryption", "Challenge run"), viewModel.PlanTitle);
        Assert.Equal(
            [
                AppStrings.ProfileChangeRemove,
                AppStrings.Format(AppStrings.ProfileChangeUpdate, "1.1.0"),
                AppStrings.Format(AppStrings.ProfileChangeDowngrade, "2.0.0"),
                AppStrings.ProfileChangeInstall
            ],
            viewModel.ChangeRows.Select(row => row.BadgeText));
        Assert.Equal("Cryostation Sample", viewModel.ChangeRows[1].Title);
        Assert.Equal(StatusTone.Warning, viewModel.ChangeRows[2].Tone);
        Assert.Equal(3, viewModel.PlanNotes.Count);
        Assert.Contains("1.4 MB", viewModel.PlanNotes[1], StringComparison.Ordinal);
        Assert.Contains("old-mod 1.0.0", viewModel.PlanNotes[2], StringComparison.Ordinal);
        Assert.False(gate.IsGameOperationRunning);
        Assert.True(viewModel.CanConfirmSwitch);
        Assert.Equal(GameId, switcher.Planned[0].GameId);
        Assert.Equal(RootPath, switcher.Planned[0].GameRootPath);

        viewModel.ConfirmSwitchCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => viewModel.ProgressText == AppStrings.ProfileProgressDownloading);

        Assert.True(viewModel.IsRunning);
        Assert.True(gate.IsSwitchRunning);
        Assert.True(gate.BlocksGameActions);
        Assert.True(gate.IsGameOperationRunning);
        Assert.Equal(AppStrings.ProfileSwitchBlocksActions, gate.BlockedReason);
        Assert.True(gate.BlocksLaunch(GameId));
        Assert.False(gate.BlocksLaunch("skul"));
        Assert.Equal(AppStrings.ProfileCancel, viewModel.StopText);
        Assert.True(viewModel.CanStop);
        Assert.False(viewModel.IsProgressIndeterminate);
        Assert.Equal((1d, 4d), (viewModel.ProgressValue, viewModel.ProgressMaximum));
        Assert.False(viewModel.CanEdit);
        Assert.True(switcher.Switched[0].Token.CanBeCanceled);

        viewModel.CancelSwitchCommand.Execute(null);
        Assert.True(switcher.Switched[0].Token.IsCancellationRequested);
        switcher.Hold.SetResult();
        await HeadlessInput.WaitUntilAsync(() => !viewModel.IsRunning);

        Assert.False(gate.IsSwitchRunning);
        Assert.False(gate.IsGameOperationRunning);
        Assert.Equal(StatusTone.Success, viewModel.ResultTone);
        Assert.Equal(AppStrings.Format(AppStrings.ProfileResultSwitchedTitle, "Challenge run"), viewModel.ResultTitle);
    }

    [AvaloniaTheory]
    [InlineData(ProfileSwitchPhase.Changing)]
    [InlineData(ProfileSwitchPhase.Verifying)]
    public async Task FromTheTransactionOnTheSwitchIsOneChangeThatIsNotOfferedForCancelling(ProfileSwitchPhase phase)
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Run");
        var switcher = new ScriptedSwitchService { Hold = new TaskCompletionSource(), HeldProgress = new ProfileSwitchProgress(phase, 4) };
        var viewModel = Create(profiles, switcher);
        viewModel.Reload();
        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);

        viewModel.ConfirmSwitchCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => viewModel.IsRunning);

        // The transaction reports no steps (ADR 0013, phase 3): one change for all four, and the
        // token may no longer be honoured once its files are prepared (O8), so Cancel is hidden.
        Assert.Equal(
            phase == ProfileSwitchPhase.Changing
                ? AppStrings.Format(AppStrings.ProfileProgressChangingMany, 4)
                : AppStrings.ProfileProgressVerifying,
            viewModel.ProgressText);
        Assert.Equal(phase == ProfileSwitchPhase.Changing, viewModel.IsProgressIndeterminate);
        Assert.Equal(phase == ProfileSwitchPhase.Changing ? 2d : 3d, viewModel.ProgressValue);
        Assert.False(viewModel.CanStop);
        viewModel.CancelSwitchCommand.Execute(null);
        Assert.False(switcher.Switched[0].Token.IsCancellationRequested);

        switcher.Hold.SetResult();
        await HeadlessInput.WaitUntilAsync(() => viewModel.HasResult);
    }

    [AvaloniaFact]
    public void OneChangeIsNamedInTheSingular()
    {
        Assert.Equal(AppStrings.ProfileProgressChangingOne, AppStrings.Count(1, null, AppStrings.ProfileProgressChangingOne, AppStrings.ProfileProgressChangingMany));
        Assert.DoesNotContain("{0}", AppStrings.ProfileProgressChangingOne, StringComparison.Ordinal);
        Assert.Contains("{0}", AppStrings.ProfileProgressChangingMany, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task ASwitchBlockedByFilesNamesThemAndCannotBeConfirmed()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Empty");
        var switcher = new ScriptedSwitchService { Plan = ScriptedSwitchService.BlockedPlan };
        var viewModel = Create(profiles, switcher);
        viewModel.Reload();

        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);

        Assert.True(viewModel.ShowPlanBlocked);
        Assert.False(viewModel.ShowConfirmation);
        Assert.False(viewModel.CanConfirmSwitch);
        Assert.Equal(AppStrings.Format(AppStrings.ProfileBlockedByFiles, "Cryostation Sample"), viewModel.PlanMessage);
        // One row per mod; its files are separate elements, never lines of one text (q92).
        var blocked = Assert.Single(viewModel.BlockedLines);
        Assert.Equal("Cryostation Sample:", blocked.Title);
        Assert.Equal(["\u2066SampleMod/readme.txt\u2069", "\u2066SampleMod/Sample.dll\u2069"], blocked.Files);
        Assert.Null(blocked.More);
        viewModel.ConfirmSwitchCommand.Execute(null);
        Assert.Empty(switcher.Switched);
        viewModel.CancelSwitchCommand.Execute(null);
        Assert.False(viewModel.ShowPlanBlocked);
    }

    [AvaloniaFact]
    public void ASwitchCannotStartWhileAnotherOperationRunsOrTheGameRuns()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Run");
        var gate = new GameChangeGate();
        var running = false;
        var viewModel = Create(profiles, new ScriptedSwitchService(), gate, () => running);
        viewModel.Reload();
        Assert.True(viewModel.CanStartSwitch);

        using (gate.BeginGameOperation(GameId))
        {
            Assert.False(viewModel.CanStartSwitch);
            Assert.Equal(AppStrings.ProfileSwitchBlockedByOperation, viewModel.SwitchHelp);
        }

        using (gate.BeginRepair())
        {
            Assert.False(viewModel.CanStartSwitch);
            Assert.Equal(AppStrings.RepairBlocksActions, viewModel.SwitchHelp);
            Assert.False(viewModel.CanEdit);
        }

        gate.SetRemoveAllRunning(true);
        Assert.Equal(AppStrings.RemoveAllBlocksActions, viewModel.SwitchHelp);
        gate.SetRemoveAllRunning(false);

        running = true;
        Assert.False(viewModel.CanStartSwitch);
        Assert.Equal(AppStrings.ProfileSwitchGameRunning, viewModel.SwitchHelp);
    }

    [AvaloniaFact]
    public async Task AConfirmationIsWithdrawnWhenTheGateClosesOrTheRecordsChange()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Run");
        var gate = new GameChangeGate();
        var viewModel = Create(profiles, new ScriptedSwitchService(), gate);
        viewModel.Reload();

        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);
        Assert.True(viewModel.ShowConfirmation);
        gate.SetRemoveAllRunning(true);
        Assert.False(viewModel.ShowConfirmation);
        gate.SetRemoveAllRunning(false);

        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);
        Assert.True(viewModel.ShowConfirmation);
        viewModel.OnInstalledStateChanged();
        Assert.False(viewModel.ShowConfirmation);
    }

    [AvaloniaFact]
    public async Task OtherOperationsCannotStartDuringASwitch()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Run");
        var switcher = new ScriptedSwitchService { Hold = new TaskCompletionSource() };
        var gate = new GameChangeGate();
        var viewModel = Create(profiles, switcher, gate);
        var repair = new ScriptedRepairService();
        var integrity = new ModIntegrityViewModel(
            GameId, "Inscryption", () => RootPath, new ScriptedVerificationService(), repair, () => true, () => "records", gate, NullLogger.Instance);
        viewModel.Reload();
        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);
        viewModel.ConfirmSwitchCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => viewModel.IsRunning && gate.IsSwitchRunning);

        Assert.False(integrity.CanVerify);
        Assert.Equal(AppStrings.ProfileSwitchBlocksActions, integrity.VerifyHelp);
        Assert.Equal(AppStrings.ProfileSwitchBlocksActions, gate.CurrentBlockedReason);

        switcher.Hold.SetResult();
        await HeadlessInput.WaitUntilAsync(() => !viewModel.IsRunning);
        Assert.True(integrity.CanVerify);
        Assert.Null(gate.CurrentBlockedReason);
    }

    /// <summary>A switch outcome, its transaction's outcome (null: no transaction result), the tone and the title.</summary>
    public static TheoryData<ProfileSwitchOutcome, InstallationOutcome?, StatusTone, string> Outcomes() => new()
    {
        { ProfileSwitchOutcome.Switched, InstallationOutcome.Succeeded, StatusTone.Success, AppStrings.Format(AppStrings.ProfileResultSwitchedTitle, "Run") },
        { ProfileSwitchOutcome.SwitchedUnconfirmed, InstallationOutcome.Succeeded, StatusTone.Success, AppStrings.Format(AppStrings.ProfileResultSwitchedTitle, "Run") },
        { ProfileSwitchOutcome.SwitchedWithFindings, InstallationOutcome.Succeeded, StatusTone.Warning, AppStrings.Format(AppStrings.ProfileResultFindingsTitle, "Run") },
        { ProfileSwitchOutcome.PlanChanged, InstallationOutcome.Succeeded, StatusTone.Warning, AppStrings.Format(AppStrings.ProfileResultChangedAfterTitle, "Run") },
        { ProfileSwitchOutcome.PlanChanged, InstallationOutcome.PlanChanged, StatusTone.Warning, AppStrings.ProfileResultNotStartedTitle },
        { ProfileSwitchOutcome.PlanChanged, null, StatusTone.Warning, AppStrings.ProfileResultNotStartedTitle },
        { ProfileSwitchOutcome.Cancelled, InstallationOutcome.Cancelled, StatusTone.Neutral, AppStrings.ProfileResultCancelledTitle },
        { ProfileSwitchOutcome.Cancelled, null, StatusTone.Neutral, AppStrings.ProfileResultCancelledTitle },
        { ProfileSwitchOutcome.PackagesUnavailable, null, StatusTone.Warning, AppStrings.ProfileResultNotStartedTitle },
        { ProfileSwitchOutcome.RecordUnavailable, null, StatusTone.Danger, AppStrings.ProfileResultNotStartedTitle },
        { ProfileSwitchOutcome.BusyElsewhere, null, StatusTone.Warning, AppStrings.ProfileResultNotStartedTitle },
        { ProfileSwitchOutcome.SwitchFailed, InstallationOutcome.RolledBack, StatusTone.Warning, AppStrings.ProfileResultNotAppliedTitle },
        { ProfileSwitchOutcome.SwitchFailed, InstallationOutcome.Rejected, StatusTone.Warning, AppStrings.ProfileResultNotAppliedTitle },
        { ProfileSwitchOutcome.SwitchFailed, InstallationOutcome.Conflict, StatusTone.Warning, AppStrings.ProfileResultNotAppliedTitle },
        { ProfileSwitchOutcome.SwitchFailed, InstallationOutcome.Busy, StatusTone.Warning, AppStrings.ProfileResultNotAppliedTitle },
        { ProfileSwitchOutcome.SwitchFailed, InstallationOutcome.Cancelled, StatusTone.Warning, AppStrings.ProfileResultNotAppliedTitle },
        { ProfileSwitchOutcome.SwitchFailed, InstallationOutcome.PlanChanged, StatusTone.Warning, AppStrings.ProfileResultNotAppliedTitle },
        { ProfileSwitchOutcome.SwitchFailed, InstallationOutcome.RecoveryRequired, StatusTone.Danger, AppStrings.ProfileResultNotAppliedTitle },
        { ProfileSwitchOutcome.SwitchFailed, null, StatusTone.Danger, AppStrings.ProfileResultNotFinishedTitle }
    };

    [AvaloniaTheory]
    [MemberData(nameof(Outcomes))]
    public async Task EveryOutcomeIsShownWithoutClaimingMoreThanHappened(
        ProfileSwitchOutcome outcome,
        InstallationOutcome? transaction,
        StatusTone tone,
        string title)
    {
        var after = new[] { ScriptedProfileService.Entry("cryostation-sample", "1.1.0"), ScriptedProfileService.Entry("inscryption-extras", "2.1.0") };
        var pointed = new List<string>();
        var viewModel = await SwitchedAsync(
            plan => transaction == InstallationOutcome.Succeeded
                ? ScriptedSwitchService.Committed(plan, outcome, after, outcome == ProfileSwitchOutcome.SwitchedWithFindings ? [Differs(plan)] : null)
                : ScriptedSwitchService.NotCommitted(plan, transaction is { } failed ? new InstallationResult(failed, "The transaction's message.") : null, outcome),
            pointed);

        Assert.Equal(tone, viewModel.ResultTone);
        Assert.Equal(title, viewModel.ResultTitle);
        if (outcome == ProfileSwitchOutcome.SwitchFailed && transaction is { } refused)
        {
            // The installer's own words first, then what that means for the switch. Rolled back and
            // refused are both "nothing changed"; only recovery required is Danger (the old
            // "== RecoveryRequired" tone check treated every other failure alike, ADR 0013, phase 3).
            var expected = refused switch
            {
                InstallationOutcome.RolledBack => AppStrings.Format(AppStrings.ProfileResultRolledBack, "The transaction's message."),
                InstallationOutcome.RecoveryRequired => AppStrings.Format(AppStrings.ProfileResultRecoveryRequired, "The transaction's message."),
                InstallationOutcome.PlanChanged => AppStrings.Format(AppStrings.ProfileResultRefused, AppStrings.InstallationPlanChanged),
                _ => AppStrings.Format(AppStrings.ProfileResultRefused, "The transaction's message.")
            };
            Assert.Equal(expected, viewModel.ResultMessage);
        }

        if (outcome == ProfileSwitchOutcome.PlanChanged && transaction == InstallationOutcome.Succeeded)
        {
            // Committed, then changed by others: the summary is computed from the records afterwards.
            Assert.Contains("Done: old-mod", viewModel.ResultMessage, StringComparison.Ordinal);
            Assert.Contains("Not done:", viewModel.ResultMessage, StringComparison.Ordinal);
        }

        // The recovery banner is pointed to only when the transaction may still be open.
        var pointsToRecovery = outcome == ProfileSwitchOutcome.SwitchFailed && transaction is null or InstallationOutcome.RecoveryRequired;
        Assert.Equal(pointsToRecovery ? new[] { "recovery" } : Array.Empty<string>(), pointed);
    }

    [AvaloniaFact]
    public async Task ARefusedTransactionNamesTheFilesInTheWayAndAnUnexpectedFailureIsDanger()
    {
        var viewModel = await SwitchedAsync(plan => ScriptedSwitchService.NotCommitted(
            plan,
            new InstallationResult(
                InstallationOutcome.Conflict,
                "A file is in the way.",
                InstallationTransactionKind.Batch,
                [new InstallationConflict("SampleMod/readme.txt", InstallationConflictKind.ModifiedOwnedFile, null, "cryostation-sample")])));

        Assert.Equal(StatusTone.Warning, viewModel.ResultTone);
        Assert.Equal(AppStrings.ProfileResultNotAppliedTitle, viewModel.ResultTitle);
        Assert.StartsWith("A file is in the way.", viewModel.ResultMessage, StringComparison.Ordinal);
        Assert.Contains("SampleMod/readme.txt", viewModel.ResultMessage, StringComparison.Ordinal);
        Assert.Contains(AppStrings.Format(AppStrings.ProfileResultRefused, string.Empty).Trim(), viewModel.ResultMessage, StringComparison.Ordinal);

        var pointed = new List<string>();
        var failing = await SwitchedAsync(_ => throw new IOException("C:\\Users\\someone"), pointed);
        Assert.Equal(StatusTone.Danger, failing.ResultTone);
        Assert.Equal(AppStrings.ProfileResultNotFinishedTitle, failing.ResultTitle);
        Assert.DoesNotContain("someone", failing.ResultMessage, StringComparison.Ordinal);
        Assert.Equal(["recovery"], pointed);
    }

    [AvaloniaFact]
    public async Task AFailingRecoveryListenerDoesNotHideTheResult()
    {
        var log = new LogCapture();
        var profiles = new ScriptedProfileService();
        profiles.Add("Run");
        var viewModel = Create(
            profiles,
            new ScriptedSwitchService
            {
                Result = plan => ScriptedSwitchService.NotCommitted(plan, new InstallationResult(InstallationOutcome.RecoveryRequired, "Recover first."))
            },
            logger: log);
        viewModel.RecoveryPointedTo += (_, _) => throw new InvalidOperationException("listener");
        viewModel.Reload();
        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);

        viewModel.ConfirmSwitchCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => viewModel.HasResult);

        Assert.Equal(StatusTone.Danger, viewModel.ResultTone);
        Assert.False(viewModel.IsRunning);
        Assert.Contains(log.Entries, entry => entry.Contains(typeof(InvalidOperationException).FullName!, StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public async Task AnUnfinishedSwitchOffersFinishUndoAndKeep()
    {
        var before = new[] { ScriptedProfileService.Entry("cryostation-sample", "1.0.0"), ScriptedProfileService.Entry("old-mod", "1.0.0") };
        var target = new[] { ScriptedProfileService.Entry("cryostation-sample", "1.0.0"), ScriptedProfileService.Entry("new-mod", "0.3.0") };
        var profiles = new ScriptedProfileService
        {
            Current = [ScriptedProfileService.Entry("cryostation-sample", "1.0.0")],
            Interrupted = true,
            OpenSwitch = new ProfileSwitchRecord(
                "00000000-0000-4000-8000-000000000777", GameId, "00000000-0000-4000-8000-000000000001", "Challenge run",
                ProfileSwitchState.Running, 2, 1, "Succeeded", before, target, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)
        };
        var switcher = new ScriptedSwitchService();
        var viewModel = Create(profiles, switcher);
        viewModel.Reload();

        Assert.True(viewModel.HasOpenSwitch);
        Assert.Equal(AppStrings.Format(AppStrings.ProfileOpenInterruptedTitle, "Challenge run"), viewModel.OpenSwitchTitle);
        Assert.Equal(AppStrings.Format(AppStrings.ProfileProgressSummary, 1, 2, "old-mod", "new-mod"), viewModel.OpenSwitchMessage);
        Assert.True(viewModel.ShowFinishAndUndo);
        Assert.False(viewModel.ShowDismiss);
        Assert.True(viewModel.CanFinish);
        Assert.True(viewModel.CanUndo);
        Assert.True(viewModel.CanKeep);

        viewModel.FinishCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => viewModel.ShowConfirmation);
        Assert.Equal((ProfileSwitchOrigin.Finish, target), (switcher.Planned[^1].Origin, switcher.Planned[^1].Target));
        viewModel.CancelSwitchCommand.Execute(null);

        viewModel.UndoCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => viewModel.ShowConfirmation);
        Assert.Equal((ProfileSwitchOrigin.Undo, before), (switcher.Planned[^1].Origin, switcher.Planned[^1].Target));
        Assert.Null(switcher.Planned[^1].ProfileId);
        viewModel.CancelSwitchCommand.Execute(null);

        viewModel.KeepCommand.Execute(null);
        Assert.Contains("keep", profiles.Calls);
        Assert.False(viewModel.HasOpenSwitch);
    }

    [AvaloniaFact]
    public async Task AnInterruptedOneTransactionSwitchOffersOnlyDismissBecauseItIsNeverHalfDone()
    {
        var before = new[] { ScriptedProfileService.Entry("cryostation-sample", "1.0.0"), ScriptedProfileService.Entry("old-mod", "1.0.0") };
        var target = new[] { ScriptedProfileService.Entry("cryostation-sample", "1.0.0"), ScriptedProfileService.Entry("new-mod", "0.3.0") };
        var profiles = new ScriptedProfileService
        {
            Current = before,
            Interrupted = true,
            OpenSwitch = new ProfileSwitchRecord(
                "00000000-0000-4000-8000-000000000778", GameId, "00000000-0000-4000-8000-000000000001", "Challenge run",
                ProfileSwitchState.Running, 2, 0, null, before, target, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
                IsOneTransaction: true)
        };
        var switcher = new ScriptedSwitchService();
        var viewModel = Create(profiles, switcher);
        viewModel.Reload();

        Assert.True(viewModel.HasOpenSwitch);
        Assert.Equal(AppStrings.Format(AppStrings.ProfileOpenInterruptedTitle, "Challenge run"), viewModel.OpenSwitchTitle);
        // O6 (A): the records say what is installed now; the installer finishes or undoes the transaction.
        Assert.Equal(
            AppStrings.Format(AppStrings.ProfileOpenOneTransactionMessage, AppStrings.Format(AppStrings.ProfileProgressSummary, 0, 2, AppStrings.ProfileNone, "new-mod, old-mod")),
            viewModel.OpenSwitchMessage);
        Assert.False(viewModel.ShowFinishAndUndo);
        Assert.True(viewModel.ShowDismiss);
        Assert.False(viewModel.CanFinish);
        Assert.False(viewModel.CanUndo);
        Assert.True(viewModel.CanKeep);
        Assert.Equal(AppStrings.ProfileDismissHelp, viewModel.DismissHelp);

        // Finish and Undo are not offered, and their commands do nothing for such a record.
        viewModel.FinishCommand.Execute(null);
        viewModel.UndoCommand.Execute(null);
        await Task.Yield();
        Assert.Empty(switcher.Planned);

        viewModel.KeepCommand.Execute(null);
        Assert.Contains("keep", profiles.Calls);
        Assert.False(viewModel.HasOpenSwitch);
    }

    /// <summary>
    /// Owner decision D5: without a catalog, the note after an interrupted switch names its mods
    /// with the names the profiles file keeps, each with its ID (security review LOW-2: the file
    /// can be changed outside the launcher). A mod with no known name anywhere is shown by its ID.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheInterruptedSwitchNoteNamesItsModsWithTheKeptNamesWithoutACatalog(bool oneTransaction)
    {
        var before = new[] { ScriptedProfileService.Entry("cryostation-sample", "1.0.0"), ScriptedProfileService.Entry("old-mod", "1.0.0") };
        var target = new[] { ScriptedProfileService.Entry("cryostation-sample", "1.0.0"), ScriptedProfileService.Entry("new-mod", "0.3.0"), ScriptedProfileService.Entry("unnamed-mod", "1.0.0") };
        var profiles = new ScriptedProfileService
        {
            // The records say what is installed now: a step-by-step switch removed the old mod first.
            Current = oneTransaction ? before : [ScriptedProfileService.Entry("cryostation-sample", "1.0.0")],
            Interrupted = true,
            OpenSwitch = new ProfileSwitchRecord(
                "00000000-0000-4000-8000-000000000779", GameId, "00000000-0000-4000-8000-000000000001", "Challenge run",
                ProfileSwitchState.Running, 3, oneTransaction ? 0 : 1, oneTransaction ? null : "Succeeded", before, target,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, IsOneTransaction: oneTransaction)
        };
        profiles.ModNames["old-mod"] = "Old Mod";
        profiles.ModNames["new-mod"] = "New Mod";
        profiles.ModNames["cryostation-sample"] = "A kept older name";
        var viewModel = Create(profiles, new ScriptedSwitchService(), catalogTitles: false);
        viewModel.Reload();

        Assert.True(viewModel.HasOpenSwitch);
        var expected = oneTransaction
            ? AppStrings.Format(
                AppStrings.ProfileOpenOneTransactionMessage,
                AppStrings.Format(AppStrings.ProfileProgressSummary, 0, 3, AppStrings.ProfileNone, "New Mod (new-mod), Old Mod (old-mod), unnamed-mod"))
            : AppStrings.Format(AppStrings.ProfileProgressSummary, 1, 3, "Old Mod (old-mod)", "New Mod (new-mod), unnamed-mod");
        Assert.Equal(expected, viewModel.OpenSwitchMessage);
    }

    /// <summary>
    /// Owner decision D5: the switch plan's rows use the kept names, with the ID, when the signed
    /// catalog gives none; the signed catalog's name alone when it gives one (it wins over a kept
    /// name); and the IDs when no name is known anywhere.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSwitchPlanNamesItsModsWithTheKeptNamesWithoutACatalog(bool catalogTitles)
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Challenge run", ScriptedProfileService.Entry("new-mod", "0.3.0"));
        profiles.ModNames["old-mod"] = "Old Mod";
        profiles.ModNames["new-mod"] = "New Mod";
        profiles.ModNames["cryostation-sample"] = "A kept older name";
        var viewModel = Create(profiles, new ScriptedSwitchService(), catalogTitles: catalogTitles);
        viewModel.Reload();

        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);

        Assert.True(viewModel.ShowConfirmation);
        Assert.Equal(
            ["Old Mod (old-mod)", catalogTitles ? "Cryostation Sample" : "A kept older name (cryostation-sample)", "inscryption-extras", "New Mod (new-mod)"],
            viewModel.ChangeRows.Select(row => row.Title));
    }

    /// <summary>
    /// Security review LOW-2: a kept name is not verified (the profiles file can be changed outside
    /// the launcher), so a tampered row that gives mod B the name of mod A is shown with B's ID,
    /// in the change rows and in what an undo could not put back, for a switch that only removes
    /// and so never loads a catalog: whether mod A is part of the same plan (then both names are
    /// also equal) or not.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARemovalOnlyPlanShowsATamperedKeptNameWithItsId(bool modAInstalled)
    {
        var profiles = new ScriptedProfileService();
        var kept = ScriptedProfileService.Entry("mod-a", "1.0.0");
        profiles.Add("Only A", modAInstalled ? [kept] : []);
        profiles.ModNames["mod-a"] = "Mod A";
        // Changed outside the launcher: mod B now carries mod A's name.
        profiles.ModNames["mod-b"] = "Mod A";
        var removed = ScriptedProfileService.Entry("mod-b", "1.0.0");
        var switcher = new ScriptedSwitchService
        {
            Plan = request => new ProfileSwitchPlan(
                request,
                ProfileSwitchAvailability.Available,
                modAInstalled ? [kept, removed] : [removed],
                [new ProfileChange(ProfileChangeKind.Remove, "mod-b", removed, null)],
                modAInstalled ? 1 : 0,
                [],
                [],
                [],
                [removed])
        };
        var viewModel = Create(profiles, switcher, catalogTitles: false);
        viewModel.Reload();

        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);

        Assert.True(viewModel.ShowConfirmation);
        Assert.Equal(["Mod A (mod-b)"], viewModel.ChangeRows.Select(row => row.Title));
        Assert.Contains(
            AppStrings.Format(AppStrings.ProfileNotRestorable, AppStrings.Format(AppStrings.ProfileEntryName, "Mod A (mod-b)", "1.0.0")),
            viewModel.PlanNotes);
    }

    /// <summary>
    /// Security review LOW-2: only a catalog that grants install authority (signed) names mods on
    /// the profiles page. A loaded catalog that is unsigned or a development fixture never replaces
    /// a kept name; a signed one does.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(CatalogTrust.Unsigned)]
    [InlineData(CatalogTrust.DevelopmentFixture)]
    [InlineData(CatalogTrust.Signed)]
    public async Task OnlyASignedLoadedCatalogNamesTheModsOfASwitch(CatalogTrust trust)
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Challenge run", ScriptedProfileService.Entry("new-mod", "0.3.0"));
        profiles.ModNames["cryostation-sample"] = "Kept Sample";
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(RootPath, RootPath + "-skul"),
            catalog: new LoadedCatalog(trust, ("cryostation-sample", "Catalog Sample")),
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: new HeldInstallationService(),
            loaderService: new ScriptedLoaderService(BepInExLoaderState.InstalledExternally),
            verification: new ScriptedVerificationService(),
            modRepair: new ScriptedRepairService(),
            profiles: profiles,
            profileSwitch: new ScriptedSwitchService());
        var section = viewModel.Games.Single(candidate => candidate.Id == GameId).Mods.Profiles;
        section.Reload();

        await section.RequestSwitchAsync(section.Rows[0]);

        Assert.True(section.ShowConfirmation);
        Assert.Contains(
            trust == CatalogTrust.Signed ? "Catalog Sample" : "Kept Sample (cryostation-sample)",
            section.ChangeRows.Select(row => row.Title));
        Assert.DoesNotContain(
            trust == CatalogTrust.Signed ? "Kept Sample (cryostation-sample)" : "Catalog Sample",
            section.ChangeRows.Select(row => row.Title));
    }

    /// <summary>
    /// Security review LOW-2: whether the signed catalog lists a mod is asked explicitly. A signed
    /// catalog whose name for a mod equals its ID still lists it, so a kept name never shows instead.
    /// </summary>
    [AvaloniaFact]
    public async Task ASignedCatalogNameEqualToTheIdIsNotReplacedByAKeptName()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Challenge run", ScriptedProfileService.Entry("new-mod", "0.3.0"));
        profiles.ModNames["inscryption-extras"] = "Spoofed Extras";
        var viewModel = Create(
            profiles,
            new ScriptedSwitchService(),
            signedTitles: id => id == "inscryption-extras" ? "inscryption-extras" : null);
        viewModel.Reload();

        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);

        Assert.Contains("inscryption-extras", viewModel.ChangeRows.Select(row => row.Title));
        Assert.DoesNotContain(viewModel.ChangeRows, row => row.Title.Contains("Spoofed", StringComparison.Ordinal));
    }

    /// <summary>
    /// Security review LOW-2: two different mods of one plan or note that would be shown with the
    /// same name (also when they differ only in case or by a compatibility form) are both shown with
    /// their IDs, whether the names come from the signed catalog or the profiles file.
    /// </summary>
    [AvaloniaFact]
    public async Task TwoModsWithTheSameNameAreBothShownWithTheirIds()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Challenge run", ScriptedProfileService.Entry("new-mod", "0.3.0"));
        profiles.ModNames["old-mod"] = "\uFF34win";
        profiles.ModNames["new-mod"] = "Unique";
        var viewModel = Create(
            profiles,
            new ScriptedSwitchService(),
            signedTitles: id => id switch
            {
                "cryostation-sample" or "inscryption-extras" => "Twin",
                "new-mod" => "New Mod",
                _ => null
            });
        viewModel.Reload();

        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);

        Assert.Equal(
            ["\uFF34win (old-mod)", "Twin (cryostation-sample)", "Twin (inscryption-extras)", "New Mod"],
            viewModel.ChangeRows.Select(row => row.Title));
    }

    /// <summary>
    /// Security review I-3: planning has a real cancellation. "Cancel" while the switch loads the
    /// signed catalog ends the planning: nothing is written or switched, the game's operation ends,
    /// the section is back to its list and Launch is available again.
    /// </summary>
    [AvaloniaFact]
    public async Task CancelWhileTheSwitchLoadsTheCatalogChangesNothingAndReleasesTheGame()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Challenge run", ScriptedProfileService.Entry("new-mod", "0.3.0"));
        var switcher = new ScriptedSwitchService { CatalogLoadHold = new TaskCompletionSource() };
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(RootPath, RootPath + "-skul"),
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: new HeldInstallationService(),
            loaderService: new ScriptedLoaderService(BepInExLoaderState.InstalledExternally),
            verification: new ScriptedVerificationService(),
            modRepair: new ScriptedRepairService(),
            profiles: profiles,
            profileSwitch: switcher);
        var window = new MainWindow(viewModel) { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
            viewModel.SelectedGame = game;
            Dispatcher.UIThread.RunJobs();
            RecoveryStates.Read(game);
            var section = game.Mods.Profiles;
            Assert.Null(game.Launch.LaunchBlockedReason!());

            HeadlessInput.Click(window, HeadlessInput.ByAutomationId<Button>(window, "ProfileSwitchButton"));
            await HeadlessInput.WaitUntilAsync(() => section.PlanningText == AppStrings.ProfileProgressLoadingCatalog);
            var cancel = HeadlessInput.ByAutomationId<Button>(window, "ProfilePlanningCancelButton");
            Assert.True(cancel.IsEffectivelyVisible);
            Assert.True(cancel.IsEffectivelyEnabled);
            Assert.True(section.CanCancelPlanning);
            Assert.NotNull(game.Launch.LaunchBlockedReason!());
            var callsBefore = profiles.Calls.ToList();

            HeadlessInput.Click(window, cancel);
            await HeadlessInput.WaitUntilAsync(() => !section.IsPlanning);
            Dispatcher.UIThread.RunJobs();

            Assert.False(section.IsBusy);
            Assert.False(section.ShowConfirmation);
            Assert.False(section.ShowPlanBlocked);
            Assert.False(section.HasResult);
            Assert.False(section.CanCancelPlanning);
            Assert.False(cancel.IsEffectivelyVisible);
            Assert.Empty(switcher.Switched);
            // Nothing was written: the profiles were at most read again.
            Assert.All(profiles.Calls.Skip(callsBefore.Count), call => Assert.Equal("load", call));
            // The game's operation ended: Launch and a new switch are available again.
            Assert.Null(game.Launch.LaunchBlockedReason!());
            Assert.True(section.Rows[0].CanSwitch);
        }
        finally
        {
            switcher.CatalogLoadHold.TrySetResult();
            window.Close();
        }
    }

    /// <summary>Security review I-3: the cancel reaches the planning's token and ends the gate's operation.</summary>
    [AvaloniaFact]
    public async Task CancelDuringPlanningEndsTheGamesOperation()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Run");
        var switcher = new ScriptedSwitchService { CatalogLoadHold = new TaskCompletionSource() };
        var gate = new GameChangeGate();
        var viewModel = Create(profiles, switcher, gate);
        viewModel.Reload();

        var planning = viewModel.RequestSwitchAsync(viewModel.Rows[0]);
        await HeadlessInput.WaitUntilAsync(() => viewModel.PlanningText == AppStrings.ProfileProgressLoadingCatalog);
        Assert.True(gate.IsGameOperationRunningFor(GameId));

        viewModel.CancelSwitchCommand.Execute(null);
        // Bounded, so a cancel that does not reach the planning fails instead of waiting forever.
        await planning.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(gate.IsGameOperationRunningFor(GameId));
        Assert.False(viewModel.IsPlanning);
        Assert.False(viewModel.HasResult);
        Assert.Equal(string.Empty, viewModel.PlanTitle);
        Assert.Empty(switcher.Switched);
        // Closing the hold afterwards changes nothing: the cancelled planning shows no plan.
        switcher.CatalogLoadHold.SetResult();
        Dispatcher.UIThread.RunJobs();
        Assert.False(viewModel.ShowConfirmation);
    }

    [AvaloniaFact]
    public void ASwitchInAnotherWindowIsShownAndBlocksEveryProfileAction()
    {
        var profiles = new ScriptedProfileService { Elsewhere = true };
        profiles.Add("Run");
        var viewModel = Create(profiles, new ScriptedSwitchService());
        viewModel.Reload();

        Assert.True(viewModel.HasOpenSwitch);
        Assert.Equal(AppStrings.ProfileOpenElsewhereTitle, viewModel.OpenSwitchTitle);
        Assert.False(viewModel.ShowOpenSwitchActions);
        Assert.False(viewModel.CanEdit);
        Assert.False(viewModel.CanStartSwitch);
        Assert.Equal(AppStrings.ProfileSwitchRunningElsewhere, viewModel.SwitchHelp);
        Assert.Equal(StatusTone.Info, viewModel.OpenSwitchTone);
    }

    [AvaloniaFact]
    public void TheGateSeesASwitchOfAnotherWindowThroughItsProbe()
    {
        var gate = new GameChangeGate { OtherWindowProbeInterval = TimeSpan.Zero, ProbedGameIds = [GameId, "skul"] };
        var elsewhere = false;
        gate.OtherWindowSwitchProbe = gameId => elsewhere && gameId == GameId;
        Assert.False(gate.BlocksGameActionsFor(GameId));

        elsewhere = true;
        Assert.True(gate.BlocksGameActionsFor(GameId));
        Assert.Equal(AppStrings.ProfileSwitchRunningElsewhere, gate.BlockedReasonFor(GameId));
        Assert.False(gate.BlocksGameActionsFor("skul"));
        Assert.Null(gate.CurrentBlockedReasonFor("skul"));
        Assert.False(gate.BlocksGameActions);
        Assert.True(gate.IsAnySwitchRunningElsewhere);
        Assert.False(gate.BlocksLaunch(GameId));

        // A probe that cannot answer blocks its game (fail closed), never the others' state by itself.
        gate.OtherWindowSwitchProbe = gameId => gameId == GameId ? throw new IOException("probe") : false;
        Assert.True(gate.BlocksGameActionsFor(GameId));
        Assert.False(gate.BlocksGameActionsFor("skul"));
    }

    [AvaloniaTheory]
    [InlineData(ProfileStoreState.Unreadable, true)]
    [InlineData(ProfileStoreState.NewerVersion, false)]
    public void AnUnusableProfilesFileIsDangerAndOnlyAnUnreadableOneCanStartEmpty(ProfileStoreState state, bool canReset)
    {
        var profiles = new ScriptedProfileService { State = state };
        var viewModel = Create(profiles, new ScriptedSwitchService());
        viewModel.Reload();

        Assert.True(viewModel.HasStoreProblem);
        Assert.Equal(StatusTone.Danger, viewModel.StoreProblemTone);
        Assert.False(viewModel.CanRequestCreate);
        Assert.Equal(canReset, viewModel.CanReset);
        if (canReset)
        {
            viewModel.RequestResetCommand.Execute(null);
            Assert.True(viewModel.IsConfirmingReset);
            viewModel.ConfirmResetCommand.Execute(null);
            Assert.Contains("reset", profiles.Calls);
            Assert.False(viewModel.HasStoreProblem);
        }
    }

    [AvaloniaFact]
    public async Task ProfileNamesNeverReachTheLog()
    {
        var log = new LogCapture();
        var profiles = new ScriptedProfileService();
        var viewModel = Create(profiles, new ScriptedSwitchService(), logger: log);
        viewModel.Reload();
        viewModel.RequestCreateCommand.Execute(null);
        viewModel.NewName = SecretName;
        viewModel.SaveCreateCommand.Execute(null);
        profiles.NextWrite = new ProfileWriteResult(ProfileWriteOutcome.Conflict);
        viewModel.Rows[0].SaveCurrentCommand.Execute(null);
        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);
        viewModel.ConfirmSwitchCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => viewModel.HasResult);

        Assert.NotEmpty(log.Entries);
        Assert.All(log.Entries, entry => Assert.DoesNotContain(SecretName, entry, StringComparison.Ordinal));
        Assert.All(log.Entries, entry => Assert.DoesNotContain(RootPath, entry, StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public async Task OnTheOverviewASwitchIsConfirmedByClicksAndLaunchWaitsForIt()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Challenge run", ScriptedProfileService.Entry("new-mod", "0.3.0"));
        var switcher = new ScriptedSwitchService { Hold = new TaskCompletionSource() };
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(RootPath, RootPath + "-skul"),
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: new HeldInstallationService(),
            loaderService: new ScriptedLoaderService(BepInExLoaderState.InstalledExternally),
            verification: new ScriptedVerificationService(),
            modRepair: new ScriptedRepairService(),
            profiles: profiles,
            profileSwitch: switcher);
        var window = new MainWindow(viewModel) { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
            var skul = viewModel.Games.Single(candidate => candidate.Id == "skul");
            viewModel.SelectedGame = game;
            Dispatcher.UIThread.RunJobs();
            RecoveryStates.Read(skul);
            var view = Assert.Single(window.GetVisualDescendants().OfType<GameOverviewView>());
            Assert.True(view.FindControl<StackPanel>("ProfilesSection")!.IsEffectivelyVisible);
            Assert.False(view.FindControl<TextBlock>("SingleProfileNote")!.IsEffectivelyVisible);

            HeadlessInput.Click(window, HeadlessInput.ByAutomationId<Button>(window, "ProfileSwitchButton"));
            await HeadlessInput.WaitUntilAsync(() => game.Mods.Profiles.ShowConfirmation);
            Assert.True(HeadlessInput.ByAutomationId<StackPanel>(window, "ProfileSwitchConfirmation").IsEffectivelyVisible);

            HeadlessInput.Click(window, HeadlessInput.ByAutomationId<Button>(window, "ProfileSwitchConfirmButton"));
            await HeadlessInput.WaitUntilAsync(() => game.Mods.Profiles.IsRunning);

            // View-model state only: the game being switched cannot be launched, the other one is unaffected.
            Assert.Equal(AppStrings.ProfileSwitchLaunchBlocked, game.Launch.LaunchBlockedReason!());
            Assert.Null(skul.Launch.LaunchBlockedReason!());
            // The one transaction runs: its bar shows activity, and Cancel is not offered (O8).
            Assert.False(HeadlessInput.ByAutomationId<Button>(window, "ProfileStopButton").IsEffectivelyVisible);
            Assert.True(HeadlessInput.ByAutomationId<ProgressBar>(window, "ProfileProgressBar").IsIndeterminate);

            switcher.Hold!.SetResult();
            await HeadlessInput.WaitUntilAsync(() => game.Mods.Profiles.HasResult);
            Assert.Null(game.Launch.LaunchBlockedReason!());
            Assert.True(HeadlessInput.ByAutomationId<Control>(window, "ProfileSwitchResult").IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task AResultWhoseRecordsCannotBeReadIsNotShownAsDone()
    {
        var viewModel = await SwitchedAsync(plan => ScriptedSwitchService.Committed(plan, ProfileSwitchOutcome.PlanChanged, recordsReadable: false));

        Assert.Equal(AppStrings.Format(AppStrings.ProfileResultChangedAfterTitle, "Run"), viewModel.ResultTitle);
        Assert.Contains(AppStrings.InstallationRecordsUnavailable, viewModel.ResultMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("Done:", viewModel.ResultMessage, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task AModAddedByOthersAfterTheCommitIsNamed()
    {
        var viewModel = await SwitchedAsync(plan => ScriptedSwitchService.Committed(
            plan,
            ProfileSwitchOutcome.PlanChanged,
            [.. plan.Request.Target, ScriptedProfileService.Entry("late-mod", "1.0.0"), ScriptedProfileService.Entry("inscryption-extras", "2.1.0")]));

        Assert.Equal(AppStrings.Format(AppStrings.ProfileResultChangedAfterTitle, "Run"), viewModel.ResultTitle);
        // Only a mod that was neither installed before nor part of the target is "also installed".
        Assert.EndsWith(" " + AppStrings.Format(AppStrings.ProfileResultAlsoInstalled, "late-mod"), viewModel.ResultMessage, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void ASwitchInAnotherWindowBlocksOnlyItsGameIncludingLaunch()
    {
        var profiles = new ScriptedProfileService();
        profiles.ElsewhereGames.Add(GameId);
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(RootPath, RootPath + "-skul"),
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: new HeldInstallationService(),
            loaderService: new ScriptedLoaderService(BepInExLoaderState.InstalledExternally),
            verification: new ScriptedVerificationService(),
            modRepair: new ScriptedRepairService(),
            modRemoval: new FakeModRemovalService(),
            profiles: profiles,
            profileSwitch: new ScriptedSwitchService());
        var switched = viewModel.Games.Single(game => game.Id == GameId);
        var other = viewModel.Games.Single(game => game.Id == "skul");
        RecoveryStates.Read(switched, other);

        Assert.All(switched.Mods.InstalledMods, row => Assert.False(row.CanUninstall));
        Assert.All(other.Mods.InstalledMods, row => Assert.True(row.CanUninstall));
        Assert.False(switched.Mods.Integrity.CanVerify);
        Assert.Equal(AppStrings.ProfileSwitchRunningElsewhere, switched.Mods.Integrity.VerifyHelp);
        Assert.True(other.Mods.Integrity.CanVerify);
        Assert.False(switched.CanChangeRegistration);
        Assert.True(other.CanChangeRegistration);
        Assert.Equal(AppStrings.ProfileSwitchLaunchBlockedElsewhere, switched.Launch.LaunchBlockedReason!());
        Assert.Null(other.Launch.LaunchBlockedReason!());

        // "Remove all mods" touches every game, so it waits for any switch in another window.
        viewModel.SelectedPage = viewModel.Pages[3];
        var screen = Assert.IsType<InstalledModsScreenViewModel>(viewModel.CurrentScreen);
        Assert.False(screen.RemoveAll.CanRequest);
        Assert.Equal(AppStrings.ProfileSwitchRunningElsewhere, screen.RemoveAll.RequestHelp);
    }

    [AvaloniaFact]
    public void ALaunchThatIsStillStartingKeepsASwitchFromStarting()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Run");
        var launcher = new NeverStartingLauncher();
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(RootPath, RootPath + "-skul", executableDetected: true),
            launcher: launcher,
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: new HeldInstallationService(),
            loaderService: new ScriptedLoaderService(BepInExLoaderState.InstalledExternally),
            verification: new ScriptedVerificationService(),
            modRepair: new ScriptedRepairService(),
            profiles: profiles,
            profileSwitch: new ScriptedSwitchService());
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        viewModel.SelectedGame = game;
        Dispatcher.UIThread.RunJobs();
        Assert.True(game.Mods.Profiles.CanStartSwitch, game.Launch.LaunchToolTip + " / " + game.Mods.Profiles.SwitchHelp);

        Assert.True(game.Launch.CanLaunch, game.Launch.LaunchToolTip);
        game.Launch.LaunchCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.True(game.Launch.IsStarting);
        Assert.Equal(1, launcher.Launches);
        Assert.False(game.Mods.Profiles.CanStartSwitch);
        Assert.Equal(AppStrings.ProfileSwitchGameRunning, game.Mods.Profiles.SwitchHelp);
    }

    [AvaloniaFact]
    public void KeepIsRefusedWhileASwitchHoldsTheLockAndTheRecordStays()
    {
        var profiles = new ScriptedProfileService
        {
            KeepRefused = true,
            OpenSwitch = new ProfileSwitchRecord(
                "00000000-0000-4000-8000-000000000777", GameId, null, "Run", ProfileSwitchState.Failed, 2, 1, "Conflict",
                [], [], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)
        };
        var viewModel = Create(profiles, new ScriptedSwitchService());
        viewModel.Reload();

        viewModel.KeepCommand.Execute(null);

        Assert.Equal(AppStrings.ProfileKeepRefused, viewModel.EditResultMessage);
        Assert.True(viewModel.HasOpenSwitch);
    }

    [AvaloniaTheory]
    [InlineData(ProfileStoreState.InUse, StatusTone.Warning)]
    [InlineData(ProfileStoreState.Refused, StatusTone.Danger)]
    public void AFileInUseOrARefusedLocationIsExplainedAndNeverReset(ProfileStoreState state, StatusTone tone)
    {
        var profiles = new ScriptedProfileService { State = state };
        var viewModel = Create(profiles, new ScriptedSwitchService());
        viewModel.Reload();

        Assert.True(viewModel.HasStoreProblem);
        Assert.Equal(tone, viewModel.StoreProblemTone);
        Assert.Equal(state == ProfileStoreState.InUse ? AppStrings.ProfilesInUseTitle : AppStrings.ProfilesRefusedTitle, viewModel.StoreProblemTitle);
        Assert.False(viewModel.CanReset);
        viewModel.RequestResetCommand.Execute(null);
        Assert.False(viewModel.IsConfirmingReset);
    }

    /// <summary>A launch service whose launch never finishes, so the game stays "starting".</summary>
    private sealed class NeverStartingLauncher : IGameLaunchService
    {
        public event EventHandler<GameRunStatusChangedEventArgs>? StatusChanged
        {
            add { }
            remove { }
        }

        public int Launches { get; private set; }

        public bool IsLaunchSupported(string gameId) => true;

        public GameRunStatus GetStatus(string gameId) => GameRunStatus.Stopped;

        public Task<GameLaunchResult> LaunchAsync(string gameId, CancellationToken cancellationToken = default)
        {
            Launches++;
            return new TaskCompletionSource<GameLaunchResult>().Task;
        }

        public LaunchProfileLookup GetProfile(string gameId) => new(new GameLaunchProfile(gameId), GameLaunchError.None, false);

        public GameLaunchError SaveProfile(GameLaunchProfile profile) => GameLaunchError.None;

        public GameLaunchError ResetProfile(string gameId) => GameLaunchError.None;
    }

    /// <summary>
    /// Owner decision D4: while planning loads the signed catalog the switch needs, the caption
    /// says so; afterwards the plan is shown as usual and the caption is the checking one again.
    /// </summary>
    [AvaloniaFact]
    public async Task WhileTheSwitchLoadsTheSignedCatalogTheCaptionSaysSo()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Run");
        var switcher = new ScriptedSwitchService { CatalogLoadHold = new TaskCompletionSource() };
        var gate = new GameChangeGate();
        var viewModel = Create(profiles, switcher, gate);
        viewModel.Reload();

        var planning = viewModel.RequestSwitchAsync(viewModel.Rows[0]);
        await HeadlessInput.WaitUntilAsync(() => viewModel.PlanningText == AppStrings.ProfileProgressLoadingCatalog);
        Assert.True(viewModel.IsPlanning);
        Assert.Equal(AppStrings.ProfileProgressLoadingCatalog, viewModel.PlanningText);
        // The load is part of the planning: this game's other actions and Launch wait meanwhile.
        Assert.True(gate.IsGameOperationRunningFor(GameId));
        Assert.False(viewModel.Rows[0].CanSwitch);

        switcher.CatalogLoadHold.SetResult();
        await planning;
        Dispatcher.UIThread.RunJobs();

        Assert.True(viewModel.ShowConfirmation);
        Assert.False(viewModel.IsPlanning);
        Assert.Equal(AppStrings.ProfileProgressChecking, viewModel.PlanningText);
        Assert.False(gate.IsGameOperationRunningFor(GameId));
    }

    /// <summary>
    /// Owner decision D4: a switch whose own catalog load gave no signed catalog is not offered.
    /// The reason is the load's own failure (offline, signature, rollback) with how to load it
    /// again, or that only a signed catalog authorizes installation; Browse Mods is not asked for,
    /// "Switch now" never appears and nothing is switched.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("offline")]
    [InlineData("signature")]
    [InlineData("rollback")]
    [InlineData("unsigned")]
    [InlineData("not-configured")]
    public async Task ASwitchWhoseCatalogLoadFailedSaysWhyAndCannotBeConfirmed(string kind)
    {
        var snapshot = new CatalogSnapshot(1, 1, DateTimeOffset.UnixEpoch, [], []);
        var (load, expected) = kind switch
        {
            "offline" => (CatalogLoadResult.Failed(CatalogFailureKind.Network, CatalogTrust.Unsigned),
                AppStrings.Format(AppStrings.ProfileCatalogLoadFailed, AppStrings.CatalogFailedNetwork)),
            "signature" => (CatalogLoadResult.Failed(CatalogFailureKind.SignatureInvalid, CatalogTrust.Unsigned),
                AppStrings.Format(AppStrings.ProfileCatalogLoadFailed, AppStrings.CatalogFailedSignatureInvalid)),
            "rollback" => (CatalogLoadResult.CachedAfterFailure(snapshot, DateTimeOffset.UnixEpoch, CatalogFailureKind.Rollback, CatalogTrust.Unsigned),
                AppStrings.Format(AppStrings.ProfileCatalogLoadFailed, AppStrings.CatalogFailedRollback)),
            "unsigned" => (CatalogLoadResult.Loaded(snapshot, DateTimeOffset.UnixEpoch, CatalogTrust.DevelopmentFixture),
                AppStrings.ProfileSignedCatalogRequired),
            _ => (CatalogLoadResult.NotConfigured, AppStrings.ProfileSignedCatalogRequired)
        };
        var profiles = new ScriptedProfileService();
        profiles.Add("Run");
        var switcher = new ScriptedSwitchService { Plan = request => ScriptedSwitchService.CatalogRefusedPlan(request, load) };
        var viewModel = Create(profiles, switcher);
        viewModel.Reload();

        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);

        Assert.True(viewModel.ShowPlanBlocked);
        Assert.False(viewModel.ShowConfirmation);
        Assert.False(viewModel.CanConfirmSwitch);
        Assert.Equal(AppStrings.ProfilePlanBlockedTitle, viewModel.PlanTitle);
        Assert.Equal(expected, viewModel.PlanMessage);
        Assert.DoesNotContain("Browse Mods", viewModel.PlanMessage, StringComparison.Ordinal);
        viewModel.ConfirmSwitchCommand.Execute(null);
        Assert.Empty(switcher.Switched);
    }

    /// <summary>Requests and confirms a switch whose result the given function makes.</summary>
    private static async Task<GameProfilesViewModel> SwitchedAsync(Func<ProfileSwitchPlan, ProfileSwitchResult> result, List<string>? pointed = null)
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Run");
        var viewModel = Create(profiles, new ScriptedSwitchService { Result = result });
        viewModel.RecoveryPointedTo += (_, _) => pointed?.Add("recovery");
        viewModel.Reload();
        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);
        viewModel.ConfirmSwitchCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => viewModel.HasResult);
        return viewModel;
    }

    private static GameProfilesViewModel Create(
        ScriptedProfileService profiles,
        ScriptedSwitchService switcher,
        GameChangeGate? gate = null,
        Func<bool>? running = null,
        ILogger? logger = null,
        bool catalogTitles = true,
        Func<string, string?>? signedTitles = null) => new(
        GameId,
        "Inscryption",
        profiles,
        switcher,
        () => RootPath,
        () => true,
        () => "records",
        running ?? (() => false),
        // The signed session catalog's titles (it lists only the sample here); without one, none.
        signedTitles ?? (catalogTitles ? id => id == "cryostation-sample" ? "Cryostation Sample" : null : _ => null),
        gate,
        logger ?? NullLogger.Instance);

    /// <summary>A catalog this session has already loaded, with the given trust and mods.</summary>
    private sealed class LoadedCatalog(CatalogTrust trust, params (string Id, string Name)[] mods) : ICatalogService
    {
        private readonly CatalogLoadResult _result = CatalogLoadResult.Loaded(
            new CatalogSnapshot(
                1,
                1,
                DateTimeOffset.UnixEpoch,
                [],
                mods.Select(mod => new CatalogMod(mod.Id, mod.Name, "A test mod.", "Test", [GameId], null, [])).ToList()),
            DateTimeOffset.UnixEpoch,
            trust);

        public CatalogSourceInfo Source { get; } = new(CatalogSourceKind.Remote, "catalog.example.test");

        public CatalogLoadResult? LoadedResult => _result;

        public Task<CatalogLoadResult> LoadAsync(bool refresh, CancellationToken cancellationToken) => Task.FromResult(_result);
    }

    /// <summary>A finding of the final check for the first changed mod.</summary>
    private static BlockedProfileMod Differs(ProfileSwitchPlan plan) => new(
        "cryostation-sample",
        InstallationVerificationReport.WithoutComparison(VerificationStatus.Busy));
}
