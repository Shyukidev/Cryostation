using Avalonia.Headless.XUnit;
using Launcher.App.Library;
using Launcher.App.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

public sealed class NavigationTests
{
    [AvaloniaFact]
    public void StartsOnLibraryWithFiveDistinctPagesAndCompleteStrings()
    {
        using var viewModel = CreateViewModel();

        Assert.Equal(["library", "browse", "downloads", "installed", "settings"], viewModel.Pages.Select(page => page.Id));
        Assert.Same(viewModel.Pages[0], viewModel.SelectedPage);
        Assert.IsType<LibraryScreenViewModel>(viewModel.CurrentScreen);
        Assert.Null(viewModel.SelectedGame);
        Assert.False(viewModel.IsGameOverviewOpen);
        Assert.All(viewModel.Pages, page =>
        {
            Assert.False(string.IsNullOrWhiteSpace(page.Title));
            Assert.False(string.IsNullOrWhiteSpace(page.Heading));
            Assert.False(string.IsNullOrWhiteSpace(page.Description));
            Assert.False(string.IsNullOrWhiteSpace(page.NextStep));
        });
        Assert.False(string.IsNullOrWhiteSpace(viewModel.AppName));
        Assert.False(string.IsNullOrWhiteSpace(viewModel.LoggingWarning));
    }

    [AvaloniaTheory]
    [InlineData("library", typeof(LibraryScreenViewModel))]
    [InlineData("browse", typeof(BrowseModsScreenViewModel))]
    [InlineData("downloads", typeof(DownloadsScreenViewModel))]
    [InlineData("installed", typeof(InstalledModsScreenViewModel))]
    [InlineData("settings", typeof(SettingsScreenViewModel))]
    public void SelectingEachPageShowsItsScreenAndNotifiesBindings(string pageId, Type screenType)
    {
        using var viewModel = CreateViewModel();
        var target = Assert.Single(viewModel.Pages, page => page.Id == pageId);
        viewModel.SelectedPage = viewModel.Pages.First(page => !ReferenceEquals(page, target));
        var changes = new List<string?>();
        viewModel.PropertyChanged += (_, args) => changes.Add(args.PropertyName);

        viewModel.SelectedPage = target;

        Assert.Same(target, viewModel.SelectedPage);
        Assert.Contains(nameof(MainWindowViewModel.SelectedPage), changes);
        Assert.Contains(nameof(MainWindowViewModel.CurrentScreen), changes);
        Assert.IsType(screenType, viewModel.CurrentScreen);
        Assert.Same(target, Assert.IsAssignableFrom<PageScreenViewModel>(viewModel.CurrentScreen).Page);
    }

    [AvaloniaFact]
    public void LibraryListsTheSupportedGamesWithoutInventingState()
    {
        using var viewModel = CreateViewModel();

        Assert.Equal(["inscryption", "skul", "shadow-tower-abyss"], viewModel.Games.Select(game => game.Id));
        Assert.All(viewModel.Games, game =>
        {
            Assert.False(game.IsInstallationDetected);
            Assert.Equal(0, game.InstalledModCount);
            Assert.False(game.HasInstalledMods);
            Assert.Equal(0, game.UpdateCount);
            Assert.False(game.HasUpdates);
            Assert.False(game.CanLaunch);
            Assert.False(string.IsNullOrWhiteSpace(game.LaunchUnavailableReason));
            Assert.False(string.IsNullOrWhiteSpace(game.InstallationStatus));
            Assert.False(string.IsNullOrWhiteSpace(game.InstallationShortStatus));
            Assert.False(string.IsNullOrWhiteSpace(game.InstalledModsText));
            Assert.False(string.IsNullOrWhiteSpace(game.UpdatesText));
            Assert.Contains(game.Title, game.InstalledModsEmptyDescription, StringComparison.Ordinal);
            Assert.Empty(game.Artwork.Licensed);
        });

        var library = Assert.IsType<LibraryScreenViewModel>(viewModel.CurrentScreen);
        Assert.True(library.HasGames);
        Assert.Equal(0, library.DetectedCount);
        Assert.Equal(0, library.InstalledModCount);
        Assert.Equal(0, library.UpdateCount);
    }

    [AvaloniaFact]
    public void OpeningAGameShowsItsOverviewInsideTheLibrary()
    {
        using var viewModel = CreateViewModel();
        viewModel.SelectedPage = viewModel.Pages[3];
        var game = viewModel.Games[1];
        var changes = new List<string?>();
        viewModel.PropertyChanged += (_, args) => changes.Add(args.PropertyName);

        game.OpenCommand.Execute(null);

        Assert.Same(game, viewModel.SelectedGame);
        Assert.True(viewModel.IsGameOverviewOpen);
        Assert.Same(viewModel.Pages[0], viewModel.SelectedPage);
        var overview = Assert.IsType<GameOverviewViewModel>(viewModel.CurrentScreen);
        Assert.Same(game, overview.Game);
        Assert.Contains(nameof(MainWindowViewModel.SelectedGame), changes);
        Assert.Contains(nameof(MainWindowViewModel.IsGameOverviewOpen), changes);
        Assert.Contains(nameof(MainWindowViewModel.CurrentScreen), changes);
    }

    [AvaloniaFact]
    public void BackReturnsFromTheOverviewToTheLibrary()
    {
        using var viewModel = CreateViewModel();
        viewModel.SelectedGame = viewModel.Games[0];
        var overview = Assert.IsType<GameOverviewViewModel>(viewModel.CurrentScreen);

        Assert.True(overview.BackCommand.CanExecute(null));
        overview.BackCommand.Execute(null);

        Assert.Null(viewModel.SelectedGame);
        Assert.False(viewModel.IsGameOverviewOpen);
        Assert.Same(viewModel.Pages[0], viewModel.SelectedPage);
        Assert.IsType<LibraryScreenViewModel>(viewModel.CurrentScreen);
    }

    [AvaloniaFact]
    public void BrowsingFromAGameOverviewPreservesTheTargetUntilLeavingBrowse()
    {
        using var viewModel = CreateViewModel();
        var game = viewModel.Games.Single(candidate => candidate.Id == "skul");
        game.OpenCommand.Execute(null);
        var overview = Assert.IsType<GameOverviewViewModel>(viewModel.CurrentScreen);

        overview.BrowseModsCommand.Execute(null);

        var browse = Assert.IsType<BrowseModsScreenViewModel>(viewModel.CurrentScreen);
        Assert.Null(viewModel.SelectedGame);
        Assert.Equal("skul", browse.TargetGameId);

        viewModel.SelectedPage = viewModel.Pages[2];

        Assert.Null(browse.TargetGameId);
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ReselectingLibraryClosesTheOverviewAndNotifiesBindings(int gameIndex)
    {
        using var viewModel = CreateViewModel();
        var library = viewModel.CurrentScreen;
        viewModel.Games[gameIndex].OpenCommand.Execute(null);
        var changes = new List<string?>();
        viewModel.PropertyChanged += (_, args) => changes.Add(args.PropertyName);

        viewModel.SelectedPage = viewModel.Pages[0];

        Assert.Null(viewModel.SelectedGame);
        Assert.False(viewModel.IsGameOverviewOpen);
        Assert.Same(viewModel.Pages[0], viewModel.SelectedPage);
        Assert.Same(library, viewModel.CurrentScreen);
        Assert.Contains(nameof(MainWindowViewModel.SelectedGame), changes);
        Assert.Contains(nameof(MainWindowViewModel.IsGameOverviewOpen), changes);
        Assert.Contains(nameof(MainWindowViewModel.CurrentScreen), changes);
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ReselectingAPageWithoutAnOverviewDoesNotChangeTheScreen(int pageIndex)
    {
        using var viewModel = CreateViewModel();
        viewModel.SelectedPage = viewModel.Pages[pageIndex];
        var screen = viewModel.CurrentScreen;
        var changes = new List<string?>();
        viewModel.PropertyChanged += (_, args) => changes.Add(args.PropertyName);

        viewModel.SelectedPage = viewModel.Pages[pageIndex];

        Assert.Same(screen, viewModel.CurrentScreen);
        Assert.Empty(changes);
    }

    [AvaloniaFact]
    public void SwitchingGamesDoesNotTemporarilyReturnToTheLibrary()
    {
        using var viewModel = CreateViewModel();
        viewModel.Games[0].OpenCommand.Execute(null);
        var screens = new List<ScreenViewModel>();
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.CurrentScreen))
            {
                screens.Add(viewModel.CurrentScreen);
            }
        };

        viewModel.Games[1].OpenCommand.Execute(null);

        var overview = Assert.IsType<GameOverviewViewModel>(Assert.Single(screens));
        Assert.Same(viewModel.Games[1], overview.Game);
        Assert.Same(viewModel.Games[1], viewModel.SelectedGame);
        Assert.Same(viewModel.Pages[0], viewModel.SelectedPage);
    }

    [AvaloniaFact]
    public void BrowseModsFromTheOverviewOpensTheBrowsePage()
    {
        using var viewModel = CreateViewModel();
        viewModel.SelectedGame = viewModel.Games[2];
        var overview = Assert.IsType<GameOverviewViewModel>(viewModel.CurrentScreen);

        overview.BrowseModsCommand.Execute(null);

        Assert.Null(viewModel.SelectedGame);
        Assert.Same(viewModel.Pages[1], viewModel.SelectedPage);
        Assert.IsType<BrowseModsScreenViewModel>(viewModel.CurrentScreen);
    }

    [AvaloniaFact]
    public void SelectingAnotherPageClosesTheOverview()
    {
        using var viewModel = CreateViewModel();
        viewModel.SelectedGame = viewModel.Games[0];

        viewModel.SelectedPage = viewModel.Pages[4];

        Assert.Null(viewModel.SelectedGame);
        Assert.False(viewModel.IsGameOverviewOpen);
        Assert.IsType<SettingsScreenViewModel>(viewModel.CurrentScreen);
    }

    [AvaloniaFact]
    public void RejectsGameThatDoesNotBelongToTheLibrary()
    {
        using var viewModel = CreateViewModel();
        var previewSource = new PreviewGameLibrarySource();
        var foreignGame = new GameViewModel(new PreviewGameLibrarySource().GetGames()[0], _ => { }, previewSource);

        Assert.Throws<ArgumentException>(() => viewModel.SelectedGame = foreignGame);
        Assert.Null(viewModel.SelectedGame);
    }

    [AvaloniaFact]
    public void RejectsPageThatDoesNotBelongToTheShell()
    {
        using var viewModel = CreateViewModel();
        var foreignPage = new NavigationPage("foreign", "Foreign", "Foreign", "Foreign", "Foreign");

        Assert.Throws<ArgumentException>(() => viewModel.SelectedPage = foreignPage);
        Assert.Same(viewModel.Pages[0], viewModel.SelectedPage);
    }

    private static MainWindowViewModel CreateViewModel()
    {
        return new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance, new TestLoggingStatus(), new PreviewGameLibrarySource());
    }
}
