using System.Runtime.InteropServices;
using System.Security;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Launcher.App.Resources;
using Launcher.App.ViewModels;

namespace Launcher.App.Views;

/// <summary>Where the user chose to save the diagnostics bundle.</summary>
/// <param name="OverwriteConfirmed">True when the dialog asks before replacing an existing file.</param>
internal sealed record DiagnosticsExportDestination(string Path, bool OverwriteConfirmed);

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        AvaloniaXamlLoader.Load(this);
    }

    /// <summary>
    /// Asks where to save the bundle and returns null when the user cancels. The default opens
    /// the window's save dialog; headless tests replace it with a double.
    /// </summary>
    internal Func<string, Task<DiagnosticsExportDestination?>>? ExportDestinationPicker { get; set; }

    private async void OnExportDiagnosticsClicked(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not SettingsScreenViewModel viewModel || !viewModel.CanExportDiagnostics)
        {
            return;
        }

        if (ExportDestinationPicker is null && TopLevel.GetTopLevel(this) is null)
        {
            viewModel.ShowDiagnosticsPickerError(AppStrings.SettingsExportPickerUnavailable);
            return;
        }

        DiagnosticsExportDestination? destination;
        try
        {
            destination = await (ExportDestinationPicker ?? PickWithSaveDialogAsync)(viewModel.SuggestedDiagnosticsFileName);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException or InvalidOperationException or PlatformNotSupportedException or COMException)
        {
            viewModel.ShowDiagnosticsPickerError(AppStrings.SettingsExportPickerFailed);
            return;
        }

        if (destination is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(destination.Path))
        {
            viewModel.ShowDiagnosticsPickerError(AppStrings.SettingsExportPickerNoLocalPath);
            return;
        }

        await viewModel.ExportDiagnosticsAsync(destination.Path, destination.OverwriteConfirmed);
    }

    private async Task<DiagnosticsExportDestination?> PickWithSaveDialogAsync(string suggestedFileName)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            throw new InvalidOperationException("The save dialog is unavailable in this window.");
        }

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(
            new FilePickerSaveOptions
            {
                Title = AppStrings.SelectDiagnosticsFileTitle,
                SuggestedFileName = suggestedFileName,
                DefaultExtension = "zip",
                // The dialog owns the "replace this file?" question, so its answer is the consent to overwrite.
                ShowOverwritePrompt = true,
                FileTypeChoices =
                [
                    new FilePickerFileType(AppStrings.DiagnosticsZipFileType)
                    {
                        Patterns = ["*.zip"]
                    }
                ]
            });
        return file is null
            ? null
            : new DiagnosticsExportDestination(file.TryGetLocalPath() ?? string.Empty, OverwriteConfirmed: true);
    }
}
