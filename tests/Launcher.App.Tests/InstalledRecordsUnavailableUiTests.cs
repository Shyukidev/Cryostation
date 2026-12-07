using System.Diagnostics;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Controls;
using Launcher.App.Library;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Core.Mods;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// Unreadable ownership records (for example after the 2026-12-05 hot-journal failure) mean the
/// installed mods are unknown. The Installed Mods card and the counts must say so and never claim
/// "No mods installed".
/// </summary>
public sealed class InstalledRecordsUnavailableUiTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    [AvaloniaFact]
    public void UnreadableRecordsShowTheUnavailableStateInsteadOfNoModsInstalled()
    {
        using var viewModel = CreateViewModel(new InstalledModsSnapshot([], IsDevelopmentPreview: false, IsAvailable: false));
        var window = new MainWindow(viewModel) { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            var game = viewModel.Games.Single(candidate => candidate.Id == "inscryption");
            Assert.True(game.Mods.AreRecordsUnavailable);
            Assert.False(game.Mods.ShowNoInstalledMods);
            Assert.True(game.Mods.ShowRecordsUnavailable);
            Assert.Equal(AppStrings.ModCountUnknown, game.InstalledModsText);
            Assert.False(game.Mods.IsUpdateCountKnown);
            Assert.False(game.Mods.ShowNoUpdates);
            Assert.Equal(AppStrings.UpdatesUnknown, game.UpdatesText);

            // The Library summary shows no totals: they would read as "0 installed mods" and "0 updates".
            viewModel.SelectedPage = viewModel.Pages[0];
            Dispatcher.UIThread.RunJobs();
            var library = Assert.IsType<LibraryScreenViewModel>(viewModel.CurrentScreen);
            Assert.False(library.IsInstalledModCountKnown);
            Assert.False(library.IsUpdateCountKnown);
            Assert.Equal(AppStrings.LibraryInstalledModsUnknown, library.InstalledModsLabel);
            Assert.Equal(AppStrings.LibraryUpdatesUnknown, library.UpdatesLabel);
            var libraryView = Assert.Single(window.GetVisualDescendants().OfType<LibraryView>());
            Assert.False(FindByAutomationId<TextBlock>(libraryView, "LibraryInstalledModCount").IsEffectivelyVisible);
            Assert.False(FindByAutomationId<TextBlock>(libraryView, "LibraryUpdateCount").IsEffectivelyVisible);
            var summary = Assert.IsType<StackPanel>(libraryView.FindControl<StackPanel>("Summary"));
            var summaryTexts = VisibleTexts(summary);
            // The mod and update totals are hidden (checked above); the detected-games count stays.
            Assert.DoesNotContain(library.InstalledModCount.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + AppStrings.LibraryInstalledModsLabel, string.Join(" ", summaryTexts), StringComparison.Ordinal);
            Assert.Contains(AppStrings.LibraryInstalledModsUnknown, summaryTexts);
            Assert.Contains(AppStrings.LibraryUpdatesUnknown, summaryTexts);

            var view = ShowOverview(window, viewModel, game);
            var unavailable = FindByAutomationId<EmptyState>(view, "InstalledModsRecordsUnavailableState");
            var empty = FindByAutomationId<EmptyState>(view, "InstalledModsEmptyState");
            Assert.True(unavailable.IsEffectivelyVisible);
            Assert.Equal(AppStrings.InstalledModsUnavailableTitle, unavailable.Title);
            Assert.Equal(AppStrings.InstalledModsUnavailableDescription, unavailable.Description);
            Assert.False(empty.IsEffectivelyVisible);
            Assert.True(FindByAutomationId<EmptyState>(view, "UpdatesRecordsUnavailableState").IsEffectivelyVisible);
            Assert.False(FindByAutomationId<EmptyState>(view, "UpdatesEmptyState").IsEffectivelyVisible);
            var visibleTexts = VisibleTexts(view);
            Assert.DoesNotContain(AppStrings.InstalledModsEmptyTitle, visibleTexts);
            Assert.DoesNotContain(AppStrings.ModCountZero, visibleTexts);
            Assert.DoesNotContain(AppStrings.UpdateCountZero, visibleTexts);
            Assert.DoesNotContain(AppStrings.UpdatesEmptyTitle, visibleTexts);
            Assert.Contains(AppStrings.ModCountUnknown, visibleTexts);
            Assert.Contains(AppStrings.UpdatesUnknown, visibleTexts);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ReadableRecordsWithNoModsStillShowNoModsInstalled()
    {
        using var viewModel = CreateViewModel(new InstalledModsSnapshot([], IsDevelopmentPreview: false));
        var window = new MainWindow(viewModel) { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            var game = viewModel.Games.Single(candidate => candidate.Id == "inscryption");
            Assert.False(game.Mods.AreRecordsUnavailable);
            Assert.Equal(AppStrings.ModCountZero, game.InstalledModsText);
            Assert.Equal(AppStrings.UpdateCountZero, game.UpdatesText);

            viewModel.SelectedPage = viewModel.Pages[0];
            Dispatcher.UIThread.RunJobs();
            var library = Assert.IsType<LibraryScreenViewModel>(viewModel.CurrentScreen);
            Assert.True(library.IsInstalledModCountKnown);
            Assert.Equal(AppStrings.LibraryInstalledModsLabel, library.InstalledModsLabel);
            var libraryView = Assert.Single(window.GetVisualDescendants().OfType<LibraryView>());
            Assert.True(FindByAutomationId<TextBlock>(libraryView, "LibraryInstalledModCount").IsEffectivelyVisible);

            var view = ShowOverview(window, viewModel, game);
            var empty = FindByAutomationId<EmptyState>(view, "InstalledModsEmptyState");
            Assert.True(empty.IsEffectivelyVisible);
            Assert.Equal(AppStrings.InstalledModsEmptyTitle, empty.Title);
            Assert.False(FindByAutomationId<EmptyState>(view, "InstalledModsRecordsUnavailableState").IsEffectivelyVisible);
            Assert.True(FindByAutomationId<EmptyState>(view, "UpdatesEmptyState").IsEffectivelyVisible);
            Assert.False(FindByAutomationId<EmptyState>(view, "UpdatesRecordsUnavailableState").IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
        }
    }

    private static MainWindowViewModel CreateViewModel(InstalledModsSnapshot snapshot) =>
        new(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new PreviewGameLibrarySource(),
            installedMods: new RecordedInstalledMods(snapshot));

    private static GameOverviewView ShowOverview(Window window, MainWindowViewModel viewModel, GameViewModel game)
    {
        viewModel.SelectedGame = game;
        GameOverviewView? view = null;
        var elapsed = Stopwatch.StartNew();
        while ((view = window.GetVisualDescendants().OfType<GameOverviewView>()
                   .SingleOrDefault(candidate => ReferenceEquals(candidate.DataContext, viewModel.CurrentScreen))) is null)
        {
            Dispatcher.UIThread.RunJobs();
            if (elapsed.Elapsed > WaitTimeout)
            {
                Assert.Fail("Timed out waiting for the game overview.");
            }

            Thread.Sleep(5);
        }

        Dispatcher.UIThread.RunJobs();
        return view;
    }

    private static List<string?> VisibleTexts(Avalonia.Visual root) =>
        root.GetVisualDescendants().OfType<TextBlock>()
            .Where(text => text.IsEffectivelyVisible)
            .Select(text => text.Text)
            .ToList();

    private static T FindByAutomationId<T>(Avalonia.Visual root, string id)
        where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(control => AutomationProperties.GetAutomationId(control) == id);
}
