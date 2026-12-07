using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using Launcher.App.ViewModels;

namespace Launcher.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
        this.FindControl<ListBox>("NavigationList")?.AddHandler(TappedEvent, OnNavigationTapped);
        this.FindControl<ListBox>("NavigationList")?.AddHandler(KeyDownEvent, OnNavigationKeyDown, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnPointerPressed, handledEventsToo: true);
    }

    public MainWindow(MainWindowViewModel viewModel) : this()
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
    }

    // Activating an already selected list item does not update its two-way selection binding.
    private void OnNavigationTapped(object? sender, TappedEventArgs e)
    {
        ActivateNavigation(e.Source);
    }

    private void OnNavigationKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.Enter or Key.Space
            && ActivateNavigation(e.Source))
        {
            e.Handled = true;
        }
    }

    private bool ActivateNavigation(object? source)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return false;
        }

        var item = (source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (item?.DataContext is not ViewModels.NavigationPage page)
        {
            return false;
        }

        viewModel.SelectedPage = page;
        return true;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is MainWindowViewModel { IsBackAvailable: true } viewModel
            && e.GetCurrentPoint(this).Properties.IsXButton1Pressed)
        {
            viewModel.BackCommand.Execute(null);
            e.Handled = true;
        }
    }
}
