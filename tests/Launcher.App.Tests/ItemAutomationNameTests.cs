using System.Text.RegularExpressions;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Library;
using Launcher.App.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// List items must be announced by their visible titles. Without an explicit automation name,
/// UI Automation falls back to the item view model's <see cref="object.ToString"/>, so screen
/// readers announced "Launcher.App.ViewModels.GameViewModel" or a record dump instead.
/// </summary>
public sealed class ItemAutomationNameTests
{
    // A type name from this application or a compiler-generated record ToString().
    private static readonly Regex LeakedToString = new(@"^(Launcher\.|[A-Z]\w* \{ \w+ = )", RegexOptions.CultureInvariant);

    [AvaloniaTheory]
    [InlineData(1280, 800)]
    [InlineData(760, 540)]
    public void NavigationItemsAreNamedAfterTheirVisibleTitles(double width, double height)
    {
        using var viewModel = CreateViewModel();
        var window = new MainWindow(viewModel) { Width = width, Height = height };
        window.Show();
        try
        {
            var navigation = Assert.IsType<ListBox>(window.FindControl<ListBox>("NavigationList"));
            Assert.Equal(viewModel.Pages.Count, navigation.ItemCount);

            for (var index = 0; index < viewModel.Pages.Count; index++)
            {
                var page = viewModel.Pages[index];
                var item = Assert.IsType<ListBoxItem>(navigation.ContainerFromIndex(index));
                var peer = ControlAutomationPeer.CreatePeerForElement(item);

                Assert.False(string.IsNullOrWhiteSpace(page.Title));
                Assert.Equal(page.Title, AutomationProperties.GetName(item));
                Assert.Equal(page.Title, peer.GetName());
                Assert.Equal(AutomationControlType.ListItem, peer.GetAutomationControlType());
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1280, 800)]
    [InlineData(760, 540)]
    public void GameShortcutItemsAreNamedAfterTheirVisibleTitles(double width, double height)
    {
        using var viewModel = CreateViewModel();
        var window = new MainWindow(viewModel) { Width = width, Height = height };
        window.Show();
        try
        {
            var shortcuts = Assert.IsType<ListBox>(window.FindControl<ListBox>("GameShortcutList"));
            Assert.Equal(viewModel.Games.Count, shortcuts.ItemCount);
            Assert.NotEmpty(viewModel.Games);

            for (var index = 0; index < viewModel.Games.Count; index++)
            {
                var game = viewModel.Games[index];
                var item = Assert.IsType<ListBoxItem>(shortcuts.ContainerFromIndex(index));
                var peer = ControlAutomationPeer.CreatePeerForElement(item);

                Assert.False(string.IsNullOrWhiteSpace(game.Title));
                Assert.Equal(game.Title, AutomationProperties.GetName(item));
                Assert.Equal(game.Title, peer.GetName());
                Assert.Equal(AutomationControlType.ListItem, peer.GetAutomationControlType());
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void NoScreenExposesAViewModelToStringAsAnAutomationName()
    {
        using var viewModel = CreateViewModel();
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            var visited = new List<string>();
            foreach (var page in viewModel.Pages)
            {
                viewModel.SelectedPage = page;
                Dispatcher.UIThread.RunJobs();
                AssertNoLeakedNames(window, page.Id);
                visited.Add(page.Id);
            }

            foreach (var game in viewModel.Games)
            {
                viewModel.SelectedGame = game;
                Dispatcher.UIThread.RunJobs();
                Assert.IsType<GameOverviewViewModel>(viewModel.CurrentScreen);
                AssertNoLeakedNames(window, "overview:" + game.Title);
                visited.Add(game.Title);
            }

            Assert.Equal(viewModel.Pages.Count + viewModel.Games.Count, visited.Count);
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertNoLeakedNames(Window window, string screen)
    {
        var controls = window.GetVisualDescendants().OfType<Control>().ToList();
        Assert.NotEmpty(controls);

        foreach (var control in controls)
        {
            var name = ControlAutomationPeer.CreatePeerForElement(control).GetName();
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            Assert.False(
                LeakedToString.IsMatch(name),
                $"{control.GetType().Name} on '{screen}' exposes the automation name '{name}'.");
            if (control.DataContext is { } context && context.GetType().Namespace?.StartsWith("Launcher.", StringComparison.Ordinal) == true)
            {
                Assert.False(
                    string.Equals(name, context.ToString(), StringComparison.Ordinal),
                    $"{control.GetType().Name} on '{screen}' exposes its view model's ToString() '{name}'.");
            }
        }
    }

    private static MainWindowViewModel CreateViewModel()
    {
        return new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new PreviewGameLibrarySource());
    }
}
