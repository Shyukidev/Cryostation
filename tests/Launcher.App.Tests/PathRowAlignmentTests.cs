using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Core.Installations;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// q92 (q91 decision 1): the path column of the Verify rows and of the conflict rows on mod details
/// is shared by every row of the list, so "Plugin:" and "Preloader patcher:" paths start at the
/// same x; a row without a label (the loader's) starts at the left edge of the list.
/// </summary>
public sealed class PathRowAlignmentTests
{
    private const string RootPath = @"C:\Games\Inscryption";

    [AvaloniaFact]
    public async Task TheModVerifyRowsShareOnePathColumn()
    {
        var verification = new ScriptedVerificationService
        {
            ModReport = VerificationReports.Damaged(
                2,
                VerificationReports.MissingFile("SampleMod/Sample.dll"),
                new VerificationFinding(VerifiedItemKind.File, "patchers/cryostation-sample/Sample.Preloader.dll", VerifiedItemState.Missing, VerificationDetail.None, InstallationPathBase.BepInEx))
        };
        var (window, viewModel) = Open(verification);
        using var _ = viewModel;
        try
        {
            var game = viewModel.Games.Single(candidate => candidate.Id == "inscryption");
            var view = await OverviewAsync(window, viewModel, game);
            game.Mods.InstalledMods.Single(row => row.ModId == "cryostation-sample").VerifyCommand.Execute(null);
            await HeadlessInput.WaitUntilAsync(() => game.Mods.Integrity.HasReport);
            Dispatcher.UIThread.RunJobs();

            var rows = Rows(view.FindControl<ContentControl>("ModVerificationReport")!, "VerificationFindings");

            Assert.Equal(["Plugin:", "Preloader patcher:"], rows.Select(row => row.Label!.Text).Order(StringComparer.Ordinal));
            Assert.All(rows, row => Assert.True(row.Label!.IsEffectivelyVisible));
            // The shorter label's path starts where the longer label's path starts.
            var widest = rows.Max(row => row.Label!.Bounds.Width + row.Label.Margin.Right);
            Assert.All(rows, row => Assert.Equal(widest, row.PathX, 1));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ALoaderRowWithoutALabelStartsAtTheLeftEdgeBesideLabelledRows()
    {
        var verification = new ScriptedVerificationService
        {
            LoaderReport = VerificationReports.Damaged(
                12,
                VerificationReports.MissingFile("BepInEx/core/BepInEx.Preloader.dll"),
                new VerificationFinding(VerifiedItemKind.File, "patchers/cryostation-sample/Sample.Preloader.dll", VerifiedItemState.Missing, VerificationDetail.None, InstallationPathBase.BepInEx),
                VerificationReports.ChangedFile("winhttp.dll"))
        };
        var (window, viewModel) = Open(verification);
        using var _ = viewModel;
        try
        {
            var game = viewModel.Games.Single(candidate => candidate.Id == "inscryption");
            var view = await OverviewAsync(window, viewModel, game);
            var overview = Assert.IsType<GameOverviewViewModel>(viewModel.CurrentScreen);
            overview.BepInExLoader.VerifyFilesCommand.Execute(null);
            await HeadlessInput.WaitUntilAsync(() => overview.BepInExLoader.HasVerificationReport);
            Dispatcher.UIThread.RunJobs();

            var rows = Rows(view.FindControl<ContentControl>("LoaderVerificationReport")!, "VerificationFindings");

            var unlabelled = rows.Where(row => !row.Label!.IsEffectivelyVisible).ToList();
            var labelled = Assert.Single(rows, row => row.Label!.IsEffectivelyVisible);
            Assert.Equal(2, unlabelled.Count);
            Assert.All(unlabelled, row => Assert.Equal(0, row.PathX, 1));
            Assert.Equal("Preloader patcher:", labelled.Label!.Text);
            Assert.Equal(labelled.Label.Bounds.Width + labelled.Label.Margin.Right, labelled.PathX, 1);
            Assert.True(labelled.PathX > 0);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task TheConflictRowsOnModDetailsShareOnePathColumn()
    {
        var installation = new HeldInstallationService
        {
            CheckResult = new InstallationResult(
                InstallationOutcome.Conflict,
                "The operation would affect files that the launcher cannot prove it owns. Nothing was changed.",
                null,
                [
                    new InstallationConflict("patchers/Other/Sample.Preloader.dll", InstallationConflictKind.DuplicatePatcherElsewhere, null, null, InstallationPathBase.BepInEx),
                    new InstallationConflict("SampleMod/Sample.dll", InstallationConflictKind.UnmanagedFile, null, "cryostation-sample")
                ])
            {
                PreloaderPatcherFiles = 1
            }
        };
        Window window = null!;
        var (viewModel, details) = ModStatusUiTests.OpenSignedDetails(installation, shell =>
        {
            window = new MainWindow(shell) { Width = 1280, Height = 800 };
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

            var rows = Rows(view, "ModDetailsInstallationConflicts");

            Assert.Equal(["Plugin:", "Preloader patcher:"], rows.Select(row => row.Label!.Text).Order(StringComparer.Ordinal));
            var widest = rows.Max(row => row.Label!.Bounds.Width + row.Label.Margin.Right);
            Assert.All(rows, row => Assert.Equal(widest, row.PathX, 1));
        }
        finally
        {
            window.Close();
        }
    }

    private static (Window Window, MainWindowViewModel ViewModel) Open(ScriptedVerificationService verification)
    {
        var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new RegisteredGameLibrarySource(RootPath, RootPath + "-skul"),
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: new HeldInstallationService(),
            loaderService: new ScriptedLoaderService(BepInExLoaderState.InstalledByCryostation),
            verification: verification,
            modRepair: new ScriptedRepairService());
        var window = new MainWindow(viewModel) { Width = 1280, Height = 800 };
        window.Show();
        return (window, viewModel);
    }

    private static async Task<GameOverviewView> OverviewAsync(Window window, MainWindowViewModel viewModel, GameViewModel game)
    {
        viewModel.SelectedGame = game;
        Dispatcher.UIThread.RunJobs();
        var overview = Assert.IsType<GameOverviewViewModel>(viewModel.CurrentScreen);
        await HeadlessInput.WaitUntilAsync(() => !overview.BepInExLoader.IsBusy);
        return Assert.Single(window.GetVisualDescendants().OfType<GameOverviewView>());
    }

    /// <summary>Each row's label and the x of its path relative to the list.</summary>
    private static List<(TextBlock? Label, double PathX)> Rows(Visual container, string automationId)
    {
        var list = container.GetVisualDescendants().OfType<ItemsControl>()
            .Single(items => AutomationProperties.GetAutomationId(items) == automationId);
        Assert.True(Grid.GetIsSharedSizeScope(list));
        var rows = list.GetVisualDescendants().OfType<Grid>()
            .Where(grid => grid.DataContext is VerificationFindingRow && grid.Parent is ContentPresenter)
            .Select(grid =>
            {
                var texts = grid.Children.OfType<TextBlock>().ToList();
                Assert.Equal(2, texts.Count);
                var path = texts[1];
                Assert.Equal(((VerificationFindingRow)grid.DataContext!).Path, path.Text);
                return ((TextBlock?)texts[0], path.TranslatePoint(default, list)!.Value.X);
            })
            .ToList();
        Assert.NotEmpty(rows);
        return rows;
    }
}
