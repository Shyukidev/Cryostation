using System.Runtime.InteropServices;
using System.Security;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.Core.Launching;

namespace Launcher.App.Views;

public partial class GameOverviewView : UserControl
{
    private InstallationRecoveryViewModel? _recovery;

    public GameOverviewView()
    {
        AvaloniaXamlLoader.Load(this);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        WatchRecovery();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        WatchRecovery();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopWatchingRecovery();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// A result further down the page (a repair that needs recovery) tells the user to use
    /// "Recover now", whose banner sits near the top: once the banner is shown it is scrolled
    /// into view, also in a short window where it would be above the visible part of the page.
    /// </summary>
    private void WatchRecovery()
    {
        var recovery = VisualRoot is not null && DataContext is GameOverviewViewModel overview ? overview.Game.Mods.Recovery : null;
        if (ReferenceEquals(recovery, _recovery))
        {
            return;
        }

        StopWatchingRecovery();
        _recovery = recovery;
        if (_recovery is not null)
        {
            _recovery.AttentionRequested += OnRecoveryAttentionRequested;
        }
    }

    private void StopWatchingRecovery()
    {
        if (_recovery is not null)
        {
            _recovery.AttentionRequested -= OnRecoveryAttentionRequested;
            _recovery = null;
        }
    }

    private void OnRecoveryAttentionRequested(object? sender, EventArgs args) =>
        // After the layout pass that makes the banner visible, so its position is known.
        Dispatcher.UIThread.Post(
            () => this.FindControl<Control>("InstallationRecoveryArea")?.BringIntoView(),
            DispatcherPriority.Background);

    private async void OnLocateGameClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not GameOverviewViewModel viewModel)
        {
            return;
        }

        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null)
            {
                viewModel.Game.ShowPathPickerError(AppStrings.GamePathPickerUnavailable);
                return;
            }

            var selectedFolders = await topLevel.StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions
                {
                    Title = AppStrings.SelectGameFolderTitle,
                    AllowMultiple = false
                });
            if (selectedFolders.Count == 0)
            {
                return;
            }

            var path = selectedFolders[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path))
            {
                viewModel.Game.ShowPathPickerError(AppStrings.GamePathPickerNoLocalPath);
                return;
            }

            viewModel.Game.RegisterManualDirectory(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException or InvalidOperationException or PlatformNotSupportedException or COMException)
        {
            viewModel.Game.ShowPathPickerError(AppStrings.GamePathPickerFailed);
        }
    }

    private async void OnBrowseWorkingDirectoryClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not GameOverviewViewModel viewModel)
        {
            return;
        }

        var launch = viewModel.Game.Launch;
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null)
            {
                launch.ShowOptionsPickerError(AppStrings.GamePathPickerUnavailable);
                return;
            }

            var selectedFolders = await topLevel.StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions
                {
                    Title = AppStrings.SelectWorkingDirectoryTitle,
                    AllowMultiple = false
                });
            if (selectedFolders.Count == 0)
            {
                return;
            }

            var path = selectedFolders[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path))
            {
                launch.ShowOptionsPickerError(AppStrings.GamePathPickerNoLocalPath);
                return;
            }

            // Only fills the field; the service validates the folder when the options are saved.
            launch.WorkingDirectoryText = path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException or InvalidOperationException or PlatformNotSupportedException or COMException)
        {
            launch.ShowOptionsPickerError(AppStrings.GamePathPickerFailed);
        }
    }

    private async void OnSelectExecutableClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not GameOverviewViewModel viewModel)
        {
            return;
        }

        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null)
            {
                viewModel.Game.ShowPathPickerError(AppStrings.GamePathPickerUnavailable);
                return;
            }

            var selectedFiles = await topLevel.StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = AppStrings.SelectGameExecutableTitle,
                    AllowMultiple = false,
                    FileTypeFilter =
                    [
                        new FilePickerFileType(AppStrings.WindowsExecutableFileType)
                        {
                            Patterns = ["*.exe"]
                        }
                    ]
                });
            if (selectedFiles.Count == 0)
            {
                return;
            }

            var path = selectedFiles[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path))
            {
                viewModel.Game.ShowPathPickerError(AppStrings.GamePathPickerNoLocalPath);
                return;
            }

            viewModel.Game.RegisterManualExecutable(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException or InvalidOperationException or PlatformNotSupportedException or COMException)
        {
            viewModel.Game.ShowPathPickerError(AppStrings.GamePathPickerFailed);
        }
    }

    /// <summary>
    /// The disc image picker (ADR 0014, section 9): PS2 images the launcher starts, CHD first. The
    /// filter only guides the choice; the registration checks the path and the file again.
    /// </summary>
    internal static FilePickerOpenOptions DiscImagePickerOptions() => new()
    {
        Title = AppStrings.ChooseDiscImageTitle,
        AllowMultiple = false,
        FileTypeFilter =
        [
            new FilePickerFileType(AppStrings.DiscImageFileType)
            {
                Patterns = [.. DiscImagePathRules.AllowedExtensions.Select(extension => "*" + extension)]
            }
        ]
    };

    /// <summary>The PCSX2 program picker: only <c>pcsx2-qt.exe</c> (ADR 0014, O8).</summary>
    internal static FilePickerOpenOptions Pcsx2PickerOptions() => new()
    {
        Title = AppStrings.ChoosePcsx2Title,
        AllowMultiple = false,
        FileTypeFilter =
        [
            new FilePickerFileType(AppStrings.Pcsx2FileType)
            {
                Patterns = [Pcsx2LaunchArguments.ExecutableFileName]
            }
        ]
    };

    private async void OnChooseDiscImageClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not GameOverviewViewModel viewModel)
        {
            return;
        }

        var game = viewModel.Game;
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null)
            {
                game.ShowPathPickerError(AppStrings.GamePathPickerUnavailable);
                return;
            }

            var selectedFiles = await topLevel.StorageProvider.OpenFilePickerAsync(DiscImagePickerOptions());
            if (selectedFiles.Count == 0)
            {
                return;
            }

            var path = selectedFiles[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path))
            {
                game.ShowPathPickerError(AppStrings.Pcsx2PickerNoLocalPath);
                return;
            }

            // The check runs off the UI thread; the registration buttons are disabled meanwhile.
            await game.RegisterManualDiscImageAsync(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException or InvalidOperationException or PlatformNotSupportedException or COMException)
        {
            game.ShowPathPickerError(AppStrings.Pcsx2PickerFailed);
        }
    }

    private async void OnChoosePcsx2Clicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not GameOverviewViewModel viewModel)
        {
            return;
        }

        var launch = viewModel.Game.Launch;
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null)
            {
                launch.ShowOptionsPickerError(AppStrings.GamePathPickerUnavailable);
                return;
            }

            var selectedFiles = await topLevel.StorageProvider.OpenFilePickerAsync(Pcsx2PickerOptions());
            if (selectedFiles.Count == 0)
            {
                return;
            }

            var path = selectedFiles[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path))
            {
                launch.ShowOptionsPickerError(AppStrings.Pcsx2PickerNoLocalPath);
                return;
            }

            // Only fills the option; Save stores it, and the launch checks the file by handle.
            launch.ChooseEmulator(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException or InvalidOperationException or PlatformNotSupportedException or COMException)
        {
            launch.ShowOptionsPickerError(AppStrings.Pcsx2PickerFailed);
        }
    }
}
