using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Controls;
using Launcher.App.Library;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Launcher.Infrastructure.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// A headless visual catalogue: renders every page, the game overview and the status controls at
/// the baseline widths. The tests always assert that each frame is fully drawn; they write PNGs
/// only when <c>CRYOSTATION_VISUAL_CATALOG=1</c>, into the git-excluded
/// <c>.claude/visual/catalog/&lt;timestamp&gt;[-label]/</c> folder of the repository. With
/// <c>CRYOSTATION_VISUAL_COMPARE=1</c> each frame is also compared with the stored regression
/// baseline (<see cref="VisualBaseline"/>). Headless Skia frames are fast review aids, not native
/// Windows screenshots. Rows below 1280 px carry <c>Category=Slow</c> (<see cref="VisualCatalog.Row"/>):
/// the routine run (<c>--filter "Category!=Slow"</c>) renders 1280 x 800 only, while the full
/// suite, CI and the compare run render and check every width.
/// </summary>
public sealed class VisualCatalogTests
{
    public static TheoryData<int, string> ShellShots()
    {
        var data = new TheoryData<int, string>();
        foreach (var width in VisualCatalog.Widths)
        {
            foreach (var shot in new[] { "library", "browse", "downloads", "installed", "settings", "overview" })
            {
                data.Add(VisualCatalog.Row(width, shot));
            }
        }

        return data;
    }

    [AvaloniaTheory]
    [MemberData(nameof(ShellShots))]
    public void ShellPagesRenderCompleteOpaqueFrames(int width, string shot)
    {
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance, new TestLoggingStatus(), new PreviewGameLibrarySource());
        var height = HeightFor(width);
        var window = new MainWindow(viewModel) { Width = width, Height = height };
        window.Show();
        try
        {
            var expectedView = Navigate(viewModel, shot);
            var view = window.GetVisualDescendants().OfType<Control>()
                .Single(control => control.GetType() == expectedView && ReferenceEquals(control.DataContext, viewModel.CurrentScreen));
            Assert.True(view.IsEffectivelyVisible);

            var name = $"shell-{shot}-{width}x{height}";
            var frame = VisualCatalog.Capture(window, name);

            AssertCompleteFrame(frame, width, height, minimumColors: 2000);
            VisualBaseline.AssertMatchesBaseline(frame, name);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(VisualCatalog.RoutineWidth)]
    [InlineData(760, Traits = new[] { VisualCatalog.SlowTraitName, VisualCatalog.SlowTraitValue })]
    public void StatusControlsSheetRendersEveryVariant(int width)
    {
        var sheet = StatusControlsSheet.Create();
        var height = 1320;
        var window = new Window { Width = width, Height = height, Content = sheet.Root };
        window.Show();
        try
        {
            var name = $"status-controls-{width}x{height}";
            var frame = VisualCatalog.Capture(window, name);

            AssertCompleteFrame(frame, width, height, minimumColors: 300);
            Assert.All(sheet.Badges, badge => Assert.True(badge.IsEffectivelyVisible && badge.Bounds.Width > 0));
            Assert.All(sheet.InfoBars, bar => Assert.True(bar.IsEffectivelyVisible && bar.Bounds.Height > 0));
            Assert.All(sheet.EmptyStates, state => Assert.True(state.IsEffectivelyVisible && state.Bounds.Height > 0));
            // Every badge, bar and empty state stays inside the frame horizontally.
            foreach (var control in sheet.Badges.Cast<Control>().Concat(sheet.InfoBars).Concat(sheet.EmptyStates))
            {
                var origin = control.TranslatePoint(default, window)!.Value;
                Assert.True(origin.X >= 0 && origin.X + control.Bounds.Width <= width + 0.5,
                    $"{control.GetType().Name} '{control.Name}' leaves the {width} px frame.");
            }

            VisualBaseline.AssertMatchesBaseline(frame, name);
        }
        finally
        {
            window.Close();
        }
    }

    public static TheoryData<int, string> FeatureShots()
    {
        var data = new TheoryData<int, string>();
        foreach (var width in VisualCatalog.Widths)
        {
            foreach (var shot in new[]
            {
                "installed-remove-all-confirm", "installed-remove-all-confirm-notes", "installed-remove-all-progress",
                "installed-remove-all-done", "installed-remove-all-stopped", "installed-remove-all-stopped-unread",
                "settings-export-done", "settings-export-failed"
            })
            {
                data.Add(VisualCatalog.Row(width, shot));
            }
        }

        return data;
    }

    /// <summary>
    /// The states of "Remove all mods" (Installed Mods) and "Export diagnostics" (Settings), with
    /// the affected panel scrolled into view. These shots have no stored baseline until the owner
    /// has reviewed the new controls, so they are rendered and checked but not compared.
    /// </summary>
    [AvaloniaTheory]
    [MemberData(nameof(FeatureShots))]
    public async Task FeatureStatesRenderCompleteOpaqueFrames(int width, string shot)
    {
        var removal = new FakeModRemovalService { Plan = FakeModRemovalService.TwoGames() };
        var exporter = new FakeDiagnosticsExporter();
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new PreviewGameLibrarySource(),
            installedMods: RecordedInstalledMods.TwoGames(),
            modRemoval: removal,
            diagnosticsExporter: exporter);
        var height = HeightFor(width);
        var window = new MainWindow(viewModel) { Width = width, Height = height };
        window.Show();
        var pending = Task.CompletedTask;
        try
        {
            Control focus;
            if (shot.StartsWith("installed-", StringComparison.Ordinal))
            {
                viewModel.SelectedPage = viewModel.Pages.Single(page => page.Id == "installed");
                var removeAll = Assert.IsType<InstalledModsScreenViewModel>(viewModel.CurrentScreen).RemoveAll;
                if (shot == "installed-remove-all-confirm-notes")
                {
                    // The two longest rows: an interrupted operation and an unreadable loader state.
                    removal.Plan = new ManagedModRemovalPlan(
                        true,
                        [
                            new ManagedGameContent("inscryption", ["cryostation-sample", "inscryption-extras"], HasManagedLoader: false, NeedsRecovery: true),
                            new ManagedGameContent("skul", [], HasManagedLoader: false) { LoaderStateUnknown = true }
                        ]);
                }

                await removeAll.RequestAsync();
                switch (shot)
                {
                    case "installed-remove-all-confirm":
                    case "installed-remove-all-confirm-notes":
                        break;
                    case "installed-remove-all-progress":
                        removal.Gate = new TaskCompletionSource();
                        removal.Steps =
                        [
                            new ManagedModRemovalStep("inscryption", ManagedModRemovalStepKind.Mod, "cryostation-sample", 1, 4),
                            new ManagedModRemovalStep("inscryption", ManagedModRemovalStepKind.Mod, "inscryption-extras", 2, 4)
                        ];
                        pending = removeAll.ConfirmAsync();
                        break;
                    case "installed-remove-all-done":
                        await removeAll.ConfirmAsync();
                        break;
                    default:
                        removal.Result = _ => new ManagedModRemovalResult(
                            ManagedModRemovalOutcome.Failed,
                            ["inscryption"],
                            2,
                            1,
                            new ManagedModRemovalFailure(
                                "skul",
                                ManagedModRemovalStepKind.Mod,
                                "skul-coop",
                                new InstallationResult(
                                    InstallationOutcome.Conflict,
                                    "The mod cannot be changed because of conflicting files.")),
                            // "unread": the records could not be read after the run, so the longest
                            // summary is shown and nothing is listed below it.
                            shot == "installed-remove-all-stopped-unread"
                                ? ManagedModRemovalPlan.Unavailable
                                : new ManagedModRemovalPlan(true, [new ManagedGameContent("skul", ["skul-coop"], HasManagedLoader: false)]));
                        await removeAll.ConfirmAsync();
                        break;
                }

                Dispatcher.UIThread.RunJobs();
                focus = Assert.IsType<Border>(
                    Assert.Single(window.GetVisualDescendants().OfType<InstalledModsView>()).FindControl<Border>("RemoveAllPanel"));
            }
            else
            {
                viewModel.SelectedPage = viewModel.Pages.Single(page => page.Id == "settings");
                var settings = Assert.IsType<SettingsScreenViewModel>(viewModel.CurrentScreen);
                if (shot == "settings-export-failed")
                {
                    exporter.Result = new DiagnosticsExportResult(DiagnosticsExportOutcome.DestinationUnavailable);
                }

                await settings.ExportDiagnosticsAsync(@"C:\catalogue\cryostation-diagnostics-20261127-101500.zip", overwriteConfirmed: false);
                Dispatcher.UIThread.RunJobs();
                focus = Assert.IsType<InfoBar>(
                    Assert.Single(window.GetVisualDescendants().OfType<SettingsView>()).FindControl<InfoBar>("ExportDiagnosticsResult"));
            }

            Assert.True(focus.IsEffectivelyVisible);
            focus.BringIntoView();
            Dispatcher.UIThread.RunJobs();

            var name = $"shell-{shot}-{width}x{height}";
            var frame = VisualCatalog.Capture(window, name);

            AssertCompleteFrame(frame, width, height, minimumColors: 2000);
            // Nothing in the new panel leaves the window sideways, and its top edge is on screen.
            foreach (var control in focus.GetVisualDescendants().OfType<Control>()
                .Where(control => control is TextBlock or Button or InfoBar or ProgressBar)
                .Where(control => control.IsEffectivelyVisible)
                .Prepend(focus))
            {
                var origin = control.TranslatePoint(default, window)!.Value;
                Assert.True(
                    origin.X >= 0 && origin.X + control.Bounds.Width <= width + 0.5,
                    $"{control.GetType().Name} '{control.Name}' leaves the {width} px frame in {shot}.");
            }

            var top = focus.TranslatePoint(default, window)!.Value.Y;
            Assert.InRange(top, 0, height - 40);
        }
        finally
        {
            removal.Gate?.TrySetResult();
            await pending;
            window.Close();
        }
    }

    public static TheoryData<int, string> IntegrityShots()
    {
        var data = new TheoryData<int, string>();
        foreach (var width in VisualCatalog.Widths)
        {
            foreach (var shot in new[]
            {
                "overview-verify-intact", "overview-verify-damaged", "overview-repair-confirm", "overview-repair-progress",
                "overview-repair-done", "overview-repair-rolled-back", "overview-repair-recovery-required", "overview-loader-verify"
            })
            {
                data.Add(VisualCatalog.Row(width, shot));
            }
        }

        return data;
    }

    /// <summary>
    /// The states of "Verify files" and "Repair" on a game overview, with the file-check panel (or
    /// the loader's result) scrolled into view. Like the other feature shots they have no stored
    /// baseline until the owner has reviewed the new controls: rendered and checked, not compared.
    /// </summary>
    [AvaloniaTheory]
    [MemberData(nameof(IntegrityShots))]
    public async Task IntegrityStatesRenderCompleteOpaqueFrames(int width, string shot)
    {
        var missing = VerificationReports.MissingFile("SampleMod/Sample.dll");
        var changed = VerificationReports.ChangedFile("SampleMod/readme.txt");
        var changedLong = VerificationReports.ChangedFile("SampleMod/assets/localisation/menu-and-dialogue-strings-english.json");
        var verification = new ScriptedVerificationService();
        var repair = new ScriptedRepairService();
        // A fixed, neutral folder: the services are scripted, and no user path appears in a frame.
        const string root = @"C:\CatalogueGames\Inscryption";
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(root, @"C:\CatalogueGames\Skul"),
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: new HeldInstallationService(),
            loaderService: new ScriptedLoaderService(BepInExLoaderState.InstalledByCryostation),
            verification: verification,
            modRepair: repair);
        var height = HeightFor(width);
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
            var integrity = game.Mods.Integrity;
            var sample = game.Mods.InstalledMods.Single(row => row.ModId == "cryostation-sample");

            async Task VerifyAsync()
            {
                sample.VerifyCommand.Execute(null);
                await HeadlessInput.WaitUntilAsync(() => integrity.HasReport);
            }

            async Task RepairAsync()
            {
                verification.ModReport = VerificationReports.Damaged(2, missing, VerificationReports.MissingFolder("SampleMod/config"));
                await VerifyAsync();
                integrity.RequestRepairCommand.Execute(null);
                integrity.ConfirmRepairCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
            }

            Control focus = Assert.IsType<Border>(view.FindControl<Border>("ModIntegrityPanel"));
            switch (shot)
            {
                case "overview-verify-intact":
                    await VerifyAsync();
                    break;
                case "overview-verify-damaged":
                    // Missing and changed files, a long path, and the longest repair explanation.
                    verification.ModReport = VerificationReports.Damaged(
                        1, missing, changed, changedLong, VerificationReports.MissingFolder("SampleMod/config"));
                    repair.Offer = new ModRepairOffer(ModRepairAvailability.BlockedByChangedFiles, "1.0.0", true, [changedLong, changed]);
                    await VerifyAsync();
                    break;
                case "overview-repair-confirm":
                    // The longest confirmation: the package still has to be downloaded.
                    verification.ModReport = VerificationReports.Damaged(2, missing, VerificationReports.MissingFolder("SampleMod/config"));
                    repair.Offer = new ModRepairOffer(ModRepairAvailability.Available, "1.0.0", false, []);
                    await VerifyAsync();
                    integrity.RequestRepairCommand.Execute(null);
                    break;
                case "overview-repair-progress":
                    repair.Gate = new TaskCompletionSource();
                    await RepairAsync();
                    Assert.True(integrity.IsRepairing);
                    break;
                case "overview-repair-done":
                    await RepairAsync();
                    await HeadlessInput.WaitUntilAsync(() => !integrity.IsBusy);
                    break;
                case "overview-repair-rolled-back":
                case "overview-repair-recovery-required":
                    // One transaction (ADR 0013): undone, with the mod installed as before, or waiting for "Recover now".
                    repair.Result = () => new ModRepairResult(
                        ModRepairOutcome.RepairFailed,
                        ModRepairAvailability.Available,
                        VerificationReports.Damaged(2, missing),
                        shot == "overview-repair-rolled-back"
                            ? new InstallationResult(InstallationOutcome.RolledBack, "The operation failed and every change was rolled back.")
                            : new InstallationResult(InstallationOutcome.RecoveryRequired, "The operation failed and could not be fully rolled back."),
                        null,
                        []);
                    await RepairAsync();
                    await HeadlessInput.WaitUntilAsync(() => !integrity.IsBusy);
                    break;
                default:
                    verification.LoaderReport = new InstallationVerificationReport(
                        VerificationStatus.Damaged,
                        "5.4.23.6",
                        null,
                        new VerificationCounts(12, 1, 1, 0),
                        VerificationCounts.None,
                        new VerificationCounts(1, 0, 1, 0),
                        [
                            VerificationReports.MissingFile("BepInEx/core/BepInEx.Preloader.dll"),
                            new VerificationFinding(VerifiedItemKind.OriginalBackup, "doorstop_config.ini", VerifiedItemState.Missing, VerificationDetail.None),
                            VerificationReports.ChangedFile("winhttp.dll")
                        ]);
                    overview.BepInExLoader.VerifyFilesCommand.Execute(null);
                    await HeadlessInput.WaitUntilAsync(() => overview.BepInExLoader.HasVerificationReport);
                    focus = Assert.IsType<ContentControl>(view.FindControl<ContentControl>("LoaderVerificationReport"));
                    break;
            }

            Dispatcher.UIThread.RunJobs();
            Assert.True(focus.IsEffectivelyVisible);
            // Twice: the first pass can run before a result that has just appeared is measured.
            focus.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            focus.BringIntoView();
            Dispatcher.UIThread.RunJobs();

            var name = $"shell-{shot}-{width}x{height}";
            var frame = VisualCatalog.Capture(window, name);

            AssertCompleteFrame(frame, width, height, minimumColors: 2000);
            // Nothing in the panel, in the installed-mod rows or in the loader panel leaves the window sideways.
            var rows = Assert.IsType<ItemsControl>(view.FindControl<ItemsControl>("InstalledModRows"));
            var loaderButton = HeadlessInput.ByAutomationId<Button>(window, "VerifyBepInExLoaderButton");
            foreach (var control in focus.GetVisualDescendants().Concat(rows.GetVisualDescendants()).OfType<Control>()
                .Where(control => control is TextBlock or Button or InfoBar or StatusBadge)
                .Where(control => control.IsEffectivelyVisible)
                .Prepend(loaderButton)
                .Prepend(focus))
            {
                var origin = control.TranslatePoint(default, window)!.Value;
                Assert.True(
                    origin.X >= 0 && origin.X + control.Bounds.Width <= width + 0.5,
                    $"{control.GetType().Name} '{control.Name}' leaves the {width} px frame in {shot}.");
            }

            // A text that wraps is given its full height: no line is cut off inside the panel.
            foreach (var text in focus.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible))
            {
                Assert.True(
                    text.Bounds.Height + 0.5 >= text.DesiredSize.Height - text.Margin.Top - text.Margin.Bottom,
                    $"A text is cut off in {shot} at {width} px: '{text.Text}'.");
            }

            var top = focus.TranslatePoint(default, window)!.Value.Y;
            Assert.InRange(top, 0, height - 40);
        }
        finally
        {
            repair.Gate?.TrySetResult();
            await HeadlessInput.WaitUntilAsync(
                () => !viewModel.Games.Single(candidate => candidate.Id == "inscryption").Mods.Integrity.IsBusy);
            window.Close();
        }
    }

    public static TheoryData<int, string> RecordsUnavailableShots()
    {
        var data = new TheoryData<int, string>();
        foreach (var width in VisualCatalog.Widths)
        {
            data.Add(VisualCatalog.Row(width, "overview-records-unavailable"));
        }

        return data;
    }

    /// <summary>
    /// A game overview whose ownership records cannot be read: the Installed Mods card shows the
    /// "Installation records unavailable" state and the counts say "Mods unknown", never "No mods
    /// installed". Like the other feature shots it has no stored baseline until the owner has
    /// reviewed it: rendered and checked, not compared.
    /// </summary>
    [AvaloniaTheory]
    [MemberData(nameof(RecordsUnavailableShots))]
    public async Task RecordsUnavailableOverviewRendersCompleteOpaqueFrames(int width, string shot)
    {
        // A fixed, neutral folder: no user path appears in a frame.
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(@"C:\CatalogueGames\Inscryption", @"C:\CatalogueGames\Skul"),
            installedMods: new RecordedInstalledMods(new InstalledModsSnapshot([], IsDevelopmentPreview: false, IsAvailable: false)),
            installation: new HeldInstallationService(),
            loaderService: new ScriptedLoaderService(BepInExLoaderState.Unavailable));
        var height = HeightFor(width);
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
            Assert.True(game.Mods.ShowRecordsUnavailable);
            Assert.False(game.Mods.ShowNoInstalledMods);

            var focus = view.GetVisualDescendants().OfType<EmptyState>()
                .Single(state => AutomationProperties.GetAutomationId(state) == "InstalledModsRecordsUnavailableState");
            var empty = view.GetVisualDescendants().OfType<EmptyState>()
                .Single(state => AutomationProperties.GetAutomationId(state) == "InstalledModsEmptyState");
            // The counts caption in the Installed Mods section header (the hero repeats the text).
            var counts = view.GetVisualDescendants().OfType<TextBlock>()
                .Single(text => text.IsEffectivelyVisible && text.Text == AppStrings.ModCountUnknown
                    && text.Parent is Grid header && header.Classes.Contains("sectionheader")
                    && header.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == AppStrings.InstalledModsSection));
            Dispatcher.UIThread.RunJobs();
            Assert.True(focus.IsEffectivelyVisible);
            Assert.False(empty.IsEffectivelyVisible);
            // Twice: the first pass can run before the overview's columns are measured.
            focus.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            focus.BringIntoView();
            Dispatcher.UIThread.RunJobs();

            var name = $"shell-{shot}-{width}x{height}";
            var frame = VisualCatalog.Capture(window, name);

            AssertCompleteFrame(frame, width, height, minimumColors: 2000);
            // The empty state, its texts and the counts caption stay inside the window sideways.
            foreach (var control in focus.GetVisualDescendants().OfType<Control>()
                .Where(control => control is TextBlock && control.IsEffectivelyVisible)
                .Prepend(counts)
                .Prepend(focus))
            {
                var origin = control.TranslatePoint(default, window)!.Value;
                Assert.True(
                    origin.X >= 0 && origin.X + control.Bounds.Width <= width + 0.5,
                    $"{control.GetType().Name} '{control.Name}' leaves the {width} px frame in {shot}.");
            }

            // A text that wraps is given its full height: no line of the explanation is cut off.
            foreach (var text in focus.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible))
            {
                Assert.True(
                    text.Bounds.Height + 0.5 >= text.DesiredSize.Height - text.Margin.Top - text.Margin.Bottom,
                    $"A text is cut off in {shot} at {width} px: '{text.Text}'.");
            }

            var top = focus.TranslatePoint(default, window)!.Value.Y;
            Assert.InRange(top, 0, height - 40);
        }
        finally
        {
            window.Close();
        }
    }

    internal static int HeightFor(int width) => width switch
    {
        >= 1280 => 800,
        >= 1000 => 700,
        _ => 540
    };

    private static Type Navigate(MainWindowViewModel viewModel, string shot)
    {
        if (shot == "overview")
        {
            viewModel.SelectedGame = viewModel.Games[0];
            return typeof(GameOverviewView);
        }

        var page = viewModel.Pages.Single(candidate => candidate.Id == shot);
        viewModel.SelectedPage = page;
        return shot switch
        {
            "library" => typeof(LibraryView),
            "browse" => typeof(BrowseModsView),
            "downloads" => typeof(DownloadsView),
            "installed" => typeof(InstalledModsView),
            "settings" => typeof(SettingsView),
            _ => throw new ArgumentOutOfRangeException(nameof(shot), shot, null)
        };
    }

    internal static void AssertCompleteFrame(RenderedFrame frame, int width, int height, int minimumColors)
    {
        Assert.Equal(new PixelSize(width, height), frame.Size);
        var whole = new PixelRect(frame.Size);
        Assert.Equal(0, frame.CountNonOpaque(whole));
        var colors = frame.CountDistinctColors(whole);
        Assert.True(colors >= minimumColors, $"Only {colors} distinct colors; the frame looks blank or half drawn.");
    }
}

/// <summary>Every <see cref="StatusBadge"/>, <see cref="InfoBar"/> and <see cref="EmptyState"/> variant on one canvas.</summary>
internal sealed class StatusControlsSheet
{
    private StatusControlsSheet(Control root, List<StatusBadge> badges, List<InfoBar> infoBars, List<EmptyState> emptyStates)
    {
        Root = root;
        Badges = badges;
        InfoBars = infoBars;
        EmptyStates = emptyStates;
    }

    public Control Root { get; }

    public IReadOnlyList<StatusBadge> Badges { get; }

    public IReadOnlyList<InfoBar> InfoBars { get; }

    public IReadOnlyList<EmptyState> EmptyStates { get; }

    public static StatusControlsSheet Create()
    {
        var badges = new List<StatusBadge>();
        var infoBars = new List<InfoBar>();
        var emptyStates = new List<EmptyState>();
        var tones = Enum.GetValues<StatusTone>();

        WrapPanel BadgeRow(bool pill)
        {
            var row = new WrapPanel { ItemSpacing = 16, LineSpacing = 10 };
            foreach (var tone in tones)
            {
                var badge = new StatusBadge { Name = $"{(pill ? "Pill" : "Dot")}{tone}", Text = tone.ToString(), Tone = tone };
                if (pill)
                {
                    badge.Classes.Add("pill");
                }

                badges.Add(badge);
                row.Children.Add(badge);
            }

            return row;
        }

        // Long labels inside a narrow slot, as in a details row trailing column.
        var narrow = new StackPanel { Spacing = 8 };
        foreach (var pill in new[] { false, true })
        {
            var badge = new StatusBadge
            {
                Name = pill ? "LongPill" : "LongDot",
                Text = "Unverifiable compatibility with this game version",
                Tone = StatusTone.Warning,
                Width = 180,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            if (pill)
            {
                badge.Classes.Add("pill");
            }

            badges.Add(badge);
            narrow.Children.Add(badge);
        }

        var bars = new StackPanel { Spacing = 12 };
        foreach (var tone in tones.Where(tone => tone != StatusTone.Accent))
        {
            var bar = new InfoBar
            {
                Name = $"Bar{tone}",
                Severity = tone,
                Title = $"{tone} title",
                Message = "A short supporting message that explains what happened and what to do next."
            };
            infoBars.Add(bar);
            bars.Children.Add(bar);
        }

        var untitled = new InfoBar
        {
            Name = "BarUntitledLong",
            Severity = StatusTone.Warning,
            Message = string.Join(' ', Enumerable.Repeat("A long untitled warning message wraps across several lines without clipping.", 3))
        };
        infoBars.Add(untitled);
        bars.Children.Add(untitled);

        var pageEmpty = new EmptyState
        {
            Name = "EmptyPage",
            Title = "No mods installed yet",
            Description = "Browse the catalog to find mods for your games. Installed mods appear here.",
            Content = Themed(new Button { Content = "Browse mods" }, "Button.Primary")
        };
        pageEmpty.Bind(EmptyState.IconProperty, pageEmpty.GetResourceObservable("Icon.Download"));
        var compactEmpty = new EmptyState
        {
            Name = "EmptyCompact",
            Classes = { "compact" },
            Title = "Nothing here",
            Description = "A compact empty state without an action."
        };
        compactEmpty.Bind(EmptyState.IconProperty, compactEmpty.GetResourceObservable("Icon.Search"));
        var inlineEmpty = new EmptyState
        {
            Name = "EmptyInline",
            Classes = { "inline" },
            Title = "No dependencies",
            Description = "This mod does not require other mods.",
            Content = Themed(new Button { Content = "Refresh" }, "Button.Secondary")
        };
        inlineEmpty.Bind(EmptyState.IconProperty, inlineEmpty.GetResourceObservable("Icon.Library"));
        emptyStates.AddRange([pageEmpty, compactEmpty, inlineEmpty]);

        var panel = new Border
        {
            Classes = { "panel" },
            Padding = new Thickness(24),
            Child = new StackPanel
            {
                Spacing = 20,
                Children =
                {
                    Label("Inside a glass panel"),
                    BadgeRow(pill: false),
                    BadgeRow(pill: true),
                    narrow,
                    inlineEmpty
                }
            }
        };

        var content = new StackPanel
        {
            Margin = new Thickness(32),
            Spacing = 20,
            Children =
            {
                Label("Status badges on the canvas"),
                BadgeRow(pill: false),
                BadgeRow(pill: true),
                panel,
                Label("Info bars"),
                bars,
                Label("Empty states"),
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,*"),
                    Children = { pageEmpty, WithColumn(compactEmpty, 1) }
                }
            }
        };

        var root = new Border { Child = content };
        root.Bind(Border.BackgroundProperty, root.GetResourceObservable("Brush.Canvas"));
        return new StatusControlsSheet(root, badges, infoBars, emptyStates);
    }

    private static TextBlock Label(string text) => new() { Text = text.ToUpper(CultureInfo.InvariantCulture), Classes = { "overline" } };

    private static Button Themed(Button button, string theme)
    {
        button.Bind(StyledElement.ThemeProperty, button.GetResourceObservable(theme));
        return button;
    }

    private static Control WithColumn(Control control, int column)
    {
        Grid.SetColumn(control, column);
        return control;
    }
}

/// <summary>Opt-in PNG output for the visual catalogue.</summary>
internal static class VisualCatalog
{
    public const string EnableVariable = "CRYOSTATION_VISUAL_CATALOG";
    public const string LabelVariable = "CRYOSTATION_VISUAL_CATALOG_LABEL";

    private static readonly Lazy<string> RunDirectory = new(CreateRunDirectory, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The trait that keeps a row out of the routine run (<c>--filter "Category!=Slow"</c>).</summary>
    public const string SlowTraitName = "Category";
    public const string SlowTraitValue = "Slow";

    /// <summary>The width every catalogue screen renders at in the routine run (1280 x 800).</summary>
    public const int RoutineWidth = 1280;

    /// <summary>
    /// The catalogue widths. The full suite (and CI, and the compare run) renders and checks all
    /// of them; the routine run only <see cref="RoutineWidth"/>.
    /// </summary>
    public static IReadOnlyList<int> Widths { get; } = [RoutineWidth, 1000, 760];

    public static bool IsEnabled => Environment.GetEnvironmentVariable(EnableVariable) == "1";

    /// <summary>
    /// One catalogue row. Rows at a width other than <see cref="RoutineWidth"/> carry
    /// <c>Category=Slow</c>: same rendering and assertions, only left out of the routine run.
    /// </summary>
    public static TheoryDataRow<int, string> Row(int width, string shot)
    {
        var row = new TheoryDataRow<int, string>(width, shot);
        return width == RoutineWidth ? row : row.WithTrait(SlowTraitName, SlowTraitValue);
    }

    /// <summary>
    /// Settles pending layout and binding work, renders one frame and, when the catalogue is enabled,
    /// saves it as <paramref name="name"/>.png.
    /// </summary>
    public static RenderedFrame Capture(TopLevel topLevel, string name)
    {
        Settle(topLevel);
        if (IsEnabled)
        {
            using var bitmap = topLevel.CaptureRenderedFrame()
                ?? throw new InvalidOperationException("The top level did not render a frame.");
            bitmap.Save(Path.Combine(RunDirectory.Value, name + ".png"), PngBitmapEncoderOptions.Default);
        }

        return RenderedFrame.Capture(topLevel);
    }

    /// <summary>
    /// Brings the top level to its final, animation-free state before a capture.
    /// </summary>
    /// <remarks>
    /// The headless render timer feeds animations wall-clock time (a <see cref="Stopwatch"/>), so
    /// a frame rendered right after a state change shows whatever fraction of a transition has
    /// elapsed by then. Navigation swaps the shell's <see cref="TransitioningContentControl"/> page
    /// with a cross-fade, and a single render can catch the old page still fading out (seen in
    /// <c>shell-downloads-760x540</c>, 2026-12-07). This method therefore
    /// <list type="number">
    /// <item>pumps the dispatcher and render timer until every page host has finished its page
    /// transition (exactly one presenter visible at full opacity, the old one emptied), and</item>
    /// <item>then keeps ticking for the longest <see cref="TransitionBase.Delay"/> +
    /// <see cref="TransitionBase.Duration"/> declared anywhere in the tree, so property transitions
    /// started by the same state change (for example the detail scrim's fade) have reached their
    /// end values.</item>
    /// </list>
    /// The result does not depend on test order, machine speed or whether PNGs are written.
    /// </remarks>
    public static void Settle(TopLevel topLevel)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            Pump();
            var busy = topLevel.GetVisualDescendants().OfType<TransitioningContentControl>()
                .FirstOrDefault(host => !IsPageTransitionSettled(host));
            if (busy is null)
            {
                break;
            }

            if (clock.Elapsed > SettleTimeout)
            {
                throw new TimeoutException(
                    $"Page host '{busy.Name}' did not finish its page transition within {SettleTimeout.TotalSeconds} s.");
            }

            Thread.Sleep(FrameInterval);
        }

        var quiet = LongestDeclaredTransition(topLevel) + QuietMargin;
        var quietClock = Stopwatch.StartNew();
        while (quietClock.Elapsed < quiet)
        {
            Thread.Sleep(FrameInterval);
            Pump();
        }

        Pump();
    }

    private static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan QuietMargin = TimeSpan.FromMilliseconds(50);

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// A finished page transition leaves one visible presenter at full opacity; the other one is
    /// hidden with no content (<c>TransitioningContentControl.HideOldPresenter</c>).
    /// </summary>
    private static bool IsPageTransitionSettled(TransitioningContentControl host)
    {
        var presenters = host.GetVisualDescendants().OfType<ContentPresenter>()
            .Where(presenter => ReferenceEquals(presenter.TemplatedParent, host))
            .ToList();
        var visible = presenters.Where(presenter => presenter.IsVisible).ToList();
        return visible.Count == 1
            && visible[0].Opacity >= 1
            && ReferenceEquals(visible[0].Content, host.Content)
            && presenters.Where(presenter => !presenter.IsVisible).All(presenter => presenter.Content is null);
    }

    private static TimeSpan LongestDeclaredTransition(TopLevel topLevel)
    {
        var longest = TimeSpan.Zero;
        foreach (var visual in topLevel.GetVisualDescendants().Prepend(topLevel))
        {
            if (visual.Transitions is not { Count: > 0 } transitions)
            {
                continue;
            }

            foreach (var transition in transitions.OfType<TransitionBase>())
            {
                var total = transition.Delay + transition.Duration;
                if (total > longest)
                {
                    longest = total;
                }
            }
        }

        return longest;
    }

    private static string CreateRunDirectory()
    {
        var root = FindRepositoryRoot();
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var label = Environment.GetEnvironmentVariable(LabelVariable);
        if (!string.IsNullOrWhiteSpace(label))
        {
            if (label.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-'))
            {
                throw new InvalidOperationException($"{LabelVariable} may contain only ASCII letters, digits and '-'.");
            }

            stamp += "-" + label;
        }

        var directory = Path.Combine(root, ".claude", "visual", "catalog", stamp);
        Directory.CreateDirectory(directory);
        return directory;
    }

    internal static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "UniversalModLauncher.sln")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("The repository root (UniversalModLauncher.sln) was not found above the test output.");
    }
}
