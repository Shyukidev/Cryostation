using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Controls;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// The "Repair interrupted" notice of UML-F5a: shown on the game overview for a repair note that
/// an earlier run left behind, with the normal read-only "Verify files" of that mod and "Dismiss".
/// The note store and the services are scripted; the notes themselves are tested in the
/// infrastructure and installer tests.
/// </summary>
public sealed class InterruptedRepairNoticeTests
{
    private const string GameId = "inscryption";
    private const string ModId = "cryostation-sample";
    private const string Hash = "1111111111111111111111111111111111111111111111111111111111111111";
    private static readonly string RootPath = Path.Combine(Path.GetTempPath(), "uml-test-game-interrupted");

    private static readonly RepairRecord Note =
        new(GameId, ModId, "1.0.0", Hash, "Cryostation Sample", new DateTimeOffset(2026, 11, 28, 20, 0, 0, TimeSpan.Zero));

    [AvaloniaFact]
    public void NothingIsShownUntilTheNotesAreReadAndNothingWithoutANote()
    {
        var records = new ScriptedRepairRecords();
        var viewModel = Create(new ScriptedVerificationService(), records);

        Assert.False(viewModel.HasInterruptedRepairs);
        Assert.Equal(0, records.FindCalls);

        viewModel.ReloadInterruptedRepairs();

        Assert.False(viewModel.HasInterruptedRepairs);
        Assert.Equal([GameId], records.FindGames);
    }

    [AvaloniaFact]
    public async Task VerifyingFromTheNoticeShowsTheModIsNoLongerInstalledAndRemovesTheNote()
    {
        var verification = new ScriptedVerificationService
        {
            ModReport = InstallationVerificationReport.WithoutComparison(VerificationStatus.NotInstalled)
        };
        var records = new ScriptedRepairRecords();
        records.Notes.Add(new InterruptedRepair("a-key", Note));
        var gate = new GameChangeGate();
        var viewModel = Create(verification, records, gate);

        viewModel.ReloadInterruptedRepairs();

        var notice = Assert.Single(viewModel.InterruptedRepairs);
        Assert.Equal(AppStrings.InterruptedRepairTitle, notice.Title);
        Assert.Equal(
            "Cryostation was closed while it was repairing Cryostation Sample 1.0.0, between removing the mod and installing it again. The mod may no longer be installed. Verify its files to see what is installed now.",
            notice.Message);
        Assert.True(notice.ShowVerify);
        Assert.True(notice.CanVerify);
        Assert.Equal(AppStrings.InterruptedRepairVerifyHelp, notice.VerifyHelp);
        Assert.Equal("Verify the files of Cryostation Sample", notice.VerifyName);

        notice.VerifyCommand.Execute(null);
        await WaitUntilAsync(() => !viewModel.IsBusy && !viewModel.HasInterruptedRepairs);

        // The normal read-only verification of exactly that mod, shown in the file-check panel.
        Assert.Equal(new ModVerificationCommand(GameId, RootPath, ModId), Assert.Single(verification.ModCalls));
        Assert.True(viewModel.IsVisible);
        Assert.Equal("Cryostation Sample", viewModel.SubjectTitle);
        Assert.Equal(AppStrings.VerifyNotInstalledMessage, viewModel.Report!.Message);
        Assert.Equal([("a-key", Note)], records.Dismissed.Select(repair => (repair.Key, repair.Record)));
        Assert.False(gate.IsGameOperationRunning);
    }

    [AvaloniaFact]
    public async Task AResultThatComparedNothingKeepsTheNotice()
    {
        var verification = new ScriptedVerificationService
        {
            ModReport = InstallationVerificationReport.WithoutComparison(VerificationStatus.RecoveryPending)
        };
        var records = new ScriptedRepairRecords();
        records.Notes.Add(new InterruptedRepair("a-key", Note));
        var viewModel = Create(verification, records);
        viewModel.ReloadInterruptedRepairs();

        await viewModel.VerifyInterruptedAsync(viewModel.InterruptedRepairs[0]);

        // An interrupted operation is still recorded for the game: the notice stays until it is known.
        Assert.Single(viewModel.InterruptedRepairs);
        Assert.Empty(records.Dismissed);
        Assert.Equal(AppStrings.VerifyRecoveryTitle, viewModel.Report!.Title);

        // It says what to do next: install the mod again, which finishes or rolls back the step.
        Assert.Equal(
            "The repair of Cryostation Sample stopped during an installation step, which is still recorded. Install Cryostation Sample again from its Details page: the install first completes or rolls back the recorded step. Then verify the files again. The check changed nothing.",
            viewModel.Report.Message);
        Assert.Equal(StatusTone.Warning, viewModel.Report.Tone);
    }

    [AvaloniaFact]
    public async Task AOneTransactionNoteSaysTheRepairIsFinishedOrUndoneAndPointsToRecoverNow()
    {
        var verification = new ScriptedVerificationService
        {
            ModReport = InstallationVerificationReport.WithoutComparison(VerificationStatus.RecoveryPending)
        };
        var records = new ScriptedRepairRecords();
        records.Notes.Add(new InterruptedRepair("a-key", Note with { IsOneTransaction = true }));
        var viewModel = Create(verification, records);
        viewModel.ReloadInterruptedRepairs();
        var notice = Assert.Single(viewModel.InterruptedRepairs);

        // Format 2 (ADR 0013, O6): one transaction is never half done, so the note does not say the mod may be gone.
        Assert.Equal(
            "Cryostation was closed while it was repairing Cryostation Sample 1.0.0. The repair was one change, so the mod is never "
            + "left half repaired: Cryostation finishes or undoes it before the next change to this game, or now with Recover now. "
            + "Verify its files to see what is installed now.",
            notice.Message);
        Assert.DoesNotContain("may no longer be installed", notice.Message, StringComparison.Ordinal);

        await viewModel.VerifyInterruptedAsync(notice);

        // Still recorded: the notice stays, and the check points to "Recover now", not to a new install.
        Assert.Single(viewModel.InterruptedRepairs);
        Assert.Empty(records.Dismissed);
        Assert.Equal(
            "The repair of Cryostation Sample is still recorded as an interrupted change. Use Recover now on this page to finish or "
            + "undo it, then verify the files again. The check changed nothing.",
            viewModel.Report!.Message);
        Assert.Equal(StatusTone.Warning, viewModel.Report.Tone);
    }

    [AvaloniaFact]
    public async Task AnOrdinaryVerifyThatFindsAnInterruptedOperationKeepsTheGeneralMessage()
    {
        var verification = new ScriptedVerificationService
        {
            ModReport = InstallationVerificationReport.WithoutComparison(VerificationStatus.RecoveryPending)
        };
        var viewModel = Create(verification, new ScriptedRepairRecords());

        await viewModel.VerifyAsync(new InstalledModInfo(GameId, ModId, Launcher.Core.Catalog.SemanticVersion.Parse("1.0.0")), "Cryostation Sample");

        Assert.Equal(AppStrings.VerifyRecoveryMessage, viewModel.Report!.Message);
    }

    [AvaloniaFact]
    public async Task ADamagedNoteNamesNoModOffersNoVerifyAndCanBeDismissed()
    {
        var records = new ScriptedRepairRecords();
        records.Notes.Add(new InterruptedRepair("damaged-key", null));
        var verification = new ScriptedVerificationService();
        var viewModel = Create(verification, records);
        viewModel.ReloadInterruptedRepairs();
        var notice = Assert.Single(viewModel.InterruptedRepairs);

        Assert.Equal(AppStrings.InterruptedRepairDamagedMessage, notice.Message);
        Assert.False(notice.ShowVerify);
        Assert.False(notice.CanVerify);
        await viewModel.VerifyInterruptedAsync(notice);
        Assert.Empty(verification.ModCalls);

        notice.DismissCommand.Execute(null);

        Assert.False(viewModel.HasInterruptedRepairs);
        Assert.Equal("damaged-key", Assert.Single(records.Dismissed).Key);
    }

    [AvaloniaFact]
    public void AnUnexpectedEntryIsNamedAsSuchAndDismissHidesItForTheSessionWithoutTouchingIt()
    {
        var records = new ScriptedRepairRecords();
        records.Notes.Add(new InterruptedRepair("folder-key", null, IsUnexpectedEntry: true));
        var viewModel = Create(new ScriptedVerificationService(), records);
        viewModel.ReloadInterruptedRepairs();
        var notice = Assert.Single(viewModel.InterruptedRepairs);

        Assert.Equal(AppStrings.InterruptedRepairUnexpectedEntryMessage, notice.Message);
        Assert.NotEqual(AppStrings.InterruptedRepairDamagedMessage, notice.Message);
        Assert.False(notice.ShowVerify);

        notice.DismissCommand.Execute(null);

        Assert.False(viewModel.HasInterruptedRepairs);
        // The entry is not the launcher's: the store is not asked to remove it.
        Assert.Empty(records.Dismissed);
        viewModel.ReloadInterruptedRepairs();
        Assert.False(viewModel.HasInterruptedRepairs);
        Assert.Equal(2, records.FindCalls);
    }

    [AvaloniaFact]
    public async Task NoRepairIsOfferedOrStartedWhileTheGameStartsOrRuns()
    {
        var running = false;
        var verification = new ScriptedVerificationService
        {
            ModReport = VerificationReports.Damaged(2, VerificationReports.MissingFile("SampleMod/Sample.dll"))
        };
        var repair = new ScriptedRepairService();
        var viewModel = new ModIntegrityViewModel(
            GameId,
            "Inscryption",
            () => RootPath,
            verification,
            repair,
            () => true,
            () => AppStrings.VerifyUnavailable,
            new GameChangeGate(),
            NullLogger.Instance,
            new ScriptedRepairRecords(),
            () => running);
        var sample = new Launcher.Core.Mods.InstalledModInfo(GameId, ModId, Launcher.Core.Catalog.SemanticVersion.Parse("1.0.0"));
        await viewModel.VerifyAsync(sample, "Cryostation Sample");
        Assert.True(viewModel.CanRequestRepair);

        running = true;
        viewModel.Refresh();

        Assert.False(viewModel.CanRequestRepair);
        Assert.Equal(AppStrings.RepairBlockedWhileGameRuns, viewModel.RepairHelp);

        running = false;
        viewModel.RequestRepairCommand.Execute(null);
        await WaitUntilAsync(() => viewModel.CanConfirmRepair);

        // The game starts while the confirmation is open: "Repair now" refuses.
        running = true;
        viewModel.ConfirmRepairCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(viewModel.CanConfirmRepair);
        Assert.Equal(0, repair.RepairCalls);
    }

    [AvaloniaFact]
    public void ADismissThatIsRefusedKeepsTheNoticeAndSaysSo()
    {
        var records = new ScriptedRepairRecords { DismissResult = false };
        records.Notes.Add(new InterruptedRepair("a-key", Note));
        var viewModel = Create(new ScriptedVerificationService(), records);
        viewModel.ReloadInterruptedRepairs();
        var notice = viewModel.InterruptedRepairs[0];

        notice.DismissCommand.Execute(null);

        Assert.Same(notice, Assert.Single(viewModel.InterruptedRepairs));
        Assert.True(notice.HasDismissError);
        Assert.Equal(AppStrings.InterruptedRepairDismissFailed, notice.DismissError);

        records.DismissFailure = new IOException("secret detail");
        notice.DismissCommand.Execute(null);
        Assert.Single(viewModel.InterruptedRepairs);
    }

    [AvaloniaFact]
    public void AStoreThatFailsShowsNothingAndDoesNotThrow()
    {
        var records = new ScriptedRepairRecords { FindFailure = new IOException("secret detail") };
        var viewModel = Create(new ScriptedVerificationService(), records);

        viewModel.ReloadInterruptedRepairs();

        Assert.False(viewModel.HasInterruptedRepairs);
    }

    [AvaloniaFact]
    public void WhileTheGameIsBlockedTheNoticesVerifyIsDisabledWithTheReason()
    {
        var records = new ScriptedRepairRecords();
        records.Notes.Add(new InterruptedRepair("a-key", Note));
        var gate = new GameChangeGate();
        var viewModel = Create(new ScriptedVerificationService(), records, gate);
        viewModel.ReloadInterruptedRepairs();
        var notice = viewModel.InterruptedRepairs[0];
        var changed = new List<string?>();
        notice.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        gate.SetRemoveAllRunning(true);

        Assert.False(notice.CanVerify);
        Assert.Equal(AppStrings.RemoveAllBlocksActions, notice.VerifyHelp);
        Assert.Contains(nameof(InterruptedRepairNoticeViewModel.CanVerify), changed);

        gate.SetRemoveAllRunning(false);
        Assert.True(notice.CanVerify);
    }

    [AvaloniaFact]
    public void RepairTextsSayWhyNothingWasChangedAndWhenTheNoteWasLeft()
    {
        Assert.Contains("data folder", AppStrings.RepairRecordUnavailable, StringComparison.Ordinal);
        Assert.Contains("another Cryostation window", AppStrings.RepairRunningElsewhere, StringComparison.Ordinal);
        Assert.Contains("next start", AppStrings.RepairRecordLeft, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task ARepairThatCouldNotWriteItsNoteSaysNothingWasChangedAndALeftNoteIsMentioned()
    {
        var verification = new ScriptedVerificationService
        {
            ModReport = VerificationReports.Damaged(2, VerificationReports.MissingFile("SampleMod/Sample.dll"))
        };
        var repair = new ScriptedRepairService
        {
            Result = () => new ModRepairResult(
                ModRepairOutcome.NotOffered,
                ModRepairAvailability.RecordUnavailable,
                null,
                null,
                null,
                [])
        };
        var viewModel = Create(verification, new ScriptedRepairRecords(), repair: repair);
        var sample = new Launcher.Core.Mods.InstalledModInfo(GameId, ModId, Launcher.Core.Catalog.SemanticVersion.Parse("1.0.0"));
        await viewModel.VerifyAsync(sample, "Cryostation Sample");
        viewModel.RequestRepairCommand.Execute(null);
        await WaitUntilAsync(() => viewModel.CanConfirmRepair);
        viewModel.ConfirmRepairCommand.Execute(null);
        await WaitUntilAsync(() => viewModel.HasRepairResult && !viewModel.IsBusy);

        Assert.Contains(AppStrings.RepairRecordUnavailable, viewModel.RepairResultMessage, StringComparison.Ordinal);

        repair.Result = () => ScriptedRepairService.Repaired() with { RecordLeft = true };
        await viewModel.VerifyAsync(sample, "Cryostation Sample");
        viewModel.RequestRepairCommand.Execute(null);
        await WaitUntilAsync(() => viewModel.CanConfirmRepair);
        viewModel.ConfirmRepairCommand.Execute(null);
        await WaitUntilAsync(() => viewModel.HasRepairResult && !viewModel.IsBusy);

        Assert.EndsWith(AppStrings.RepairRecordLeft, viewModel.RepairResultMessage, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task TheOverviewShowsTheNoticeWithItsActionsWhenTheGameIsOpened()
    {
        var records = new ScriptedRepairRecords();
        records.Notes.Add(new InterruptedRepair("a-key", Note));
        var verification = new ScriptedVerificationService
        {
            ModReport = InstallationVerificationReport.WithoutComparison(VerificationStatus.NotInstalled)
        };
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(RootPath),
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: new HeldInstallationService(),
            verification: verification,
            modRepair: new ScriptedRepairService(),
            repairRecords: records);
        var window = new MainWindow(viewModel) { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            Assert.Equal(0, records.FindCalls);
            viewModel.SelectedGame = viewModel.Games.Single(game => game.Id == GameId);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal([GameId], records.FindGames);
            var notices = HeadlessInput.ByAutomationId<ItemsControl>(window, "InterruptedRepairNotices");
            Assert.True(notices.IsEffectivelyVisible);
            var bar = Assert.Single(notices.GetVisualDescendants().OfType<InfoBar>());
            Assert.Equal(AppStrings.InterruptedRepairTitle, AutomationProperties.GetName(bar));
            var verify = HeadlessInput.ByAutomationId<Button>(window, "InterruptedRepairVerifyButton");
            var dismiss = HeadlessInput.ByAutomationId<Button>(window, "InterruptedRepairDismissButton");
            Assert.True(verify.IsEffectivelyEnabled);
            Assert.True(dismiss.IsEffectivelyEnabled);
            Assert.Equal("Verify the files of Cryostation Sample", AutomationProperties.GetName(verify));

            HeadlessInput.Click(window, verify);
            var integrity = viewModel.SelectedGame!.Mods.Integrity;
            await HeadlessInput.WaitUntilAsync(() => !integrity.HasInterruptedRepairs && !integrity.IsBusy);
            Dispatcher.UIThread.RunJobs();

            Assert.False(notices.IsEffectivelyVisible);
            Assert.True(HeadlessInput.ByAutomationId<Border>(window, "ModIntegrityPanel").IsEffectivelyVisible);
            Assert.Single(records.Dismissed);
        }
        finally
        {
            window.Close();
        }
    }

    private static ModIntegrityViewModel Create(
        IInstallationVerificationService verification,
        IRepairRecordStore records,
        GameChangeGate? gate = null,
        IModRepairService? repair = null) => new(
        GameId,
        "Inscryption",
        () => RootPath,
        verification,
        repair ?? new ScriptedRepairService(),
        () => true,
        () => AppStrings.VerifyUnavailable,
        gate ?? new GameChangeGate(),
        NullLogger.Instance,
        records);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }

        Assert.True(condition());
    }

    private sealed class ScriptedRepairRecords : IRepairRecordStore
    {
        public List<InterruptedRepair> Notes { get; } = [];

        public List<InterruptedRepair> Dismissed { get; } = [];

        public List<string> FindGames { get; } = [];

        public int FindCalls => FindGames.Count;

        public bool DismissResult { get; set; } = true;

        public Exception? FindFailure { get; set; }

        public Exception? DismissFailure { get; set; }

        public HashSet<string> RunningElsewhere { get; } = [];

        public bool IsRunningElsewhere(string gameId) => RunningElsewhere.Contains(gameId);

        public IRepairRecordScope? Begin(RepairRecord record) =>
            throw new InvalidOperationException("The view model never writes a note.");

        public InterruptedRepairScan FindInterrupted(string gameId)
        {
            FindGames.Add(gameId);
            return FindFailure is not null ? throw FindFailure : new InterruptedRepairScan(true, [.. Notes]);
        }

        public bool Dismiss(string gameId, InterruptedRepair shown)
        {
            Assert.Equal(GameId, gameId);
            if (DismissFailure is not null)
            {
                throw DismissFailure;
            }

            if (DismissResult)
            {
                Dismissed.Add(shown);
                Notes.Remove(shown);
            }

            return DismissResult;
        }
    }
}
