using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Controls;
using Launcher.App.Library;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.Core;
using Launcher.Core.Installations;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// "An interrupted change is recorded" with "Recover now" (ADR 0013, owner decision O7). The
/// installation service is scripted; what the real read and recovery do to a game folder is
/// covered by the installer tests.
/// </summary>
public sealed class InstallationRecoveryTests
{
    private const string GameId = "inscryption";
    private static readonly string RootPath = Path.Combine(Path.GetTempPath(), "uml-test-game-recovery-never-created");

    [AvaloniaFact]
    public async Task ARecordedChangeShowsTheBannerAndASuccessfulRecoveryWithdrawsIt()
    {
        var installation = new RecoveringInstallationService();
        var gate = new GameChangeGate();
        var recovery = Create(installation, gate);
        var recordedChanges = 0;
        recovery.RecordedChanged += (_, _) => recordedChanges++;

        // Nothing is shown until the state has been read, but Launch waits for it (fail closed).
        Assert.False(recovery.IsVisible);
        Assert.False(recovery.IsUncertain);
        Assert.Equal(AppStrings.RecoveryLaunchChecking, recovery.LaunchBlockReason);

        await recovery.ReloadAsync();

        Assert.True(recovery.IsVisible);
        Assert.True(recovery.IsRecorded);
        Assert.Equal(AppStrings.RecoveryNoticeTitle, recovery.Title);
        Assert.Equal(AppStrings.Format(AppStrings.RecoveryNoticeMessage, "Inscryption"), recovery.Message);
        Assert.Equal(AppStrings.RecoveryLaunchBlocked, recovery.LaunchBlockReason);
        Assert.True(recovery.CanRecover);
        Assert.Equal(AppStrings.RecoverNowHelp, recovery.RecoverHelp);
        Assert.Equal(1, recordedChanges);

        recovery.RecoverCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => !recovery.IsRecovering && !recovery.IsRecorded);

        Assert.Equal([(GameId, RootPath)], installation.Recovered);
        // The result is shown in the banner; the state is read again rather than inferred.
        Assert.True(recovery.IsVisible);
        Assert.True(recovery.HasResult);
        Assert.Equal(StatusTone.Success, recovery.ResultTone);
        Assert.Equal(AppStrings.RecoveryDoneTitle, recovery.ResultTitle);
        Assert.Equal(AppStrings.RecoveryDoneMessage, recovery.ResultMessage);
        Assert.Null(recovery.LaunchBlockReason);
        Assert.False(recovery.CanRecover);
        Assert.True(installation.CheckCalls >= 2, "The state was not read again after the recovery.");
        Assert.False(gate.IsGameOperationRunning);

        // Opening the overview again withdraws the old result.
        await recovery.ReloadAsync(clearResult: true);
        Assert.False(recovery.IsVisible);
    }

    [AvaloniaFact]
    public async Task ARecoveryThatCannotFinishSafelyKeepsTheBannerAndLaunchBlocked()
    {
        var installation = new RecoveringInstallationService
        {
            RecoverResult = new InstallationResult(
                InstallationOutcome.RecoveryRequired, "An interrupted installation could not be finished safely.")
        };
        var recovery = Create(installation, new GameChangeGate());
        await recovery.ReloadAsync();

        recovery.RecoverCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => recovery.HasResult && !recovery.IsRecovering);
        Dispatcher.UIThread.RunJobs();

        Assert.True(recovery.IsRecorded);
        Assert.Equal(StatusTone.Danger, recovery.ResultTone);
        Assert.Equal(AppStrings.RecoveryFailedTitle, recovery.ResultTitle);
        Assert.Equal(AppStrings.RecoveryFailedMessage, recovery.ResultMessage);
        Assert.Equal(AppStrings.RecoveryLaunchBlocked, recovery.LaunchBlockReason);
        // It can be tried again once the cause is gone.
        Assert.True(recovery.CanRecover);
    }

    [AvaloniaTheory]
    [InlineData(InstallationOutcome.Busy)]
    [InlineData(InstallationOutcome.Rejected)]
    [InlineData(InstallationOutcome.Conflict)]
    [InlineData(InstallationOutcome.Cancelled)]
    [InlineData(InstallationOutcome.RolledBack)]
    [InlineData(InstallationOutcome.PlanChanged)]
    public async Task ARecoveryThatDidNotRunSaysSoInTheLaunchersOwnWords(InstallationOutcome outcome)
    {
        var installation = new RecoveringInstallationService
        {
            RecoverResult = new InstallationResult(outcome, "The operation's own message.")
        };
        var recovery = Create(installation, new GameChangeGate());
        await recovery.ReloadAsync();

        recovery.RecoverCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => recovery.HasResult && !recovery.IsRecovering);

        Assert.True(recovery.IsRecorded);
        Assert.Equal(StatusTone.Warning, recovery.ResultTone);
        Assert.Equal(AppStrings.RecoveryNotDoneTitle, recovery.ResultTitle);
        Assert.Equal(
            AppStrings.Format(
                AppStrings.RecoveryNotDoneMessage,
                outcome == InstallationOutcome.PlanChanged ? AppStrings.InstallationPlanChanged : "The operation's own message."),
            recovery.ResultMessage);
        Assert.DoesNotContain(nameof(InstallationOutcome.PlanChanged), recovery.ResultMessage, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task AnUnexpectedFailureIsShownWithoutItsDetailAndNeverLeavesTheGameBlocked()
    {
        var installation = new RecoveringInstallationService { RecoverFailure = new IOException("secret detail") };
        var gate = new GameChangeGate();
        var recovery = Create(installation, gate);
        await recovery.ReloadAsync();

        recovery.RecoverCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => recovery.HasResult && !recovery.IsRecovering);

        Assert.Equal(StatusTone.Danger, recovery.ResultTone);
        Assert.Equal(AppStrings.RecoveryFailedTitle, recovery.ResultTitle);
        Assert.Equal(AppStrings.RecoveryUnexpectedMessage, recovery.ResultMessage);
        Assert.DoesNotContain("secret", recovery.ResultMessage, StringComparison.Ordinal);
        Assert.False(gate.IsGameOperationRunning);
        Assert.True(recovery.CanRecover);
    }

    [AvaloniaFact]
    public async Task WhileTheRecoveryRunsNoOtherChangeOfAGameCanStart()
    {
        var installation = new RecoveringInstallationService { RecoverGate = new TaskCompletionSource() };
        var gate = new GameChangeGate();
        var recovery = Create(installation, gate);
        await recovery.ReloadAsync();
        var operations = 0;
        gate.GameOperationsChanged += (_, _) => operations++;

        recovery.RecoverCommand.Execute(null);

        // Counted before the first await, so "Remove all mods", a repair and a switch wait for it.
        Assert.True(recovery.IsRecovering);
        Assert.True(gate.IsGameOperationRunning);
        Assert.Equal(1, operations);
        Assert.Equal(AppStrings.RecoveryLaunchBlocked, recovery.LaunchBlockReason);
        // A second click while it runs starts nothing.
        recovery.RecoverCommand.Execute(null);
        Assert.Single(installation.Recovered);

        installation.RecoverGate.SetResult();
        await HeadlessInput.WaitUntilAsync(() => !recovery.IsRecovering && recovery.HasResult);
        Assert.False(gate.IsGameOperationRunning);
        Assert.Equal(2, operations);
    }

    [AvaloniaFact]
    public async Task RecoverNowIsDisabledWithTheReasonWhenItCannotRunAndThenStartsNothing()
    {
        var running = false;
        var recordsUsable = true;
        var installation = new RecoveringInstallationService();
        var gate = new GameChangeGate();
        var recovery = new InstallationRecoveryViewModel(
            GameId,
            "Inscryption",
            () => RootPath,
            installation,
            () => recordsUsable,
            () => AppStrings.InstallationRecordsUnavailable,
            gate,
            () => running,
            NullLogger.Instance);
        await recovery.ReloadAsync();
        Assert.True(recovery.CanRecover);

        running = true;
        recovery.Refresh();
        Assert.False(recovery.CanRecover);
        Assert.Equal(AppStrings.RecoveryBlockedWhileGameRuns, recovery.RecoverHelp);
        recovery.RecoverCommand.Execute(null);
        running = false;

        gate.SetRemoveAllRunning(true);
        Assert.False(recovery.CanRecover);
        Assert.Equal(AppStrings.RemoveAllBlocksActions, recovery.RecoverHelp);
        recovery.RecoverCommand.Execute(null);
        gate.SetRemoveAllRunning(false);

        recordsUsable = false;
        recovery.Refresh();
        Assert.False(recovery.CanRecover);
        Assert.Equal(AppStrings.InstallationRecordsUnavailable, recovery.RecoverHelp);
        recovery.RecoverCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Empty(installation.Recovered);
        // A banner of a game without an installation service is never shown and blocks nothing.
        var unavailable = InstallationRecoveryViewModel.Unavailable(GameId, "Inscryption");
        await unavailable.ReloadAsync();
        Assert.False(unavailable.IsVisible);
        Assert.False(unavailable.CanRecover);
        Assert.Equal(AppStrings.InstallationActionsUnavailable, unavailable.RecoverHelp);
        Assert.Null(unavailable.LaunchBlockReason);
    }

    [AvaloniaFact]
    public async Task TheStateIsNotReadWhileThisWindowChangesAGameAndIsReadAgainAfterwards()
    {
        var installation = new RecoveringInstallationService { State = InstallationRecoveryState.NothingRecorded };
        var gate = new GameChangeGate();
        var recovery = Create(installation, gate);

        // Before the overview opened, the end of a change reads nothing.
        gate.SetRemoveAllRunning(true);
        gate.SetRemoveAllRunning(false);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, installation.CheckCalls);

        await recovery.ReloadAsync();
        Assert.Equal(1, installation.CheckCalls);
        Assert.False(recovery.IsRecorded);

        // While "Remove all mods" runs, the read waits; when it ends, the state is read again.
        gate.SetRemoveAllRunning(true);
        await recovery.ReloadAsync();
        Assert.Equal(1, installation.CheckCalls);
        installation.State = InstallationRecoveryState.InterruptedChangeRecorded;
        gate.SetRemoveAllRunning(false);
        await HeadlessInput.WaitUntilAsync(() => recovery.IsRecorded);
        Assert.Equal(2, installation.CheckCalls);
    }

    [AvaloniaFact]
    public async Task ABusyOrUnreadableStateKeepsWhatWasLastKnown()
    {
        var installation = new RecoveringInstallationService();
        var recovery = Create(installation, new GameChangeGate());
        await recovery.ReloadAsync();
        Assert.True(recovery.IsRecorded);

        installation.State = InstallationRecoveryState.Busy;
        await recovery.ReloadAsync();
        Assert.True(recovery.IsRecorded);
        Assert.Equal(AppStrings.RecoveryLaunchBlocked, recovery.LaunchBlockReason);

        installation.State = InstallationRecoveryState.Unavailable;
        await recovery.ReloadAsync();
        Assert.True(recovery.IsRecorded);

        installation.State = InstallationRecoveryState.NothingRecorded;
        await recovery.ReloadAsync();
        Assert.False(recovery.IsRecorded);
        Assert.Null(recovery.LaunchBlockReason);
    }

    [AvaloniaFact]
    public async Task TheOverviewShowsTheBannerWithItsButtonAndThenTheResult()
    {
        var installation = new RecoveringInstallationService { RecoverGate = new TaskCompletionSource() };
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(RootPath),
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: installation);
        var window = new MainWindow(viewModel) { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
            viewModel.SelectedGame = game;
            await HeadlessInput.WaitUntilAsync(() => game.Mods.Recovery.IsRecorded);
            Dispatcher.UIThread.RunJobs();

            var notice = HeadlessInput.ByAutomationId<InfoBar>(window, "InstallationRecoveryNotice");
            var button = HeadlessInput.ByAutomationId<Button>(window, "InstallationRecoverButton");
            var result = HeadlessInput.ByAutomationId<InfoBar>(window, "InstallationRecoveryResult");
            Assert.True(notice.IsEffectivelyVisible);
            Assert.Equal(StatusTone.Warning, notice.Severity);
            Assert.Equal(AppStrings.RecoveryNoticeTitle, notice.Title);
            Assert.True(button.IsEffectivelyVisible);
            Assert.True(button.IsEnabled);
            Assert.Equal(AppStrings.RecoverNowHelp, ToolTip.GetTip(button));
            Assert.False(result.IsEffectivelyVisible);

            button.Command!.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var progress = HeadlessInput.ByAutomationId<TextBlock>(window, "InstallationRecoveryProgress");
            Assert.True(progress.IsEffectivelyVisible);
            Assert.False(button.IsEnabled);
            Assert.Equal(AppStrings.RecoverNowRunning, ToolTip.GetTip(button));

            installation.RecoverGate.SetResult();
            await HeadlessInput.WaitUntilAsync(() => game.Mods.Recovery.HasResult && !game.Mods.Recovery.IsRecovering);
            Dispatcher.UIThread.RunJobs();

            // The recorded change is gone: the notice and its button give way to the result.
            Assert.False(notice.IsEffectivelyVisible);
            Assert.False(button.IsEffectivelyVisible);
            Assert.True(result.IsEffectivelyVisible);
            Assert.Equal(StatusTone.Success, result.Severity);
            Assert.Equal(AppStrings.RecoveryDoneTitle, result.Title);
        }
        finally
        {
            installation.RecoverGate?.TrySetResult();
            window.Close();
        }
    }

    /// <summary>
    /// Security review M1: the overview of a game opened while this window changed another game.
    /// The read had to wait for the gate; when the change ends, the state is read, and a recorded
    /// change of this game blocks its Launch.
    /// </summary>
    [AvaloniaFact]
    public async Task AnOverviewOpenedWhileAnotherOperationRunsIsReadWhenTheOperationEnds()
    {
        var installation = new RecoveringInstallationService { State = InstallationRecoveryState.InterruptedChangeRecorded };
        var gate = new GameChangeGate();
        var recovery = Create(installation, gate);

        var operation = gate.BeginGameOperation(GameId);
        await recovery.ReloadAsync(clearResult: true);
        Assert.Equal(0, installation.CheckCalls);
        Assert.Equal(AppStrings.RecoveryLaunchChecking, recovery.LaunchBlockReason);

        operation.Dispose();
        await HeadlessInput.WaitUntilAsync(() => installation.CheckCalls > 0);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(1, installation.CheckCalls);
        Assert.True(recovery.IsRecorded);
        Assert.NotNull(recovery.LaunchBlockReason);
        Assert.Equal(AppStrings.RecoveryLaunchBlocked, recovery.LaunchBlockReason);
    }

    /// <summary>
    /// Security review M2: a first read that is busy, unavailable or fails gives no definite
    /// answer. Launch stays blocked with "could not check" and a notice says why; a later definite
    /// answer releases it.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(InstallationRecoveryState.Busy, false)]
    [InlineData(InstallationRecoveryState.Unavailable, false)]
    [InlineData(InstallationRecoveryState.NothingRecorded, true)]
    public async Task AFirstReadWithoutADefiniteAnswerKeepsLaunchBlocked(InstallationRecoveryState state, bool throws)
    {
        var installation = new RecoveringInstallationService
        {
            State = state,
            CheckFailure = throws ? new IOException("secret detail") : null
        };
        var recovery = Create(installation, new GameChangeGate());
        var changes = 0;
        recovery.RecordedChanged += (_, _) => changes++;

        await recovery.ReloadAsync();

        Assert.Equal(1, installation.CheckCalls);
        Assert.False(recovery.IsRecorded);
        Assert.True(recovery.IsUncertain);
        Assert.True(recovery.IsVisible);
        Assert.False(recovery.CanRecover);
        Assert.Equal(AppStrings.RecoveryLaunchUncertain, recovery.LaunchBlockReason);
        Assert.Equal(AppStrings.RecoveryUncertainTitle, recovery.UncertainTitle);
        Assert.Equal(AppStrings.Format(AppStrings.RecoveryUncertainMessage, "Inscryption"), recovery.UncertainMessage);
        Assert.DoesNotContain("secret", recovery.UncertainMessage, StringComparison.Ordinal);
        Assert.Equal(1, changes);

        installation.CheckFailure = null;
        installation.State = InstallationRecoveryState.NothingRecorded;
        await recovery.ReloadAsync();
        Assert.False(recovery.IsUncertain);
        Assert.False(recovery.IsVisible);
        Assert.Null(recovery.LaunchBlockReason);
    }

    /// <summary>
    /// Security review M2: while the first read is in flight, Launch waits with "checking"; a
    /// request made meanwhile is read once more afterwards, so a change recorded in between is seen.
    /// </summary>
    [AvaloniaFact]
    public async Task WhileTheFirstReadIsInFlightLaunchWaitsAndALaterRequestIsReadAgain()
    {
        var installation = new RecoveringInstallationService
        {
            State = InstallationRecoveryState.NothingRecorded,
            CheckGate = new TaskCompletionSource()
        };
        var recovery = Create(installation, new GameChangeGate());

        var first = recovery.ReloadAsync();
        Assert.False(first.IsCompleted);
        Assert.Equal(AppStrings.RecoveryLaunchChecking, recovery.LaunchBlockReason);
        Assert.False(recovery.IsUncertain);
        Assert.False(recovery.IsVisible);

        // Asked again while the first read runs (another window records a change meanwhile).
        await recovery.ReloadAsync();
        Assert.Equal(1, installation.CheckCalls);
        installation.State = InstallationRecoveryState.InterruptedChangeRecorded;
        installation.CheckGate.SetResult();
        await first;

        Assert.Equal(2, installation.CheckCalls);
        Assert.True(recovery.IsRecorded);
        Assert.Equal(AppStrings.RecoveryLaunchBlocked, recovery.LaunchBlockReason);
    }

    /// <summary>
    /// Security review L1: "Recover now" of a game keeps that game's install, update, uninstall,
    /// loader and registration actions waiting with the reason, as a repair does; other games stay
    /// available.
    /// </summary>
    [AvaloniaFact]
    public void ARunningRecoveryBlocksTheActionsOfItsGameOnly()
    {
        var gate = new GameChangeGate();
        var changes = 0;
        gate.Changed += (_, _) => changes++;
        Assert.False(gate.BlocksGameActionsFor(GameId));

        using (gate.BeginRecovery(GameId))
        {
            Assert.True(gate.IsRecoveryRunningFor(GameId));
            Assert.True(gate.BlocksGameActionsFor(GameId));
            Assert.Equal(AppStrings.RecoveryBlocksActions, gate.BlockedReasonFor(GameId));
            Assert.Equal(AppStrings.RecoveryBlocksActions, gate.CurrentBlockedReasonFor(GameId));
            Assert.False(gate.BlocksGameActionsFor("skul"));
            Assert.Null(gate.CurrentBlockedReasonFor("skul"));
            // Not a block of every game: "Remove all mods" waits through the operation count instead.
            Assert.False(gate.BlocksGameActions);
            Assert.True(gate.IsGameOperationRunning);
            Assert.Equal(1, changes);
        }

        Assert.False(gate.BlocksGameActionsFor(GameId));
        Assert.False(gate.IsGameOperationRunning);
        Assert.Equal(2, changes);
    }

    /// <summary>
    /// Security re-check: a gate listener that throws when "Recover now" starts or ends never
    /// leaves the gate counting the recovery. The game's actions, "Remove all mods" and Launch
    /// are available again afterwards, and the banner is not left busy.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ARecoveryWhoseGateListenerThrowsLeavesNothingCounted(int throwingCall)
    {
        var installation = new RecoveringInstallationService();
        var gate = new GameChangeGate();
        var recovery = Create(installation, gate);
        await recovery.ReloadAsync();
        Assert.True(recovery.CanRecover);
        var calls = 0;
        gate.Changed += (_, _) =>
        {
            if (++calls == throwingCall)
            {
                throw new InvalidOperationException("listener failed");
            }
        };

        recovery.RecoverCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => !recovery.IsRecovering && recovery.HasResult);
        Dispatcher.UIThread.RunJobs();

        Assert.False(gate.IsGameOperationRunning);
        Assert.False(gate.IsRecoveryRunningFor(GameId));
        Assert.False(gate.BlocksGameActionsFor(GameId));
        Assert.Null(gate.CurrentBlockedReasonFor(GameId));
        Assert.Null(gate.LaunchBlockReason(GameId));
        Assert.False(recovery.IsRecovering);
        if (throwingCall == 1)
        {
            // The recovery never started: it is shown as failed and can be tried again.
            Assert.Empty(installation.Recovered);
            Assert.Equal(StatusTone.Danger, recovery.ResultTone);
            Assert.Equal(AppStrings.RecoveryUnexpectedMessage, recovery.ResultMessage);
            Assert.True(recovery.IsRecorded);
            Assert.True(recovery.CanRecover);
            Assert.Equal(AppStrings.RecoverNowHelp, recovery.RecoverHelp);
        }
        else
        {
            // The recovery ran; the failing listener at its end changes nothing of its result.
            Assert.Single(installation.Recovered);
            Assert.Equal(StatusTone.Success, recovery.ResultTone);
            await HeadlessInput.WaitUntilAsync(() => !recovery.IsRecorded && recovery.LaunchBlockReason is null);
        }
    }

    [AvaloniaFact]
    public async Task WhileRecoverNowRunsTheGamesUninstallLoaderAndRegistrationActionsWait()
    {
        var installation = new RecoveringInstallationService { RecoverGate = new TaskCompletionSource() };
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(RootPath, RootPath + "-skul"),
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: installation,
            loaderService: new ScriptedLoaderService(Launcher.Core.Installations.BepInExLoaderState.NotInstalled));
        try
        {
            var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
            var skul = viewModel.Games.Single(candidate => candidate.Id == "skul");
            viewModel.SelectedGame = game;
            await HeadlessInput.WaitUntilAsync(() => game.Mods.Recovery.IsRecorded);
            var overview = Assert.IsType<GameOverviewViewModel>(viewModel.CurrentScreen);
            Assert.All(game.Mods.InstalledMods, row => Assert.True(row.CanUninstall));
            Assert.True(overview.BepInExLoader.CanRequestInstall);
            Assert.True(game.CanChangeRegistration);

            game.Mods.Recovery.RecoverCommand.Execute(null);
            Assert.True(game.Mods.Recovery.IsRecovering);

            Assert.All(game.Mods.InstalledMods, row =>
            {
                Assert.False(row.CanUninstall);
                Assert.Equal(AppStrings.RecoveryBlocksActions, row.UninstallHelp);
            });
            Assert.False(overview.BepInExLoader.CanRequestInstall);
            Assert.Equal(AppStrings.RecoveryBlocksActions, overview.BepInExLoader.Description);
            Assert.False(game.CanChangeRegistration);
            // The other game is not being recovered: its actions stay available.
            Assert.All(skul.Mods.InstalledMods, row => Assert.True(row.CanUninstall));
            Assert.True(skul.CanChangeRegistration);

            installation.RecoverGate.SetResult();
            await HeadlessInput.WaitUntilAsync(() => !game.Mods.Recovery.IsRecovering && game.Mods.Recovery.HasResult);
            Dispatcher.UIThread.RunJobs();
            Assert.All(game.Mods.InstalledMods, row => Assert.True(row.CanUninstall));
            Assert.True(overview.BepInExLoader.CanRequestInstall);
            Assert.True(game.CanChangeRegistration);
        }
        finally
        {
            installation.RecoverGate?.TrySetResult();
        }
    }

    /// <summary>
    /// At 760 x 540 the repair result that says "Use Recover now on this page" is far below the
    /// banner with that button: once the banner is shown, it is scrolled into view.
    /// </summary>
    [AvaloniaFact]
    public async Task ARepairThatNeedsRecoveryBringsTheRecoverNowBannerIntoView()
    {
        var installation = new RecoveringInstallationService { State = InstallationRecoveryState.NothingRecorded };
        var verification = new ScriptedVerificationService
        {
            ModReport = VerificationReports.Damaged(2, VerificationReports.MissingFile("SampleMod/Sample.dll"))
        };
        var repair = new ScriptedRepairService
        {
            Result = () => new ModRepairResult(
                ModRepairOutcome.RepairFailed,
                ModRepairAvailability.Available,
                VerificationReports.Damaged(2, VerificationReports.MissingFile("SampleMod/Sample.dll")),
                new InstallationResult(InstallationOutcome.RecoveryRequired, "The operation failed and could not be fully rolled back."),
                null,
                [])
        };
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(RootPath),
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: installation,
            verification: verification,
            modRepair: repair);
        var window = new MainWindow(viewModel) { Width = 760, Height = 540 };
        window.Show();
        try
        {
            var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
            viewModel.SelectedGame = game;
            await HeadlessInput.WaitUntilAsync(() => installation.CheckCalls > 0 && !game.Mods.Recovery.IsRecorded);
            var integrity = game.Mods.Integrity;
            await integrity.VerifyAsync(
                new Launcher.Core.Mods.InstalledModInfo(GameId, "cryostation-sample", Launcher.Core.Catalog.SemanticVersion.Parse("1.0.0")),
                "Cryostation Sample");
            integrity.RequestRepairCommand.Execute(null);
            await HeadlessInput.WaitUntilAsync(() => integrity.CanConfirmRepair);
            Dispatcher.UIThread.RunJobs();

            var area = HeadlessInput.ByAutomationId<StackPanel>(window, "InstallationRecoveryArea");
            var scroll = area.FindAncestorOfType<ScrollViewer>()!;
            Assert.NotNull(scroll);
            // The user is down at the repair panel.
            scroll.Offset = new Vector(0, scroll.Extent.Height);
            Dispatcher.UIThread.RunJobs();
            Assert.True(scroll.Offset.Y > 0);

            // The failed transaction leaves a recorded change behind.
            installation.State = InstallationRecoveryState.InterruptedChangeRecorded;
            integrity.ConfirmRepairCommand.Execute(null);
            await HeadlessInput.WaitUntilAsync(() => !integrity.IsRepairing && game.Mods.Recovery.IsRecorded);
            await HeadlessInput.WaitUntilAsync(() =>
            {
                Dispatcher.UIThread.RunJobs();
                return area.IsEffectivelyVisible && IsInViewport(area, scroll);
            });

            Assert.Equal(AppStrings.Format(AppStrings.RepairRecoveryRequiredMessage, "The operation failed and could not be fully rolled back."), integrity.RepairResultMessage);
            Assert.True(IsInViewport(area, scroll), "The Recover now banner was not brought into view.");
            Assert.True(HeadlessInput.ByAutomationId<Button>(window, "InstallationRecoverButton").IsEffectivelyEnabled);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// Security re-check (ADR 0013, item 33): an overview read that never ends counts as "could
    /// not check" after the time limit, so Launch waits with a reason instead of "checking" for
    /// ever, and a later read is not held up behind it.
    /// </summary>
    [AvaloniaFact]
    public async Task AnOverviewReadThatNeverEndsCountsAsCouldNotCheckAndDoesNotHoldUpTheNextRead()
    {
        var installation = new RecoveringInstallationService { State = InstallationRecoveryState.InterruptedChangeRecorded };
        var recovery = Create(installation, new GameChangeGate());
        recovery.ReadTimeLimit = TimeSpan.FromMilliseconds(200);
        var hungRead = new TaskCompletionSource<InstallationRecoveryState>(TaskCreationOptions.RunContinuationsAsynchronously);
        installation.CheckScript = number => number == 1 ? hungRead.Task : null;

        var firstRead = recovery.ReloadAsync();
        Assert.False(firstRead.IsCompleted);
        Assert.Equal(AppStrings.RecoveryLaunchChecking, recovery.LaunchBlockReason);
        await HeadlessInput.WaitUntilAsync(() => firstRead.IsCompleted);
        await firstRead;

        Assert.True(recovery.IsUncertain);
        Assert.True(recovery.IsVisible);
        Assert.False(recovery.IsRecorded);
        Assert.Equal(AppStrings.RecoveryLaunchUncertain, recovery.LaunchBlockReason);

        // A late "nothing recorded" from the abandoned read changes nothing.
        hungRead.SetResult(InstallationRecoveryState.NothingRecorded);
        await hungRead.Task;
        Dispatcher.UIThread.RunJobs();
        Assert.True(recovery.IsUncertain);

        await recovery.ReloadAsync();
        Assert.Equal(2, installation.CheckCalls);
        Assert.True(recovery.IsRecorded);
        Assert.Equal(AppStrings.RecoveryLaunchBlocked, recovery.LaunchBlockReason);
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(-1)]
    public void AReadTimeLimitThatIsNotPositiveIsRejected(int milliseconds)
    {
        var recovery = Create(new RecoveringInstallationService(), new GameChangeGate());

        Assert.Throws<ArgumentOutOfRangeException>(() => recovery.ReadTimeLimit = TimeSpan.FromMilliseconds(milliseconds));
        Assert.Equal(InstallationRecoveryViewModel.DefaultReadTimeLimit, recovery.ReadTimeLimit);
        Assert.Equal(TimeSpan.FromSeconds(15), InstallationRecoveryViewModel.DefaultReadTimeLimit);
    }

    /// <summary>
    /// Security re-check (ADR 0013, item 33): the read queue and its numbering assume one caller
    /// thread. A read entry point called off the UI thread throws at once and reads nothing.
    /// </summary>
    [AvaloniaFact]
    public async Task TheReadEntryPointsRefuseCallsOffTheUiThread()
    {
        var installation = new RecoveringInstallationService { State = InstallationRecoveryState.NothingRecorded };
        var recovery = Create(installation, new GameChangeGate());

        await Assert.ThrowsAsync<InvalidOperationException>(() => Task.Run(() => recovery.ReloadAsync()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Task.Run(() => recovery.CheckBeforeLaunchAsync()));

        Assert.Equal(0, installation.CheckCalls);
        Assert.Equal(AppStrings.RecoveryLaunchChecking, recovery.LaunchBlockReason);
        // On the UI thread the same calls read as before.
        await recovery.ReloadAsync();
        Assert.Null(await recovery.CheckBeforeLaunchAsync());
        Assert.Equal(2, installation.CheckCalls);
    }

    /// <summary>
    /// q35: the "recovered" result stays visible right after "Recover now" and is withdrawn when
    /// the next operation of this window on this game starts (a repair in the native check). An
    /// operation of another game leaves it. Launch is not affected by the withdrawal.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("operation")]
    [InlineData("repair")]
    [InlineData("repair-of-unknown-game")]
    [InlineData("switch")]
    public async Task TheRecoveredResultIsWithdrawnWhenTheNextOperationOfThisGameStarts(string kind)
    {
        var installation = new RecoveringInstallationService();
        var gate = new GameChangeGate();
        var recovery = Create(installation, gate);
        await RecoverSuccessfullyAsync(installation, recovery);

        // Still shown once everything the recovery started has run.
        Assert.True(recovery.IsVisible);
        Assert.Equal(StatusTone.Success, recovery.ResultTone);
        Assert.Equal(AppStrings.RecoveryDoneTitle, recovery.ResultTitle);

        using (gate.BeginGameOperation("skul"))
        {
            Dispatcher.UIThread.RunJobs();
            Assert.True(recovery.HasResult);
        }

        Assert.True(recovery.HasResult);
        var changes = new List<string?>();
        recovery.PropertyChanged += (_, args) => changes.Add(args.PropertyName);

        using (kind switch
        {
            "operation" => gate.BeginGameOperation(GameId),
            "repair" => gate.BeginRepair(GameId),
            "repair-of-unknown-game" => gate.BeginRepair(),
            "switch" => gate.BeginSwitch(GameId),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        })
        {
            Assert.False(recovery.HasResult);
            Assert.False(recovery.IsVisible);
            Assert.Equal(string.Empty, recovery.ResultTitle);
            Assert.Contains(nameof(InstallationRecoveryViewModel.HasResult), changes);
            Assert.Contains(nameof(InstallationRecoveryViewModel.IsVisible), changes);
            // Nothing is recorded: the recovery view model itself does not hold Launch back.
            Assert.Null(recovery.LaunchBlockReason);
            Assert.False(recovery.IsRecorded);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.False(recovery.HasResult);
        Assert.False(recovery.IsVisible);
    }

    /// <summary>
    /// A result that still asks for attention (the recovery failed and the change stays recorded)
    /// is not withdrawn by the next operation; the notice and Launch blocking are unchanged.
    /// </summary>
    [AvaloniaFact]
    public async Task AFailedRecoveryResultIsNotWithdrawnByTheNextOperation()
    {
        var installation = new RecoveringInstallationService
        {
            RecoverResult = new InstallationResult(InstallationOutcome.RecoveryRequired, "Still recorded.")
        };
        var gate = new GameChangeGate();
        var recovery = Create(installation, gate);
        await recovery.ReloadAsync();
        recovery.RecoverCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => !recovery.IsRecovering && recovery.HasResult && installation.CheckCalls >= 2);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(StatusTone.Danger, recovery.ResultTone);
        Assert.True(recovery.IsRecorded);

        using (gate.BeginGameOperation(GameId))
        {
            Assert.True(recovery.HasResult);
            Assert.Equal(StatusTone.Danger, recovery.ResultTone);
            Assert.True(recovery.IsRecorded);
            Assert.Equal(AppStrings.RecoveryLaunchBlocked, recovery.LaunchBlockReason);
        }
    }

    /// <summary>
    /// q35: the result is about the folder that was recovered. Forgetting the path or choosing
    /// another location withdraws it from the overview; the result bar disappears.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheRecoveredResultIsWithdrawnWhenTheGamesLocationChanges(bool forgetPath)
    {
        var installation = new RecoveringInstallationService();
        var library = new RelocatableLibrarySource(new RegisteredGameLibrarySource(RootPath));
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            library,
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: installation);
        var window = new MainWindow(viewModel) { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
            viewModel.SelectedGame = game;
            await HeadlessInput.WaitUntilAsync(() => game.Mods.Recovery.IsRecorded);
            await RecoverSuccessfullyAsync(installation, game.Mods.Recovery);
            Dispatcher.UIThread.RunJobs();
            var result = HeadlessInput.ByAutomationId<InfoBar>(window, "InstallationRecoveryResult");
            Assert.True(result.IsEffectivelyVisible);
            Assert.Equal(AppStrings.RecoveryDoneTitle, result.Title);

            if (forgetPath)
            {
                game.RemoveManualRegistration();
            }
            else
            {
                game.RegisterManualDirectory(RootPath + "-moved");
            }

            Dispatcher.UIThread.RunJobs();
            Assert.Equal(forgetPath ? null : RootPath + "-moved", game.InstallationRootPath);
            Assert.False(game.Mods.Recovery.HasResult);
            Assert.False(result.IsEffectivelyVisible);
            Assert.False(HeadlessInput.ByAutomationId<StackPanel>(window, "InstallationRecoveryArea").IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// A registration change that keeps the same folder (here a re-read of the same location)
    /// does not withdraw the result: it is still about the registered folder.
    /// </summary>
    [AvaloniaFact]
    public async Task TheRecoveredResultStaysWhenTheRegisteredFolderIsUnchanged()
    {
        var installation = new RecoveringInstallationService();
        var library = new RelocatableLibrarySource(new RegisteredGameLibrarySource(RootPath));
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            library,
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: installation);
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        viewModel.SelectedGame = game;
        await HeadlessInput.WaitUntilAsync(() => game.Mods.Recovery.IsRecorded);
        await RecoverSuccessfullyAsync(installation, game.Mods.Recovery);

        game.RegisterManualDirectory(RootPath);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(RootPath, game.InstallationRootPath);
        Assert.True(game.Mods.Recovery.HasResult);
        Assert.Equal(StatusTone.Success, game.Mods.Recovery.ResultTone);
    }

    /// <summary>
    /// q35: opening the overview again (another game, then this one) withdraws the result; it is
    /// still shown while the overview stays open after the recovery.
    /// </summary>
    [AvaloniaFact]
    public async Task TheRecoveredResultIsWithdrawnWhenTheOverviewIsOpenedAgain()
    {
        var installation = new RecoveringInstallationService();
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(RootPath, RootPath + "-skul"),
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: installation);
        var window = new MainWindow(viewModel) { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
            var skul = viewModel.Games.Single(candidate => candidate.Id == "skul");
            viewModel.SelectedGame = game;
            await HeadlessInput.WaitUntilAsync(() => game.Mods.Recovery.IsRecorded);
            await RecoverSuccessfullyAsync(installation, game.Mods.Recovery);
            Dispatcher.UIThread.RunJobs();
            Assert.True(HeadlessInput.ByAutomationId<InfoBar>(window, "InstallationRecoveryResult").IsEffectivelyVisible);

            viewModel.SelectedGame = skul;
            Dispatcher.UIThread.RunJobs();
            viewModel.SelectedGame = game;
            await HeadlessInput.WaitUntilAsync(() => game.Mods.Recovery.LaunchBlockReason is null);
            Dispatcher.UIThread.RunJobs();

            Assert.False(game.Mods.Recovery.HasResult);
            Assert.False(game.Mods.Recovery.IsVisible);
            // The page host may keep the previous overview's view as well: no result bar is shown in any of them.
            var results = window.GetVisualDescendants()
                .OfType<InfoBar>()
                .Where(bar => Avalonia.Automation.AutomationProperties.GetAutomationId(bar) == "InstallationRecoveryResult")
                .ToList();
            Assert.NotEmpty(results);
            Assert.All(results, bar => Assert.False(bar.IsEffectivelyVisible));
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// Owner decision D2: "Check again" on the "could not check" notice reads the state once more
    /// through the queued read. Nothing recorded releases Launch; busy again keeps the notice and
    /// Launch blocked; a recorded change shows the banner. No read happens on its own.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(InstallationRecoveryState.NothingRecorded)]
    [InlineData(InstallationRecoveryState.Busy)]
    [InlineData(InstallationRecoveryState.Unavailable)]
    [InlineData(InstallationRecoveryState.InterruptedChangeRecorded)]
    public async Task CheckAgainReadsOnceMoreAndOnlyNothingRecordedReleasesLaunch(InstallationRecoveryState again)
    {
        var installation = new RecoveringInstallationService { State = InstallationRecoveryState.Busy };
        var recovery = Create(installation, new GameChangeGate());
        await recovery.ReloadAsync();
        Assert.True(recovery.IsUncertain);
        Assert.True(recovery.CanCheckAgain);
        Assert.Equal(AppStrings.RecoveryCheckAgainHelp, recovery.CheckAgainHelp);
        Assert.Equal(AppStrings.RecoveryLaunchUncertain, recovery.LaunchBlockReason);

        // No timer: nothing reads again until the button is used.
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, installation.CheckCalls);

        installation.State = again;
        recovery.CheckAgainCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => installation.CheckCalls == 2 && recovery.CanCheckAgain == recovery.IsUncertain);

        Assert.Equal(2, installation.CheckCalls);
        Assert.False(recovery.IsCheckingAgain);
        switch (again)
        {
            case InstallationRecoveryState.NothingRecorded:
                Assert.False(recovery.IsUncertain);
                Assert.False(recovery.IsVisible);
                Assert.False(recovery.CanCheckAgain);
                Assert.Null(recovery.LaunchBlockReason);
                break;
            case InstallationRecoveryState.InterruptedChangeRecorded:
                Assert.False(recovery.IsUncertain);
                Assert.True(recovery.IsRecorded);
                Assert.True(recovery.CanRecover);
                Assert.Equal(AppStrings.RecoveryLaunchBlocked, recovery.LaunchBlockReason);
                break;
            default:
                Assert.True(recovery.IsUncertain);
                Assert.True(recovery.CanCheckAgain);
                Assert.Equal(AppStrings.RecoveryLaunchUncertain, recovery.LaunchBlockReason);
                break;
        }
    }

    /// <summary>
    /// Owner decision D2: "Check again" is disabled with the reason while a read of this window is
    /// queued or running (the overview's, its own or the launch path's) and while this window
    /// changes or checks a game; used then, it reads nothing.
    /// </summary>
    [AvaloniaFact]
    public async Task CheckAgainIsDisabledWhileAReadIsInFlightOrTheGateBlocksTheGame()
    {
        var installation = new RecoveringInstallationService { State = InstallationRecoveryState.Unavailable };
        var gate = new GameChangeGate();
        var recovery = Create(installation, gate);
        await recovery.ReloadAsync();
        Assert.True(recovery.CanCheckAgain);

        installation.CheckGate = new TaskCompletionSource();
        var read = recovery.CheckAgainAsync();
        Assert.False(read.IsCompleted);
        Assert.True(recovery.IsUncertain);
        Assert.True(recovery.IsCheckingAgain);
        Assert.False(recovery.CanCheckAgain);
        Assert.Equal(AppStrings.RecoveryCheckAgainRunning, recovery.CheckAgainHelp);
        await recovery.CheckAgainAsync();
        recovery.CheckAgainCommand.Execute(null);
        Assert.Equal(2, installation.CheckCalls);

        installation.CheckGate.SetResult();
        await read;
        Assert.True(recovery.CanCheckAgain);
        Assert.False(recovery.IsCheckingAgain);

        // The launch path's read is a read in flight too.
        installation.CheckGate = new TaskCompletionSource();
        var launchRead = recovery.CheckBeforeLaunchAsync();
        Assert.False(recovery.CanCheckAgain);
        installation.CheckGate.SetResult();
        Assert.Equal(AppStrings.RecoveryLaunchUncertain, await launchRead);
        Assert.True(recovery.CanCheckAgain);
        installation.CheckGate = null;
        var calls = installation.CheckCalls;

        using (gate.BeginGameOperation("skul"))
        {
            Assert.False(recovery.CanCheckAgain);
            Assert.Equal(AppStrings.RecoveryCheckAgainWaits, recovery.CheckAgainHelp);
            await recovery.CheckAgainAsync();
            Assert.Equal(calls, installation.CheckCalls);
        }

        // The end of that operation reads the state requested earlier; the notice stays.
        await HeadlessInput.WaitUntilAsync(() => recovery.CanCheckAgain);
        calls = installation.CheckCalls;
        using (gate.BeginRecovery(GameId))
        {
            Assert.False(recovery.CanCheckAgain);
            Assert.Equal(AppStrings.RecoveryBlocksActions, recovery.CheckAgainHelp);
            await recovery.CheckAgainAsync();
            Assert.Equal(calls, installation.CheckCalls);
        }
    }

    /// <summary>
    /// Owner decision D2 in the window: the "could not check" notice has a "Check again" button;
    /// a click that finds nothing recorded removes the notice and enables Launch.
    /// </summary>
    [AvaloniaFact]
    public async Task TheCouldNotCheckNoticeHasCheckAgainAndAClickThatFindsNothingEnablesLaunch()
    {
        var installation = new RecoveringInstallationService { State = InstallationRecoveryState.Busy };
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(RootPath, RootPath + "-skul", executableDetected: true),
            launcher: new IdleLauncher(),
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: installation);
        var window = new MainWindow(viewModel) { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
            viewModel.SelectedGame = game;
            await HeadlessInput.WaitUntilAsync(() => game.Mods.Recovery.IsUncertain);
            Dispatcher.UIThread.RunJobs();

            var notice = HeadlessInput.ByAutomationId<InfoBar>(window, "InstallationRecoveryUncertain");
            var button = HeadlessInput.ByAutomationId<Button>(window, "InstallationRecoveryCheckAgainButton");
            Assert.True(notice.IsEffectivelyVisible);
            Assert.True(button.IsEffectivelyVisible);
            Assert.True(button.IsEnabled);
            Assert.Equal(AppStrings.RecoveryCheckAgainHelp, ToolTip.GetTip(button));
            Assert.False(game.Launch.CanLaunch);

            installation.State = InstallationRecoveryState.NothingRecorded;
            HeadlessInput.Click(window, button);
            await HeadlessInput.WaitUntilAsync(() => game.Launch.CanLaunch);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(2, installation.CheckCalls);
            Assert.False(notice.IsEffectivelyVisible);
            Assert.False(button.IsEffectivelyVisible);
            Assert.True(game.Launch.CanLaunch, game.Launch.LaunchToolTip);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Reads the recorded change, runs "Recover now" and waits until the read after it has ended.</summary>
    private static async Task RecoverSuccessfullyAsync(RecoveringInstallationService installation, InstallationRecoveryViewModel recovery)
    {
        if (!recovery.IsRecorded)
        {
            await recovery.ReloadAsync();
        }

        var checksBefore = installation.CheckCalls;
        recovery.RecoverCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => !recovery.IsRecovering && recovery.HasResult && installation.CheckCalls > checksBefore);
        Dispatcher.UIThread.RunJobs();
        Assert.True(recovery.HasResult);
        Assert.Equal(StatusTone.Success, recovery.ResultTone);
        Assert.Null(recovery.LaunchBlockReason);
    }

    /// <summary>A launch service that supports every game and is never asked to start one here.</summary>
    private sealed class IdleLauncher : Launcher.Core.Launching.IGameLaunchService
    {
        public event EventHandler<Launcher.Core.Launching.GameRunStatusChangedEventArgs>? StatusChanged
        {
            add { }
            remove { }
        }

        public bool IsLaunchSupported(string gameId) => true;

        public Launcher.Core.Launching.GameRunStatus GetStatus(string gameId) => Launcher.Core.Launching.GameRunStatus.Stopped;

        public Task<Launcher.Core.Launching.GameLaunchResult> LaunchAsync(string gameId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No game is started by these tests.");

        public Launcher.Core.Launching.LaunchProfileLookup GetProfile(string gameId) =>
            new(new Launcher.Core.Launching.GameLaunchProfile(gameId), Launcher.Core.Launching.GameLaunchError.None, false);

        public Launcher.Core.Launching.GameLaunchError SaveProfile(Launcher.Core.Launching.GameLaunchProfile profile) =>
            Launcher.Core.Launching.GameLaunchError.None;

        public Launcher.Core.Launching.GameLaunchError ResetProfile(string gameId) => Launcher.Core.Launching.GameLaunchError.None;
    }

    /// <summary>Games as the inner source lists them; "choose a location" and "forget path" succeed.</summary>
    private sealed class RelocatableLibrarySource(IGameLibrarySource inner) : IGameLibrarySource
    {
        public int DiscoveryWarningCount => 0;

        public IReadOnlyList<LibraryGame> GetGames() => inner.GetGames();

        public GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath) =>
            GamePathOperationResult.Success(new GameInstallation(gameId, directoryPath, GameInstallationOrigin.Manual, isAvailable: true));

        public GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath) =>
            GamePathOperationResult.Success(new GameInstallation(
                gameId, Path.GetDirectoryName(executablePath)!, GameInstallationOrigin.Manual, isAvailable: true, executablePath));

        public GamePathOperationResult RemoveManualRegistration(string gameId) => GamePathOperationResult.Success(null);
    }

    private static bool IsInViewport(Control control, ScrollViewer scroll)
    {
        var top = control.TranslatePoint(default, scroll)!.Value.Y;
        return top >= -0.5 && top < scroll.Viewport.Height;
    }

    private static InstallationRecoveryViewModel Create(RecoveringInstallationService installation, GameChangeGate gate) => new(
        GameId,
        "Inscryption",
        () => RootPath,
        installation,
        () => true,
        () => AppStrings.InstallationRecordsUnavailable,
        gate,
        () => false,
        NullLogger.Instance);
}
