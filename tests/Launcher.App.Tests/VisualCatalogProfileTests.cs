using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Controls;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Core.Installations;
using Launcher.Core.Profiles;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// The states of named profiles (ADR 0011) on a game overview, with the profiles panel scrolled
/// into view. Like the other feature shots they have no stored baseline until the owner has
/// reviewed the new controls: rendered and checked, not compared.
/// </summary>
public sealed class VisualCatalogProfileTests
{
    public static TheoryData<int, string> ProfileShots()
    {
        var data = new TheoryData<int, string>();
        foreach (var width in VisualCatalog.Widths)
        {
            foreach (var shot in new[]
            {
                "overview-profiles-empty", "overview-profiles-list", "overview-profiles-create-error", "overview-profiles-delete-confirm",
                "overview-profiles-switch-confirm", "overview-profiles-switch-blocked", "overview-profiles-switch-unavailable",
                "overview-profiles-switch-downloading", "overview-profiles-switch-progress", "overview-profiles-switch-done",
                "overview-profiles-switch-rolled-back", "overview-profiles-switch-recovery", "overview-profiles-switch-changed-after",
                "overview-profiles-interrupted", "overview-profiles-interrupted-transaction", "overview-profiles-unreadable",
                "overview-profiles-switch-loading-catalog", "overview-profiles-switch-catalog-failed",
                "overview-profiles-interrupted-transaction-kept-names",
                "overview-profiles-switch-patcher-notice", "overview-profiles-switch-patcher-confirm-again"
            })
            {
                data.Add(VisualCatalog.Row(width, shot));
            }
        }

        return data;
    }

    [AvaloniaTheory]
    [MemberData(nameof(ProfileShots))]
    public async Task ProfileStatesRenderCompleteOpaqueFrames(int width, string shot)
    {
        var profiles = new ScriptedProfileService();
        var switcher = new ScriptedSwitchService();
        if (shot != "overview-profiles-empty" && shot != "overview-profiles-unreadable")
        {
            profiles.Add("Vanilla+", ScriptedProfileService.Entry("cryostation-sample", "1.0.0"), ScriptedProfileService.Entry("inscryption-extras", "2.1.0"));
            profiles.Add("Challenge run (hard) & more #2", ScriptedProfileService.Entry("new-mod", "0.3.0"), ScriptedProfileService.Entry("cryostation-sample", "1.1.0"));
        }

        switch (shot)
        {
            case "overview-profiles-unreadable":
                profiles.State = ProfileStoreState.Unreadable;
                break;
            case "overview-profiles-interrupted":
                profiles.Current = [ScriptedProfileService.Entry("cryostation-sample", "1.0.0")];
                profiles.Interrupted = true;
                profiles.OpenSwitch = new ProfileSwitchRecord(
                    "00000000-0000-4000-8000-000000000777", "inscryption", "00000000-0000-4000-8000-000000000002",
                    "Challenge run (hard) & more #2", ProfileSwitchState.Running, 3, 1, "Succeeded",
                    [ScriptedProfileService.Entry("cryostation-sample", "1.0.0"), ScriptedProfileService.Entry("inscryption-extras", "2.1.0")],
                    [ScriptedProfileService.Entry("new-mod", "0.3.0"), ScriptedProfileService.Entry("cryostation-sample", "1.1.0")],
                    DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
                break;
            case "overview-profiles-interrupted-transaction":
            case "overview-profiles-interrupted-transaction-kept-names":
                // A record of the one-transaction switch (ADR 0013, O6): Dismiss instead of Finish and Undo.
                if (shot.EndsWith("-kept-names", StringComparison.Ordinal))
                {
                    // Owner decision D5: names the profiles file kept, shown without a catalog.
                    profiles.ModNames["new-mod"] = "Frostbound Trials";
                    profiles.ModNames["inscryption-extras"] = "Inscryption Extras";
                }

                profiles.Interrupted = true;
                profiles.OpenSwitch = new ProfileSwitchRecord(
                    "00000000-0000-4000-8000-000000000778", "inscryption", "00000000-0000-4000-8000-000000000002",
                    "Challenge run (hard) & more #2", ProfileSwitchState.Running, 3, 0, null,
                    [ScriptedProfileService.Entry("cryostation-sample", "1.0.0"), ScriptedProfileService.Entry("inscryption-extras", "2.1.0")],
                    [ScriptedProfileService.Entry("new-mod", "0.3.0"), ScriptedProfileService.Entry("cryostation-sample", "1.1.0")],
                    DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
                    IsOneTransaction: true);
                break;
            case "overview-profiles-switch-blocked":
                switcher.Plan = ScriptedSwitchService.BlockedPlan;
                break;
            case "overview-profiles-switch-patcher-notice":
                // q84: the section 9 notice with the mods as bullet lines, and the plural O6 line.
                switcher.Plan = request => ScriptedSwitchService.PatcherPlan(request, unmanagedPatcherEntries: 3);
                break;
            case "overview-profiles-switch-patcher-confirm-again":
                // q84: the switch's last check found a patcher the first confirmation did not show.
                switcher.Plan = request => ScriptedSwitchService.AvailablePlan(request);
                switcher.Result = confirmed => switcher.Switched.Count == 1
                    ? ScriptedSwitchService.NotCommitted(
                        ScriptedSwitchService.PatcherPlan(confirmed.Request, unmanagedPatcherEntries: 1),
                        null,
                        ProfileSwitchOutcome.ConfirmationRequired)
                    : ScriptedSwitchService.Committed(confirmed);
                break;
            case "overview-profiles-switch-unavailable":
                switcher.Plan = request => new ProfileSwitchPlan(
                    request, ProfileSwitchAvailability.ReleasesUnavailable, [], [], 0,
                    [
                        new UnavailableProfileEntry(ScriptedProfileService.Entry("new-mod", "0.3.0"), ProfileEntryUnavailableReason.NotInCatalog),
                        new UnavailableProfileEntry(ScriptedProfileService.Entry("cryostation-sample", "1.1.0"), ProfileEntryUnavailableReason.PackageDiffers)
                    ],
                    [], [], []);
                break;
            case "overview-profiles-switch-loading-catalog":
                // Owner decision D4: the switch loads the signed catalog itself; the caption says so.
                switcher.CatalogLoadHold = new TaskCompletionSource();
                break;
            case "overview-profiles-switch-catalog-failed":
                // Owner decision D4: the switch's own load found a signature that does not verify.
                switcher.Plan = request => ScriptedSwitchService.CatalogRefusedPlan(
                    request,
                    Launcher.Core.Catalog.CatalogLoadResult.Failed(
                        Launcher.Core.Catalog.CatalogFailureKind.SignatureInvalid,
                        Launcher.Core.Catalog.CatalogTrust.Unsigned));
                break;
            case "overview-profiles-switch-downloading":
                switcher.Hold = new TaskCompletionSource();
                switcher.HeldProgress = new ProfileSwitchProgress(ProfileSwitchPhase.Downloading, 4);
                break;
            case "overview-profiles-switch-progress":
                // The one transaction: no steps, an indeterminate bar and no Cancel.
                switcher.Hold = new TaskCompletionSource();
                break;
            case "overview-profiles-switch-rolled-back":
                switcher.Result = plan => ScriptedSwitchService.NotCommitted(
                    plan,
                    new InstallationResult(
                        InstallationOutcome.RolledBack,
                        "The operation failed and every change was rolled back.",
                        InstallationTransactionKind.Batch,
                        [new InstallationConflict("BepInEx/plugins/CryostationSample/readme.txt", InstallationConflictKind.ModifiedOwnedFile, null, "cryostation-sample")]));
                break;
            case "overview-profiles-switch-recovery":
                switcher.Result = plan => ScriptedSwitchService.NotCommitted(
                    plan,
                    new InstallationResult(
                        InstallationOutcome.RecoveryRequired,
                        "The operation failed and could not be fully rolled back. No further changes are made to this game until it is recovered.",
                        InstallationTransactionKind.Batch));
                break;
            case "overview-profiles-switch-changed-after":
                switcher.Result = plan => ScriptedSwitchService.Committed(
                    plan,
                    ProfileSwitchOutcome.PlanChanged,
                    [ScriptedProfileService.Entry("cryostation-sample", "1.1.0"), ScriptedProfileService.Entry("new-mod", "0.3.0"), ScriptedProfileService.Entry("late-mod", "1.0.0")]);
                break;
        }

        // A fixed, neutral folder: the services are scripted, and no user path appears in a frame.
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(@"C:\CatalogueGames\Inscryption", @"C:\CatalogueGames\Skul"),
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: new HeldInstallationService(),
            loaderService: new ScriptedLoaderService(BepInExLoaderState.InstalledByCryostation),
            verification: new ScriptedVerificationService(),
            modRepair: new ScriptedRepairService(),
            profiles: profiles,
            profileSwitch: switcher);
        var height = VisualCatalogTests.HeightFor(width);
        var window = new MainWindow(viewModel) { Width = width, Height = height };
        window.Show();
        try
        {
            var game = viewModel.Games.Single(candidate => candidate.Id == "inscryption");
            viewModel.SelectedGame = game;
            Dispatcher.UIThread.RunJobs();
            var overview = Assert.IsType<GameOverviewViewModel>(viewModel.CurrentScreen);
            await HeadlessInput.WaitUntilAsync(() => !overview.BepInExLoader.IsBusy);
            var view = Assert.Single(window.GetVisualDescendants().OfType<GameOverviewView>());
            var section = game.Mods.Profiles;
            Control focus = Assert.IsType<Border>(view.FindControl<Border>("ProfilesPanel"));

            async Task RequestAsync(int row)
            {
                await section.RequestSwitchAsync(section.Rows[row]);
                Dispatcher.UIThread.RunJobs();
            }

            switch (shot)
            {
                case "overview-profiles-create-error":
                    section.RequestCreateCommand.Execute(null);
                    section.NewName = "Vanilla+";
                    section.SaveCreateCommand.Execute(null);
                    break;
                case "overview-profiles-delete-confirm":
                    section.Rows[0].RequestDeleteCommand.Execute(null);
                    break;
                case "overview-profiles-switch-patcher-notice":
                    await RequestAsync(0);
                    Assert.True(section.HasPreloaderPatcherNotice);
                    Assert.True(section.HasUnmanagedPatcherNote);
                    Assert.Equal(Launcher.App.Resources.AppStrings.ProfilePreloaderPatcherNoticeMany, section.PreloaderPatcherNoticeText);
                    Assert.Equal(2, section.PreloaderPatcherNoticeMods!.Count);
                    break;
                case "overview-profiles-switch-patcher-confirm-again":
                    await RequestAsync(0);
                    Assert.False(section.HasPreloaderPatcherNotice);
                    section.ConfirmSwitchCommand.Execute(null);
                    await HeadlessInput.WaitUntilAsync(() => switcher.Switched.Count == 1 && !section.IsRunning && section.ShowConfirmation);
                    Assert.True(section.HasPreloaderPatcherNotice);
                    Assert.True(section.HasUnmanagedPatcherNote);
                    Assert.StartsWith(Launcher.App.Resources.AppStrings.ProfileConfirmAgain, section.PlanMessage, StringComparison.Ordinal);
                    break;
                case "overview-profiles-switch-confirm":
                case "overview-profiles-switch-blocked":
                case "overview-profiles-switch-unavailable":
                case "overview-profiles-switch-catalog-failed":
                    await RequestAsync(0);
                    break;
                case "overview-profiles-switch-loading-catalog":
                    _ = section.RequestSwitchAsync(section.Rows[0]);
                    await HeadlessInput.WaitUntilAsync(() => section.PlanningText == Launcher.App.Resources.AppStrings.ProfileProgressLoadingCatalog);
                    Assert.True(HeadlessInput.ByAutomationId<TextBlock>(window, "ProfilePlanning").IsEffectivelyVisible);
                    // Security review I-3: the planning, and the catalog load in it, can be cancelled.
                    Assert.True(HeadlessInput.ByAutomationId<Button>(window, "ProfilePlanningCancelButton").IsEffectivelyEnabled);
                    focus = HeadlessInput.ByAutomationId<TextBlock>(window, "ProfilePlanning").Parent as Control ?? focus;
                    break;
                case "overview-profiles-switch-downloading":
                    await RequestAsync(0);
                    section.ConfirmSwitchCommand.Execute(null);
                    await HeadlessInput.WaitUntilAsync(() => section.IsRunning && section.CanStop && section.ProgressValue >= 1);
                    break;
                case "overview-profiles-switch-progress":
                    await RequestAsync(0);
                    section.ConfirmSwitchCommand.Execute(null);
                    await HeadlessInput.WaitUntilAsync(() => section.IsRunning && section.IsProgressIndeterminate);
                    Assert.False(HeadlessInput.ByAutomationId<Button>(window, "ProfileStopButton").IsEffectivelyVisible);
                    break;
                case "overview-profiles-interrupted-transaction":
                case "overview-profiles-interrupted-transaction-kept-names":
                    // A kept name is shown with its mod ID (security review LOW-2): the file is not verified.
                    Assert.Equal(
                        shot.EndsWith("-kept-names", StringComparison.Ordinal),
                        section.OpenSwitchMessage.Contains("Frostbound Trials (new-mod)", StringComparison.Ordinal)
                            && section.OpenSwitchMessage.Contains("Inscryption Extras (inscryption-extras)", StringComparison.Ordinal));
                    Assert.True(HeadlessInput.ByAutomationId<Button>(window, "ProfileDismissButton").IsEffectivelyVisible);
                    Assert.False(HeadlessInput.ByAutomationId<Button>(window, "ProfileFinishButton").IsEffectivelyVisible);
                    Assert.False(HeadlessInput.ByAutomationId<Button>(window, "ProfileUndoButton").IsEffectivelyVisible);
                    Assert.False(HeadlessInput.ByAutomationId<Button>(window, "ProfileKeepButton").IsEffectivelyVisible);
                    break;
                case "overview-profiles-interrupted":
                    Assert.False(HeadlessInput.ByAutomationId<Button>(window, "ProfileDismissButton").IsEffectivelyVisible);
                    Assert.True(HeadlessInput.ByAutomationId<Button>(window, "ProfileFinishButton").IsEffectivelyVisible);
                    break;
                case "overview-profiles-switch-done":
                case "overview-profiles-switch-rolled-back":
                case "overview-profiles-switch-recovery":
                case "overview-profiles-switch-changed-after":
                    await RequestAsync(0);
                    section.ConfirmSwitchCommand.Execute(null);
                    await HeadlessInput.WaitUntilAsync(() => section.HasResult);
                    break;
            }

            Dispatcher.UIThread.RunJobs();
            focus = shot switch
            {
                "overview-profiles-switch-confirm" or "overview-profiles-switch-patcher-notice"
                    or "overview-profiles-switch-patcher-confirm-again" => view.FindControl<StackPanel>("ProfileSwitchArea")!,
                "overview-profiles-switch-blocked" or "overview-profiles-switch-unavailable" or "overview-profiles-switch-catalog-failed"
                    => view.FindControl<StackPanel>("ProfilePlanBlockedArea")!,
                "overview-profiles-switch-progress" or "overview-profiles-switch-downloading" => view.FindControl<StackPanel>("ProfileProgressArea")!,
                "overview-profiles-switch-done" or "overview-profiles-switch-rolled-back" or "overview-profiles-switch-recovery"
                    or "overview-profiles-switch-changed-after" => HeadlessInput.ByAutomationId<InfoBar>(window, "ProfileSwitchResult"),
                _ => focus
            };
            Assert.True(focus.IsEffectivelyVisible);
            focus.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            focus.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            if (shot == "overview-profiles-switch-patcher-notice")
            {
                // The confirmation is taller than 540 px: show its end (notice, O6 line, buttons).
                // The "-confirm-again" shot keeps the top, where the "checked again" message is.
                var confirm = HeadlessInput.ByAutomationId<Button>(window, "ProfileSwitchConfirmButton");
                confirm.BringIntoView();
                Dispatcher.UIThread.RunJobs();
                confirm.BringIntoView();
                Dispatcher.UIThread.RunJobs();
            }

            var name = $"shell-{shot}-{width}x{height}";
            var frame = VisualCatalog.Capture(window, name);

            VisualCatalogTests.AssertCompleteFrame(frame, width, height, minimumColors: 2000);
            // Nothing in the panel leaves the window sideways, and no wrapped text is cut off.
            foreach (var control in focus.GetVisualDescendants().OfType<Control>()
                .Where(control => control is TextBlock or Button or InfoBar or StatusBadge or TextBox)
                .Where(control => control.IsEffectivelyVisible)
                .Prepend(focus))
            {
                var origin = control.TranslatePoint(default, window)!.Value;
                Assert.True(
                    origin.X >= 0 && origin.X + control.Bounds.Width <= width + 0.5,
                    $"{control.GetType().Name} '{control.Name}' leaves the {width} px frame in {shot}.");
            }

            foreach (var text in focus.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible))
            {
                Assert.True(
                    text.Bounds.Height + 0.5 >= text.DesiredSize.Height - text.Margin.Top - text.Margin.Bottom,
                    $"A text is cut off in {shot} at {width} px: '{text.Text}'.");
            }
        }
        finally
        {
            switcher.Hold?.TrySetResult();
            switcher.CatalogLoadHold?.TrySetResult();
            await HeadlessInput.WaitUntilAsync(() => !viewModel.Games.Single(candidate => candidate.Id == "inscryption").Mods.Profiles.IsBusy);
            window.Close();
        }
    }
}
