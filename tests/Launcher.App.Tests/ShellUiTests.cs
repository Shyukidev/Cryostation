using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Launcher.App.Library;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Infrastructure.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

public sealed class ShellUiTests
{
    [AvaloniaFact]
    public void SelectingEachNavigationItemUpdatesTheVisibleHeading()
    {
        using var viewModel = CreateViewModel(new TestLoggingStatus());
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            var navigation = Assert.IsType<ListBox>(window.FindControl<ListBox>("NavigationList"));
            var heading = Assert.IsType<TextBlock>(window.FindControl<TextBlock>("PageHeading"));

            foreach (var page in viewModel.Pages)
            {
                navigation.SelectedItem = page;
                Assert.Same(page, viewModel.SelectedPage);
                Assert.Equal(page.Heading, heading.Text);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void KeyboardNavigationMovesThroughThePages()
    {
        using var viewModel = CreateViewModel(new TestLoggingStatus());
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            var navigation = Assert.IsType<ListBox>(window.FindControl<ListBox>("NavigationList"));
            var firstItem = Assert.IsType<ListBoxItem>(navigation.ContainerFromIndex(0));
            Assert.True(firstItem.Focus());

            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.None, null);
            window.KeyRelease(Key.Down, RawInputModifiers.None, PhysicalKey.None, null);

            Assert.Same(viewModel.Pages[1], viewModel.SelectedPage);
            var heading = Assert.IsType<TextBlock>(window.FindControl<TextBlock>("PageHeading"));
            Assert.Equal(viewModel.Pages[1].Heading, heading.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void LoggingFailureBecomesVisibleInTheWindow()
    {
        var status = new TestLoggingStatus();
        using var viewModel = CreateViewModel(status);
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            var warning = Assert.IsType<Border>(window.FindControl<Border>("LoggingWarning"));
            Assert.False(warning.IsVisible);

            status.Fail();

            Assert.True(warning.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void DependencyInjectionCreatesTheWindowAndShowsStartupLoggingFailure()
    {
        using var services = AppComposition.Create(logDirectory: null, databasePath: ":memory:", enableSteamDiscovery: false);
        var window = services.GetRequiredService<MainWindow>();
        window.Show();
        try
        {
            var viewModel = Assert.IsType<MainWindowViewModel>(window.DataContext);
            Assert.Same(viewModel.Pages[0], viewModel.SelectedPage);
            Assert.True(Assert.IsType<Border>(window.FindControl<Border>("LoggingWarning")).IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SettingsReflectALoggingFailure()
    {
        var status = new TestLoggingStatus();
        using var viewModel = CreateViewModel(status);
        viewModel.SelectedPage = viewModel.Pages[4];
        var settings = Assert.IsType<SettingsScreenViewModel>(viewModel.CurrentScreen);
        Assert.Equal(StatusTone.Success, settings.LoggingTone);

        status.Fail();

        Assert.True(settings.IsLoggingUnavailable);
        Assert.Equal(StatusTone.Warning, settings.LoggingTone);
    }

    [AvaloniaFact]
    public void EveryPageAndTheOverviewRenderTheirOwnView()
    {
        using var viewModel = CreateViewModel(new TestLoggingStatus());
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            var expected = new Dictionary<string, Type>
            {
                ["library"] = typeof(LibraryView),
                ["browse"] = typeof(BrowseModsView),
                ["downloads"] = typeof(DownloadsView),
                ["installed"] = typeof(InstalledModsView),
                ["settings"] = typeof(SettingsView)
            };
            var navigation = Assert.IsType<ListBox>(window.FindControl<ListBox>("NavigationList"));
            foreach (var page in viewModel.Pages.Reverse())
            {
                navigation.SelectedItem = page;
                FindScreenView(window, viewModel.CurrentScreen, expected[page.Id]);
            }

            viewModel.SelectedGame = viewModel.Games[0];
            FindScreenView(window, viewModel.CurrentScreen, typeof(GameOverviewView));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void LibraryTileOpensTheOverviewAndBackReturnsToTheLibrary()
    {
        using var viewModel = CreateViewModel(new TestLoggingStatus());
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            var header = Assert.IsType<StackPanel>(window.FindControl<StackPanel>("PageHeader"));
            var grid = window.GetVisualDescendants().OfType<ItemsControl>()
                .Single(control => AutomationProperties.GetAutomationId(control) == "LibraryGrid");
            var tiles = grid.GetVisualDescendants().OfType<Button>().Where(button => button.Classes.Contains("tile")).ToList();
            Assert.Equal(viewModel.Games.Select(game => game.Title), tiles.Select(AutomationProperties.GetName));

            var game = viewModel.Games[1];
            Assert.True(tiles[1].Focus());
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);

            Assert.Same(game, viewModel.SelectedGame);
            Assert.False(header.IsVisible);
            var overview = Assert.IsType<GameOverviewView>(FindScreenView(window, viewModel.CurrentScreen, typeof(GameOverviewView)));
            Assert.Equal(game.Title, Assert.IsType<TextBlock>(overview.FindControl<TextBlock>("GameTitle")).Text);
            var launch = Assert.IsType<Button>(overview.FindControl<Button>("LaunchButton"));
            Assert.False(launch.IsEnabled);
            Assert.Equal(game.LaunchUnavailableReason, ToolTip.GetTip(launch));
            Assert.Equal(game.LaunchUnavailableReason, AutomationProperties.GetHelpText(launch));

            window.KeyPress(Key.Left, RawInputModifiers.Alt, PhysicalKey.ArrowLeft, null);
            window.KeyRelease(Key.Left, RawInputModifiers.Alt, PhysicalKey.ArrowLeft, null);

            Assert.Null(viewModel.SelectedGame);
            Assert.True(header.IsVisible);
            Assert.IsType<LibraryScreenViewModel>(viewModel.CurrentScreen);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void GameOverviewEnablesOnlyTheManualFolderRegistrationAction()
    {
        using var viewModel = CreateViewModel(new TestLoggingStatus());
        viewModel.SelectedGame = viewModel.Games[0];
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            var overview = Assert.IsType<GameOverviewView>(
                FindScreenView(window, viewModel.CurrentScreen, typeof(GameOverviewView)));
            var locate = overview.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetAutomationId(button) == "LocateGameButton");
            var executable = overview.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetAutomationId(button) == "SelectGameExecutableButton");
            var remove = overview.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetAutomationId(button) == "RemoveGamePathButton");
            var launch = Assert.IsType<Button>(overview.FindControl<Button>("LaunchButton"));

            Assert.True(locate.IsEnabled);
            Assert.Equal(ToolTip.GetTip(locate), AutomationProperties.GetHelpText(locate));
            Assert.True(executable.IsEnabled);
            Assert.True(executable.IsVisible);
            Assert.NotNull(remove);
            Assert.False(remove.IsVisible);
            Assert.False(launch.IsEnabled);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ShadowTowerOverviewOffersImageRegistrationButNoFolderOrExecutablePicker()
    {
        using var viewModel = CreateViewModel(new TestLoggingStatus());
        viewModel.SelectedGame = viewModel.Games[2];
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            var overview = Assert.IsType<GameOverviewView>(
                FindScreenView(window, viewModel.CurrentScreen, typeof(GameOverviewView)));
            var locate = overview.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetAutomationId(button) == "LocateGameButton");
            var executable = overview.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetAutomationId(button) == "SelectGameExecutableButton");

            var image = overview.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetAutomationId(button) == "ChooseDiscImageButton");

            // ADR 0014, O4: a PS2 game is registered by choosing its disc image, not a folder.
            Assert.False(locate.IsVisible);
            Assert.True(image.IsEffectivelyVisible);
            Assert.True(image.IsEnabled);
            Assert.False(executable.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SidebarGameShortcutsOpenTheOverviewAndKeepTheLibrarySelected()
    {
        using var viewModel = CreateViewModel(new TestLoggingStatus());
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            var navigation = Assert.IsType<ListBox>(window.FindControl<ListBox>("NavigationList"));
            var shortcuts = Assert.IsType<ListBox>(window.FindControl<ListBox>("GameShortcutList"));
            navigation.SelectedItem = viewModel.Pages[2];

            shortcuts.SelectedItem = viewModel.Games[2];

            Assert.Same(viewModel.Games[2], viewModel.SelectedGame);
            Assert.Same(viewModel.Pages[0], navigation.SelectedItem);
            Assert.IsType<GameOverviewViewModel>(viewModel.CurrentScreen);

            navigation.SelectedItem = viewModel.Pages[1];

            Assert.Null(shortcuts.SelectedItem);
            Assert.Null(viewModel.SelectedGame);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1280, 0)]
    [InlineData(1280, 1)]
    [InlineData(1280, 2)]
    [InlineData(760, 0)]
    [InlineData(760, 1)]
    [InlineData(760, 2)]
    public void ClickingSelectedLibraryReturnsFromEveryGameToTheGrid(double width, int gameIndex)
    {
        using var viewModel = CreateViewModel(new TestLoggingStatus());
        var window = new MainWindow(viewModel) { Width = width, Height = width == 760 ? 540 : 800 };
        window.Show();
        try
        {
            var navigation = Assert.IsType<ListBox>(window.FindControl<ListBox>("NavigationList"));
            var item = Assert.IsType<ListBoxItem>(navigation.ContainerFromIndex(0));
            var point = item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), window);
            Assert.NotNull(point);
            viewModel.Games[gameIndex].OpenCommand.Execute(null);
            FindScreenView(window, viewModel.CurrentScreen, typeof(GameOverviewView));
            Assert.Same(viewModel.Pages[0], navigation.SelectedItem);

            window.MouseDown(point.Value, MouseButton.Left);
            window.MouseUp(point.Value, MouseButton.Left);

            AssertLibraryGrid(window, viewModel);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1280, Key.Enter, PhysicalKey.Enter)]
    [InlineData(1280, Key.Space, PhysicalKey.Space)]
    [InlineData(760, Key.Enter, PhysicalKey.Enter)]
    [InlineData(760, Key.Space, PhysicalKey.Space)]
    public void ActivatingSelectedLibraryWithTheKeyboardReturnsToTheGrid(double width, Key key, PhysicalKey physicalKey)
    {
        using var viewModel = CreateViewModel(new TestLoggingStatus());
        var window = new MainWindow(viewModel) { Width = width, Height = width == 760 ? 540 : 800 };
        window.Show();
        try
        {
            var navigation = Assert.IsType<ListBox>(window.FindControl<ListBox>("NavigationList"));
            var item = Assert.IsType<ListBoxItem>(navigation.ContainerFromIndex(0));
            viewModel.Games[0].OpenCommand.Execute(null);
            FindScreenView(window, viewModel.CurrentScreen, typeof(GameOverviewView));
            Assert.True(item.Focus());

            window.KeyPress(key, RawInputModifiers.None, physicalKey, null);
            window.KeyRelease(key, RawInputModifiers.None, physicalKey, null);

            AssertLibraryGrid(window, viewModel);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1280, false)]
    [InlineData(900, true)]
    public void SidebarCollapsesToAnIconRailOnNarrowWindows(double width, bool compact)
    {
        using var viewModel = CreateViewModel(new TestLoggingStatus());
        var window = new MainWindow(viewModel) { Width = width, Height = 720 };
        window.Show();
        try
        {
            var sidebar = Assert.IsType<Border>(window.FindControl<Border>("Sidebar"));
            var expectedWidth = (double)window.FindResource(compact ? "Size.SidebarCompact" : "Size.Sidebar")!;
            Assert.Equal(expectedWidth, sidebar.Bounds.Width);

            var navigation = Assert.IsType<ListBox>(window.FindControl<ListBox>("NavigationList"));
            var labels = navigation.GetVisualDescendants().OfType<TextBlock>().Where(text => text.Classes.Contains("wide")).ToList();
            Assert.Equal(viewModel.Pages.Count, labels.Count);
            Assert.All(labels, label => Assert.Equal(!compact, label.IsVisible));
            var firstItem = Assert.IsType<ListBoxItem>(navigation.ContainerFromIndex(0));
            Assert.Equal(compact ? viewModel.Pages[0].Title : null, ToolTip.GetTip(firstItem));
        }
        finally
        {
            window.Close();
        }
    }

    // 1001 px is the worst case: the full sidebar returns and leaves the overview about 750 px.
    [AvaloniaTheory]
    [InlineData(1280, true)]
    [InlineData(1100, false)]
    [InlineData(1001, false)]
    [InlineData(1000, true)]
    [InlineData(900, false)]
    [InlineData(760, false)]
    public void OverviewActionsStayOnOneLineInsideTheContent(double width, bool labelled)
    {
        using var viewModel = CreateViewModel(new TestLoggingStatus());
        viewModel.SelectedGame = viewModel.Games[0];
        var window = new MainWindow(viewModel) { Width = width, Height = 720 };
        window.Show();
        try
        {
            var overview = Assert.IsType<GameOverviewView>(FindScreenView(window, viewModel.CurrentScreen, typeof(GameOverviewView)));
            var row = Assert.IsType<WrapPanel>(overview.FindControl<WrapPanel>("ActionRow"));
            var buttons = row.Children.OfType<Button>().Where(button => button.IsVisible).ToList();
            Assert.Equal(4, buttons.Count);

            Assert.All(buttons, button =>
            {
                Assert.Equal(buttons[0].Bounds.Y, button.Bounds.Y);
                Assert.True(button.Bounds.Right <= row.Bounds.Width, $"{AutomationProperties.GetAutomationId(button)} overflows at {width} px.");
            });
            var labels = row.GetVisualDescendants().OfType<TextBlock>().Where(text => text.Classes.Contains("actionlabel")).ToList();
            Assert.Equal(3, labels.Count);
            Assert.All(labels, label => Assert.Equal(labelled, label.IsVisible));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void GameOverviewHeroRendersOpaqueArtwork()
    {
        using var viewModel = CreateViewModel(new TestLoggingStatus());
        viewModel.SelectedGame = viewModel.Games[0];
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            var overview = Assert.IsType<GameOverviewView>(FindScreenView(window, viewModel.CurrentScreen, typeof(GameOverviewView)));
            var hero = Assert.IsType<Controls.GameArtwork>(overview.FindControl<Controls.GameArtwork>("HeroArt"));
            var frame = RenderedFrame.Capture(window);
            var area = frame.BoundsOf(hero, window);

            Assert.True(area.Width > 600 && area.Height >= 300, $"Unexpected hero area {area}.");
            Assert.Equal(0, frame.CountNonOpaque(area));
            Assert.True(frame.CountDistinctColors(area) > 200, "The hero artwork did not render.");
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertLibraryGrid(MainWindow window, MainWindowViewModel viewModel)
    {
        Assert.Null(viewModel.SelectedGame);
        Assert.False(viewModel.IsGameOverviewOpen);
        Assert.IsType<LibraryScreenViewModel>(viewModel.CurrentScreen);
        Assert.Same(viewModel.Pages[0], window.FindControl<ListBox>("NavigationList")!.SelectedItem);
        Assert.Null(window.FindControl<ListBox>("GameShortcutList")!.SelectedItem);
        Assert.True(window.FindControl<StackPanel>("PageHeader")!.IsVisible);
        var library = FindScreenView(window, viewModel.CurrentScreen, typeof(LibraryView));
        var grid = library.GetVisualDescendants().OfType<ItemsControl>()
            .Single(control => AutomationProperties.GetAutomationId(control) == "LibraryGrid");
        Assert.Equal(3, grid.ItemCount);
        Assert.True(grid.IsEffectivelyVisible);
    }

    private static Control FindScreenView(Window window, ScreenViewModel screen, Type viewType)
    {
        return window.GetVisualDescendants().OfType<Control>()
            .Single(control => control.GetType() == viewType && ReferenceEquals(control.DataContext, screen));
    }

    private static MainWindowViewModel CreateViewModel(ILoggingStatus status)
    {
        return new MainWindowViewModel(NullLogger<MainWindowViewModel>.Instance, status, new PreviewGameLibrarySource());
    }
}
