using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Controls;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// ADR 0015 phase 3: the install confirmation with the preloader patcher notice and the O6 line,
/// each patcher conflict, the version floor refusal, and a Verify report with patcher findings;
/// since q91 also the separate root label column (q78 L3) with right-to-left and escaped names,
/// in a Verify report and in the conflict rows of mod details.
/// Like the other feature shots they have no stored baseline until the owner has reviewed them:
/// rendered and checked, not compared. Every service is scripted; nothing is installed.
/// </summary>
public sealed class VisualCatalogPatcherTests
{
    private static readonly string[] DetailsStates =
    [
        "details-patcher-confirm", "details-patcher-conflict-unmanaged-folder",
        "details-patcher-conflict-duplicate-elsewhere", "details-patcher-version-floor",
        "details-patcher-conflict-rtl-escaped"
    ];

    private static readonly string[] VerifyStates = ["overview-verify-patcher", "overview-verify-patcher-rtl-escaped"];

    // q91: names that exercise the separate root label (q78 L3): right-to-left segments, a
    // RIGHT-TO-LEFT OVERRIDE (U+202E) and a fullwidth colon (U+FF1A) that imitates a label, and a
    // long path that has to wrap at 760 px. All are escaped and isolated by InstallationPathTexts.
    private const string RtlPatcher = "patchers/cryostation-sample/\u05D0\u05D1/\u05D2\u05D3.Preloader.dll";
    private const string OverridePatcher = "patchers/cryostation-sample/Sample\u202Elld.exe.Preloader.dll";
    private const string LookAlikeLabel = "patchers/cryostation-sample/Plugin\uFF1Afake.dll";
    private const string RtlPlugin = "SampleMod/\u05DE\u05D5\u05D3/Sample.dll";
    private const string LongPatcher = "patchers/cryostation-sample/a-folder-name-long-enough-to-wrap-in-the-narrow-window/Sample.Preloader.Helpers.Extra.dll";

    public static TheoryData<int, string> Shots()
    {
        var data = new TheoryData<int, string>();
        foreach (var width in VisualCatalog.Widths)
        {
            foreach (var shot in DetailsStates.Concat(VerifyStates))
            {
                data.Add(VisualCatalog.Row(width, shot));
            }
        }

        return data;
    }

    [AvaloniaTheory]
    [MemberData(nameof(Shots))]
    public async Task StatesRenderCompleteOpaqueFrames(int width, string shot)
    {
        if (VerifyStates.Contains(shot))
        {
            await VerifyReportAsync(width, shot);
            return;
        }

        var installation = new HeldInstallationService
        {
            CheckResult = shot switch
            {
                "details-patcher-confirm" => ModStatusUiTests.PatcherCheck(1, 2),
                "details-patcher-conflict-unmanaged-folder" => Conflict(
                    new InstallationConflict("patchers/fixture-inscryption-sample", InstallationConflictKind.UnmanagedPatcherFolder, null, null, InstallationPathBase.BepInEx)),
                "details-patcher-conflict-duplicate-elsewhere" => Conflict(
                    new InstallationConflict("patchers/Skul4PlayerCoop/Skul4PlayerCoop.Preloader.dll", InstallationConflictKind.DuplicatePatcherElsewhere, null, null, InstallationPathBase.BepInEx),
                    new InstallationConflict("patchers/an-older-manual-copy-of-the-same-mod/with/a/deeper/folder/Skul4PlayerCoop.Preloader.dll", InstallationConflictKind.DuplicatePatcherElsewhere, null, null, InstallationPathBase.BepInEx)),
                "details-patcher-conflict-rtl-escaped" => Conflict(
                    new InstallationConflict(RtlPatcher, InstallationConflictKind.DuplicatePatcherElsewhere, null, null, InstallationPathBase.BepInEx),
                    new InstallationConflict(OverridePatcher, InstallationConflictKind.DuplicatePatcherElsewhere, null, null, InstallationPathBase.BepInEx),
                    new InstallationConflict(RtlPlugin, InstallationConflictKind.ModifiedOwnedFile, null, "cryostation-sample")),
                _ => new InstallationResult(InstallationOutcome.Rejected, "This mod needs BepInEx 5.4.21 or newer for its preloader patcher.")
            }
        };
        var height = VisualCatalogTests.HeightFor(width);
        Window window = null!;
        var (viewModel, details) = ModStatusUiTests.OpenSignedDetails(installation, shell =>
        {
            window = new MainWindow(shell) { Width = width, Height = height };
            window.Show();
        });
        using var _ = viewModel;
        try
        {
            Dispatcher.UIThread.RunJobs();
            await HeadlessInput.WaitUntilAsync(() => window.GetVisualDescendants().OfType<ModDetailsView>().Any());
            var view = window.GetVisualDescendants().OfType<ModDetailsView>().Single();
            details.RequestInstallCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            if (shot == "details-patcher-confirm")
            {
                Assert.True(details.HasPreloaderPatcherNotice);
                Assert.True(details.HasUnmanagedPatcherNote);
            }
            else
            {
                Assert.False(details.IsConfirmingInstall);
                Assert.True(details.HasInstallationResult);
            }

            if (shot == "details-patcher-conflict-rtl-escaped")
            {
                // The label is its own element; the override is shown escaped, never applied.
                Assert.Equal(
                    ["Preloader patcher:", "Preloader patcher:", "Plugin:"],
                    details.InstallationConflicts.Select(row => row.RootLabel));
                Assert.Contains(details.InstallationConflicts, row => row.Path.Contains("<U+202E>", StringComparison.Ordinal));
                Assert.DoesNotContain(details.InstallationConflicts, row => row.Path.Contains('\u202E'));
            }

            Control focus = Assert.IsType<Border>(view.FindControl<Border>("ModDetailsInstallPanel"));
            await CaptureAndCheckAsync(window, focus, width, height, shot);
        }
        finally
        {
            window.Close();
        }
    }

    private static InstallationResult Conflict(params InstallationConflict[] conflicts) =>
        new(
            InstallationOutcome.Conflict,
            "The operation would affect files that the launcher cannot prove it owns. Nothing was changed.",
            null,
            conflicts)
        {
            PreloaderPatcherFiles = 1
        };

    private static async Task VerifyReportAsync(int width, string shot)
    {
        var rtlEscaped = shot == "overview-verify-patcher-rtl-escaped";
        var verification = new ScriptedVerificationService
        {
            ModReport = rtlEscaped
                ? VerificationReports.Damaged(
                    2,
                    VerificationReports.MissingFile(RtlPlugin),
                    new VerificationFinding(VerifiedItemKind.File, RtlPatcher, VerifiedItemState.Missing, VerificationDetail.None, InstallationPathBase.BepInEx),
                    new VerificationFinding(VerifiedItemKind.File, OverridePatcher, VerifiedItemState.Modified, VerificationDetail.ContentChanged, InstallationPathBase.BepInEx),
                    new VerificationFinding(VerifiedItemKind.File, LookAlikeLabel, VerifiedItemState.Unexpected, VerificationDetail.None, InstallationPathBase.BepInEx),
                    new VerificationFinding(VerifiedItemKind.File, LongPatcher, VerifiedItemState.Modified, VerificationDetail.ContentChanged, InstallationPathBase.BepInEx))
                : VerificationReports.Damaged(
                    3,
                    VerificationReports.MissingFile("SampleMod/Sample.dll"),
                    new VerificationFinding(VerifiedItemKind.File, "patchers/cryostation-sample/Sample.Preloader.dll", VerifiedItemState.Missing, VerificationDetail.None, InstallationPathBase.BepInEx),
                    new VerificationFinding(VerifiedItemKind.File, "patchers/cryostation-sample/Sample.Preloader.Helpers.dll", VerifiedItemState.Modified, VerificationDetail.ContentChanged, InstallationPathBase.BepInEx),
                    new VerificationFinding(VerifiedItemKind.CreatedFolder, "patchers/cryostation-sample", VerifiedItemState.Unexpected, VerificationDetail.Link, InstallationPathBase.BepInEx))
        };
        var repair = new ScriptedRepairService
        {
            Offer = new ModRepairOffer(ModRepairAvailability.Available, "1.0.0", true, [])
        };
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(@"C:\CatalogueGames\Inscryption", @"C:\CatalogueGames\Skul"),
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: new HeldInstallationService(),
            loaderService: new ScriptedLoaderService(BepInExLoaderState.InstalledByCryostation),
            verification: verification,
            modRepair: repair);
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
            var sample = game.Mods.InstalledMods.Single(row => row.ModId == "cryostation-sample");
            sample.VerifyCommand.Execute(null);
            await HeadlessInput.WaitUntilAsync(() => game.Mods.Integrity.HasReport);
            var findings = game.Mods.Integrity.Report!.Findings;
            if (rtlEscaped)
            {
                Assert.Equal(
                    ["Plugin:", "Preloader patcher:", "Preloader patcher:", "Preloader patcher:", "Preloader patcher:"],
                    findings.Select(row => row.RootLabel));
                Assert.Contains(findings, row => row.Path.Contains("<U+202E>", StringComparison.Ordinal));
                Assert.Contains(findings, row => row.Path.Contains("Plugin<U+FF1A>fake.dll", StringComparison.Ordinal));
                Assert.DoesNotContain(findings, row => row.Path.Contains('\u202e') || row.Path.Contains('\uff1a'));
            }
            else
            {
                Assert.Contains(
                    findings,
                    row => row.RootLabel == "Preloader patcher:" && row.Path == "\u2066patchers/cryostation-sample/Sample.Preloader.dll\u2069");
            }

            Control focus = Assert.IsType<Border>(view.FindControl<Border>("ModIntegrityPanel"));
            await CaptureAndCheckAsync(window, focus, width, height, shot);
        }
        finally
        {
            window.Close();
        }
    }

    private static Task CaptureAndCheckAsync(Window window, Control focus, int width, int height, string shot)
    {
        Dispatcher.UIThread.RunJobs();
        Assert.True(focus.IsEffectivelyVisible);
        // Twice: the first pass can run before a result that has just appeared is measured.
        focus.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        focus.BringIntoView();
        Dispatcher.UIThread.RunJobs();

        var frame = VisualCatalog.Capture(window, $"shell-{shot}-{width}x{height}");

        VisualCatalogTests.AssertCompleteFrame(frame, width, height, minimumColors: 2000);
        foreach (var control in focus.GetVisualDescendants().OfType<Control>()
            .Where(control => control is TextBlock or Button or InfoBar or StatusBadge)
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

        var top = focus.TranslatePoint(default, window)!.Value.Y;
        Assert.InRange(top, 0, height - 40);
        return Task.CompletedTask;
    }
}
