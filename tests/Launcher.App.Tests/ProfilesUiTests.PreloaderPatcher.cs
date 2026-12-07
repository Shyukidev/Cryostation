using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Core.Installations;
using Launcher.Core.Launching;
using Launcher.Core.Profiles;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// q84: the profile-switch confirmation shows the preloader patcher notice (ADR 0015, section 9),
/// sends the acknowledgement of what its check found, is shown again when the switch's last check
/// finds something it did not show, and lists paths one per line (L-d).
/// </summary>
public sealed partial class ProfilesUiTests
{
    [AvaloniaFact]
    public async Task TheConfirmationShowsThePatcherNoticeWithTheModsAndConfirmingAcknowledgesThem()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Patched run");
        var switcher = new ScriptedSwitchService { Plan = request => ScriptedSwitchService.PatcherPlan(request, unmanagedPatcherEntries: 3) };
        var viewModel = Create(profiles, switcher);
        viewModel.Reload();

        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);

        Assert.True(viewModel.ShowConfirmation);
        Assert.True(viewModel.HasPreloaderPatcherNotice);
        // Two mods with patcher files: the plural switch variant of the section 9 sentence (q92), and
        // the mods as separate elements, never as lines of the text.
        var sample = viewModel.ChangeRows[1].Title;
        var added = viewModel.ChangeRows[3].Title;
        Assert.Equal("Cryostation Sample", sample);
        Assert.Equal(
            "These mods include a preloader patcher. BepInEx runs it before the game's code loads, and it changes that code in memory each "
            + "time the game starts. Game files on disk are not changed. Uninstalling a mod removes its patcher.",
            viewModel.PreloaderPatcherNoticeText);
        Assert.Equal([sample, added], viewModel.PreloaderPatcherNoticeMods);
        Assert.DoesNotContain(AppStrings.ListBullet, viewModel.PreloaderPatcherNoticeText);
        // The automation help text is one string: the sentence, then the names one per line.
        Assert.Equal(
            viewModel.PreloaderPatcherNoticeText + "\n\u2022 " + sample + "\n\u2022 " + added,
            viewModel.PreloaderPatcherNoticeHelp);
        Assert.True(viewModel.HasUnmanagedPatcherNote);
        Assert.Equal(AppStrings.Format(AppStrings.ProfileUnmanagedPatcherManyForMods, 3), viewModel.UnmanagedPatcherNoteText);
        Assert.EndsWith("They run as well and may conflict with these mods.", viewModel.UnmanagedPatcherNoteText, StringComparison.Ordinal);
        Assert.Equal(AppStrings.ProfileConfirmMessage, viewModel.PlanMessage);

        viewModel.ConfirmSwitchCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => viewModel.HasResult);

        var sent = Assert.Single(switcher.Switched).Plan;
        Assert.True(sent.PreloaderPatchersAcknowledged);
        Assert.Equal(ScriptedSwitchService.PatcherPlan(switcher.Planned[0], 3).CheckedPackages, sent.CheckedPackages);
        Assert.Equal(StatusTone.Success, viewModel.ResultTone);
        Assert.False(viewModel.HasPreloaderPatcherNotice);
    }

    [AvaloniaFact]
    public async Task OnePatcherModGetsTheSection9SentenceWordForWordAndTheSingleModLine()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Patched run");
        var switcher = new ScriptedSwitchService
        {
            Plan = request => ScriptedSwitchService.PatcherPlan(request, unmanagedPatcherEntries: 2) with
            {
                CheckedPackages =
                [
                    new InstallationCheckedPackage(
                        "cryostation-sample", ScriptedProfileService.Entry("cryostation-sample", "1.1.0").PackageSha256, 1)
                ]
            }
        };
        var viewModel = Create(profiles, switcher);
        viewModel.Reload();

        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);

        Assert.True(viewModel.HasPreloaderPatcherNotice);
        Assert.Equal(
            "This mod includes a preloader patcher. BepInEx runs it before the game's code loads, and it changes that code in memory each "
            + "time the game starts. Game files on disk are not changed. Uninstalling the mod removes it.",
            viewModel.PreloaderPatcherNoticeText);
        Assert.Equal(["Cryostation Sample"], viewModel.PreloaderPatcherNoticeMods);
        Assert.Equal(AppStrings.Format(AppStrings.PreloaderPatcherUnmanagedMany, 2), viewModel.UnmanagedPatcherNoteText);
        Assert.EndsWith("may conflict with this mod.", viewModel.UnmanagedPatcherNoteText, StringComparison.Ordinal);

        viewModel.ConfirmSwitchCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => viewModel.HasResult);
        Assert.True(Assert.Single(switcher.Switched).Plan.PreloaderPatchersAcknowledged);
        Assert.Null(viewModel.PreloaderPatcherNoticeMods);
        Assert.Equal(string.Empty, viewModel.PreloaderPatcherNoticeHelp);
    }

    [AvaloniaFact]
    public async Task TheUnmanagedPatcherLineIsSingularForOneFileAndHiddenAtZero()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Patched run");
        var count = 1;
        var switcher = new ScriptedSwitchService { Plan = request => ScriptedSwitchService.PatcherPlan(request, count) };
        var viewModel = Create(profiles, switcher);
        viewModel.Reload();

        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);
        Assert.Equal(AppStrings.Format(AppStrings.ProfileUnmanagedPatcherOneForMods, 1), viewModel.UnmanagedPatcherNoteText);

        viewModel.CancelSwitchCommand.Execute(null);
        count = 0;
        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);
        Assert.True(viewModel.HasPreloaderPatcherNotice);
        Assert.False(viewModel.HasUnmanagedPatcherNote);
        Assert.Equal(string.Empty, viewModel.UnmanagedPatcherNoteText);
    }

    [AvaloniaFact]
    public async Task APlanWithoutPatcherFilesShowsNoNoticeAndAcknowledgesNone()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Plain run");
        // Checked packages without patcher files, and an unmanaged count that alone shows nothing.
        var switcher = new ScriptedSwitchService
        {
            Plan = request => ScriptedSwitchService.PatcherPlan(request, unmanagedPatcherEntries: 4) with
            {
                CheckedPackages = [new InstallationCheckedPackage("new-mod", ScriptedProfileService.Entry("new-mod", "0.3.0").PackageSha256, 0)]
            }
        };
        var viewModel = Create(profiles, switcher);
        viewModel.Reload();

        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);

        Assert.True(viewModel.ShowConfirmation);
        Assert.False(viewModel.HasPreloaderPatcherNotice);
        Assert.Equal(string.Empty, viewModel.PreloaderPatcherNoticeText);
        Assert.False(viewModel.HasUnmanagedPatcherNote);

        viewModel.ConfirmSwitchCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => viewModel.HasResult);

        Assert.False(Assert.Single(switcher.Switched).Plan.PreloaderPatchersAcknowledged);
    }

    [AvaloniaFact]
    public async Task ASwitchThatFoundAPatcherAfterTheConfirmationIsConfirmedAgainWithTheNotice()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Patched run");
        // Planned with a download: nothing could be checked before the first confirmation.
        var switcher = new ScriptedSwitchService { Plan = request => ScriptedSwitchService.AvailablePlan(request) };
        switcher.Result = confirmed => switcher.Switched.Count == 1
            ? ScriptedSwitchService.NotCommitted(
                ScriptedSwitchService.PatcherPlan(confirmed.Request, unmanagedPatcherEntries: 2),
                null,
                ProfileSwitchOutcome.ConfirmationRequired)
            : ScriptedSwitchService.Committed(confirmed);
        var gate = new GameChangeGate();
        var viewModel = Create(profiles, switcher, gate);
        viewModel.Reload();

        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);
        Assert.False(viewModel.HasPreloaderPatcherNotice);
        viewModel.ConfirmSwitchCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => switcher.Switched.Count == 1 && !viewModel.IsRunning);

        // The first confirmation showed no notice, so it acknowledged nothing.
        Assert.False(switcher.Switched[0].Plan.PreloaderPatchersAcknowledged);
        // Nothing was changed; the new check is shown as a new confirmation, with the notice.
        Assert.True(viewModel.ShowConfirmation);
        Assert.False(viewModel.HasResult);
        Assert.False(gate.IsGameOperationRunning);
        Assert.True(viewModel.HasPreloaderPatcherNotice);
        Assert.True(viewModel.HasUnmanagedPatcherNote);
        // The reason is its own paragraph before the consequences (q92).
        Assert.Equal(AppStrings.ProfileConfirmAgain + "\n\n" + AppStrings.ProfileConfirmMessage, viewModel.PlanMessage);
        Assert.True(viewModel.CanConfirmSwitch);
        Assert.DoesNotContain(viewModel.PlanNotes, note => note.Contains("MB", StringComparison.Ordinal));

        viewModel.ConfirmSwitchCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => viewModel.HasResult);

        Assert.Equal(2, switcher.Switched.Count);
        var second = switcher.Switched[1].Plan;
        Assert.True(second.PreloaderPatchersAcknowledged);
        Assert.True(second.HasPreloaderPatchers);
        Assert.Equal(StatusTone.Success, viewModel.ResultTone);
        Assert.False(viewModel.ShowConfirmation);
    }

    [AvaloniaFact]
    public async Task CancellingAConfirmationAskedForAgainChangesNothingAndForgetsIt()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Patched run");
        var switcher = new ScriptedSwitchService
        {
            Plan = request => ScriptedSwitchService.AvailablePlan(request, withDownload: false),
            Result = confirmed => ScriptedSwitchService.NotCommitted(
                ScriptedSwitchService.PatcherPlan(confirmed.Request), null, ProfileSwitchOutcome.ConfirmationRequired)
        };
        var viewModel = Create(profiles, switcher);
        viewModel.Reload();
        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);
        viewModel.ConfirmSwitchCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => viewModel.HasPreloaderPatcherNotice);

        viewModel.CancelSwitchCommand.Execute(null);

        Assert.False(viewModel.ShowConfirmation);
        Assert.False(viewModel.HasPreloaderPatcherNotice);
        Assert.Single(switcher.Switched);

        // A new plan is a new confirmation, not one asked for again.
        switcher.Plan = request => ScriptedSwitchService.PatcherPlan(request);
        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);
        Assert.Equal(AppStrings.ProfileConfirmMessage, viewModel.PlanMessage);
    }

    [AvaloniaFact]
    public async Task OnTheOverviewTheSwitchConfirmationShowsTheNoticeAndTheUnmanagedLine()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Patched run");
        var switcher = new ScriptedSwitchService { Plan = request => ScriptedSwitchService.PatcherPlan(request, unmanagedPatcherEntries: 2) };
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
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            HeadlessInput.Click(window, HeadlessInput.ByAutomationId<Button>(window, "ProfileSwitchButton"));
            await HeadlessInput.WaitUntilAsync(() => game.Mods.Profiles.ShowConfirmation);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();

            Assert.True(HeadlessInput.ByAutomationId<Control>(window, "ProfilePreloaderPatcherNotice").IsEffectivelyVisible);
            var note = HeadlessInput.ByAutomationId<TextBlock>(window, "ProfileUnmanagedPatcherNote");
            Assert.True(note.IsEffectivelyVisible);
            Assert.Equal(AppStrings.Format(AppStrings.ProfileUnmanagedPatcherManyForMods, 2), note.Text);

            // q92: the message holds only the sentence; each mod is a row with the bullet in its own element.
            var notice = HeadlessInput.ByAutomationId<Control>(window, "ProfilePreloaderPatcherNotice");
            var mods = game.Mods.Profiles.PreloaderPatcherNoticeMods!;
            Assert.Equal(2, mods.Count);
            var texts = notice.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text).ToList();
            Assert.Equal(
                [AppStrings.PreloaderPatcherNoticeTitle, AppStrings.ProfilePreloaderPatcherNoticeMany,
                    AppStrings.ListBulletText, mods[0], AppStrings.ListBulletText, mods[1]],
                texts);

            HeadlessInput.Click(window, HeadlessInput.ByAutomationId<Button>(window, "ProfileSwitchConfirmButton"));
            await HeadlessInput.WaitUntilAsync(() => game.Mods.Profiles.HasResult);
            Assert.True(Assert.Single(switcher.Switched).Plan.PreloaderPatchersAcknowledged);
            Assert.False(HeadlessInput.ByAutomationId<Control>(window, "ProfilePreloaderPatcherNotice").IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
        }
    }

    // L-d: a file name may contain ", ", so a list of paths in a sentence puts each on its own line.
    [AvaloniaFact]
    public async Task FilesInTheWayAreListedOnePerLineSoACommaInANameIsNotASecondFile()
    {
        var viewModel = await SwitchedAsync(plan => ScriptedSwitchService.NotCommitted(
            plan,
            new InstallationResult(
                InstallationOutcome.Conflict,
                "A file is in the way.",
                InstallationTransactionKind.Batch,
                [
                    new InstallationConflict("SampleMod/a.dll, b.dll", InstallationConflictKind.UnmanagedFile, null, "cryostation-sample"),
                    new InstallationConflict("SampleMod/c.dll", InstallationConflictKind.UnmanagedFile, null, "cryostation-sample")
                ])));

        // The list ends the text: after the result's own sentence and "Nothing was changed.".
        Assert.EndsWith(
            AppStrings.Format(AppStrings.ProfileResultRefused, "A file is in the way.")
                + " In the way:\n\u2022 \u2066SampleMod/a.dll, b.dll\u2069\n\u2022 \u2066SampleMod/c.dll\u2069",
            viewModel.ResultMessage,
            StringComparison.Ordinal);
        Assert.Equal(2, viewModel.ResultMessage.Count(character => character == AppStrings.ListBullet));
    }

    [AvaloniaFact]
    public async Task ARefusedAdvanceCheckListsItsFilesAfterNothingWasChanged()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Run");
        var check = new InstallationResult(
            InstallationOutcome.Conflict,
            "The check refused.",
            null,
            [new InstallationConflict("SampleMod/x, y.dll", InstallationConflictKind.UnmanagedFile, null, "cryostation-sample")]);
        var switcher = new ScriptedSwitchService
        {
            Result = confirmed => ScriptedSwitchService.NotCommitted(
                confirmed with { Availability = ProfileSwitchAvailability.InstallCheckFailed, CheckFailure = check, CheckFailureModId = "cryostation-sample" },
                null,
                ProfileSwitchOutcome.NotOffered)
        };
        var viewModel = Create(profiles, switcher);
        viewModel.Reload();
        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);
        viewModel.ConfirmSwitchCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => viewModel.HasResult);

        Assert.EndsWith(
            AppStrings.ProfileNothingChanged + " In the way:\n\u2022 \u2066SampleMod/x, y.dll\u2069",
            viewModel.ResultMessage,
            StringComparison.Ordinal);
    }

    // q97: when the switch's last check asks for a confirmation the plan cannot give (its install
    // check failed), "Nothing was changed." comes before the files in the way, which end the text.
    [AvaloniaFact]
    public async Task AConfirmationAskedForAfterAFailedInstallCheckListsItsFilesAfterNothingWasChanged()
    {
        var profiles = new ScriptedProfileService();
        profiles.Add("Run");
        var check = new InstallationResult(
            InstallationOutcome.Conflict,
            "The check refused.",
            null,
            [
                new InstallationConflict("SampleMod/x, y.dll", InstallationConflictKind.UnmanagedFile, null, "cryostation-sample"),
                new InstallationConflict("SampleMod/z.dll", InstallationConflictKind.UnmanagedFile, null, "cryostation-sample")
            ]);
        var switcher = new ScriptedSwitchService
        {
            Result = confirmed => ScriptedSwitchService.NotCommitted(
                confirmed with { Availability = ProfileSwitchAvailability.InstallCheckFailed, CheckFailure = check, CheckFailureModId = "cryostation-sample" },
                null,
                ProfileSwitchOutcome.ConfirmationRequired)
        };
        var viewModel = Create(profiles, switcher);
        viewModel.Reload();
        await viewModel.RequestSwitchAsync(viewModel.Rows[0]);
        viewModel.ConfirmSwitchCommand.Execute(null);
        await HeadlessInput.WaitUntilAsync(() => viewModel.HasResult);

        Assert.Equal(StatusTone.Warning, viewModel.ResultTone);
        Assert.EndsWith(
            AppStrings.ProfileNothingChanged + " In the way:\n\u2022 \u2066SampleMod/x, y.dll\u2069\n\u2022 \u2066SampleMod/z.dll\u2069",
            viewModel.ResultMessage,
            StringComparison.Ordinal);
        var sentences = ListAssert.ListIsLast(viewModel.ResultMessage, 2);
        Assert.EndsWith(AppStrings.ProfileNothingChanged + " In the way:", sentences, StringComparison.Ordinal);
    }

    // q97: the sentences about the switch record and temporary files come before the files in the way.
    [AvaloniaFact]
    public async Task ARefusedSwitchNamesItsFilesAfterTheRecordAndCleanupSentences()
    {
        var viewModel = await SwitchedAsync(plan => ScriptedSwitchService.NotCommitted(
            plan,
            new InstallationResult(
                InstallationOutcome.Conflict,
                "A file is in the way.",
                InstallationTransactionKind.Batch,
                [new InstallationConflict("SampleMod/c.dll", InstallationConflictKind.UnmanagedFile, null, "cryostation-sample")])
            {
                CleanupPending = true
            }) with
        {
            RecordClosed = false
        });

        Assert.EndsWith(
            AppStrings.Format(AppStrings.ProfileResultRefused, "A file is in the way.")
                + " " + AppStrings.ProfileRecordNotClosed + " " + AppStrings.RepairCleanupPending
                + " In the way:\n\u2022 \u2066SampleMod/c.dll\u2069",
            viewModel.ResultMessage,
            StringComparison.Ordinal);
        ListAssert.ListIsLast(viewModel.ResultMessage, 1);
    }

    [Theory]
    [InlineData("a.dll, b.dll", "a.dll, b.dll")]
    [InlineData("a\u2022b.dll", "a<U+2022>b.dll")]
    [InlineData("a\u2219b.dll", "a<U+2219>b.dll")]
    [InlineData("a\u00B7b.dll", "a<U+00B7>b.dll")]
    [InlineData("a\nb.dll", "a<U+000A>b.dll")]
    [InlineData("a\r\nb.dll", "a<U+000D><U+000A>b.dll")]
    [InlineData("a\u2028b.dll", "a<U+2028>b.dll")]
    [InlineData("a\u0085b.dll", "a<U+0085>b.dll")]
    // q89 L1: further look-alikes, decided per Unicode scalar value, also outside the BMP.
    [InlineData("\u2E31 b.dll", "<U+2E31> b.dll")]
    [InlineData("\u26AC b.dll", "<U+26AC> b.dll")]
    [InlineData("\u16EB b.dll", "<U+16EB> b.dll")]
    [InlineData("\uA78F b.dll", "<U+A78F> b.dll")]
    [InlineData("\u2024 b.dll", "<U+2024> b.dll")]
    [InlineData("\u0387 b.dll", "<U+0387> b.dll")]
    [InlineData("\u25C9 b.dll", "<U+25C9> b.dll")]
    [InlineData("\uD83D\uDF84 b.dll", "<U+1F784> b.dll")]
    [InlineData("\uD83D\uDF87 b.dll", "<U+1F787> b.dll")]
    [InlineData("\uD83D\uDF8B b.dll", "<U+1F78B> b.dll")]
    // Not look-alikes: the next astral characters, an emoji, and a lone surrogate stay as they are.
    [InlineData("\uD83D\uDF83 b.dll", "\uD83D\uDF83 b.dll")]
    [InlineData("\uD83D\uDF8C b.dll", "\uD83D\uDF8C b.dll")]
    [InlineData("\uD83D\uDE00 b.dll", "\uD83D\uDE00 b.dll")]
    [InlineData("a\uD83Db.dll", "a\uD83Db.dll")]
    public void AListItemCanNeitherEndItsLineNorLookLikeAnotherItem(string item, string shown)
    {
        Assert.Equal("\n\u2022 " + shown, AppStrings.Lines([item]));
    }

    [Fact]
    public void EveryNamedLookAlikeOfTheBulletIsAListMarker()
    {
        int[] lookAlikes =
        [
            0x2022, 0x2023, 0x2024, 0x2027, 0x2043, 0x2218, 0x2219, 0x22C5, 0x2981, 0x00B7, 0x0387, 0x16EB, 0xA78F, 0x30FB, 0xFF65,
            0x2E30, 0x2E31, 0x2E33, 0x25AA, 0x25AB, 0x25C9, 0x25CB, 0x25CE, 0x25CF, 0x25D8, 0x25D9, 0x25E6, 0x26AA, 0x26AB, 0x26AC,
            0x2B1D, 0x2B1E, 0x2B24, 0x2B55, 0x2B58, 0x1F784, 0x1F785, 0x1F786, 0x1F787, 0x1F788, 0x1F789, 0x1F78A, 0x1F78B
        ];
        Assert.All(lookAlikes, value => Assert.True(AppStrings.IsLineBreakOrListMarker(value), value.ToString("X4", System.Globalization.CultureInfo.InvariantCulture)));
        Assert.False(AppStrings.IsLineBreakOrListMarker('a'));
        Assert.False(AppStrings.IsLineBreakOrListMarker(0x1F783));
        Assert.False(AppStrings.IsLineBreakOrListMarker(0x1F78C));
    }

    [Fact]
    public void AListShowsAtMostItsMaximumAndThenHowManyMore()
    {
        Assert.Equal(string.Empty, AppStrings.Lines([]));
        Assert.Equal(
            "\n\u2022 a\n\u2022 b\n" + AppStrings.Format(AppStrings.ListMore, 2),
            AppStrings.Lines(["a", "b", "c", "d"], 2));
        Assert.Equal("\n\u2022 a\n\u2022 b", AppStrings.Lines(["a", "b"], 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => AppStrings.Lines(["a"], 0));
    }
}
