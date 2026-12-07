using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Controls;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Core.Launching;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// ADR 0014 phase 2: the Shadow Tower Abyss overview with registration by disc image and the PCSX2
/// launch options, in every configuration state and with each PCSX2 launch error. Like the other
/// feature shots they have no stored baseline until the owner has reviewed them: rendered and
/// checked, not compared. Every service is scripted; no PCSX2 is started and no image is opened.
/// </summary>
public sealed class VisualCatalogPcsx2Tests
{
    private const string GameId = "shadow-tower-abyss";
    private const string Image = @"E:\PS2 Games\Shadow Tower Abyss (Translated) [English Patch v1.1].chd";
    private const string Emulator = @"C:\Emulators\PCSX2 2.8\pcsx2-qt.exe";

    private static readonly string[] States =
    [
        "overview-ps2-unregistered", "overview-ps2-folder-only", "overview-ps2-image-unavailable",
        "overview-ps2-no-pcsx2", "overview-ps2-configured", "overview-ps2-starting", "overview-ps2-running",
        "overview-ps2-quick-exit"
    ];

    /// <summary>The longest error texts render at every width; the others at the routine width.</summary>
    private static readonly GameLaunchError[] WideErrors =
    [
        GameLaunchError.EmulatorNotAllowed,
        GameLaunchError.DiscImageNotAllowed
    ];

    public static TheoryData<int, string> Shots()
    {
        var data = new TheoryData<int, string>();
        foreach (var width in VisualCatalog.Widths)
        {
            foreach (var shot in States)
            {
                data.Add(VisualCatalog.Row(width, shot));
            }

            foreach (var error in Pcsx2LaunchUiTests.Pcsx2ErrorKinds)
            {
                if (width == VisualCatalog.RoutineWidth || WideErrors.Contains(error))
                {
                    data.Add(VisualCatalog.Row(width, "overview-ps2-error-" + error));
                }
            }
        }

        return data;
    }

    [AvaloniaTheory]
    [MemberData(nameof(Shots))]
    public async Task StatesRenderCompleteOpaqueFrames(int width, string shot)
    {
        var library = new Pcsx2LaunchUiTests.Ps2LibrarySource
        {
            FolderOnly = shot == "overview-ps2-folder-only",
            ImageUnavailable = shot == "overview-ps2-image-unavailable"
        };
        if (shot is not ("overview-ps2-unregistered" or "overview-ps2-folder-only"))
        {
            library.Registered.Add((GameId, Image));
        }

        var configured = shot is not ("overview-ps2-unregistered" or "overview-ps2-folder-only" or "overview-ps2-no-pcsx2");
        var launch = new Pcsx2LaunchUiTests.Pcsx2LaunchService
        {
            Stored = configured
                ? new GameLaunchProfile(GameId, method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator, startFullscreen: shot == "overview-ps2-configured")
                : null
        };
        GameLaunchError? error = shot.StartsWith("overview-ps2-error-", StringComparison.Ordinal)
            ? Enum.Parse<GameLaunchError>(shot["overview-ps2-error-".Length..])
            : null;
        if (error is { } failure)
        {
            launch.OnLaunch = _ =>
            {
                launch.SetStatus(status => status.BeginLaunch().LaunchFailed(failure));
                return Task.FromResult(new GameLaunchResult(failure));
            };
        }

        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance, new TestLoggingStatus(), library, launcher: launch);
        var height = VisualCatalogTests.HeightFor(width);
        var window = new MainWindow(viewModel) { Width = width, Height = height };
        window.Show();
        try
        {
            var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
            viewModel.SelectedGame = game;
            Dispatcher.UIThread.RunJobs();
            await HeadlessInput.WaitUntilAsync(() => game.Launch.CanEditOptions);
            var view = Assert.Single(window.GetVisualDescendants().OfType<GameOverviewView>());

            Control focus = Assert.IsType<StackPanel>(view.FindControl<StackPanel>("LaunchOptionsSection"));
            switch (shot)
            {
                case "overview-ps2-unregistered":
                case "overview-ps2-folder-only":
                case "overview-ps2-image-unavailable":
                    Assert.False(game.Launch.CanLaunch);
                    focus = Assert.IsType<StackPanel>(view.FindControl<StackPanel>("InstallationSection"));
                    break;
                case "overview-ps2-no-pcsx2":
                    Assert.Equal(AppStrings.LaunchUnavailableChoosePcsx2, game.Launch.LaunchToolTip);
                    break;
                case "overview-ps2-configured":
                    Assert.True(game.Launch.CanLaunch);
                    break;
                case "overview-ps2-starting":
                    launch.SetStatus(status => status.BeginLaunch());
                    focus = Assert.IsType<WrapPanel>(view.FindControl<WrapPanel>("ActionRow"));
                    break;
                case "overview-ps2-running":
                    launch.SetStatus(status => status.BeginLaunch().ProcessStarted());
                    focus = Assert.IsType<WrapPanel>(view.FindControl<WrapPanel>("ActionRow"));
                    break;
                case "overview-ps2-quick-exit":
                    launch.SetStatus(status => status.BeginLaunch().ProcessStarted().ProcessExited(1, exitedQuickly: true));
                    focus = Assert.IsType<InfoBar>(view.FindControl<InfoBar>("QuickExitBar"));
                    break;
                default:
                    Assert.True(game.Launch.CanLaunch);
                    game.Launch.LaunchCommand.Execute(null);
                    await HeadlessInput.WaitUntilAsync(() => game.Launch.HasLaunchError);
                    Assert.Equal(GameLaunchViewModel.GetErrorMessage(error!.Value), game.Launch.LaunchErrorMessage);
                    focus = Assert.IsType<InfoBar>(view.FindControl<InfoBar>("LaunchErrorBar"));
                    break;
            }

            Dispatcher.UIThread.RunJobs();
            Assert.True(focus.IsEffectivelyVisible);
            focus.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            focus.BringIntoView();
            Dispatcher.UIThread.RunJobs();

            var name = $"shell-{shot}-{width}x{height}";
            var frame = VisualCatalog.Capture(window, name);

            VisualCatalogTests.AssertCompleteFrame(frame, width, height, minimumColors: 2000);
            foreach (var control in focus.GetVisualDescendants().OfType<Control>()
                .Where(control => control is TextBlock or Button or InfoBar or StatusBadge or TextBox or CheckBox)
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
        }
        finally
        {
            window.Close();
        }
    }
}
