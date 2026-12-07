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
using Launcher.Core;
using Launcher.Core.Launching;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// ADR 0014 phase 2: Shadow Tower Abyss is registered by its disc image and started in PCSX2. The
/// launch service and the library are scripted: no PCSX2 is started, no disc image is opened and
/// nothing is read from or written to disk.
/// </summary>
public sealed class Pcsx2LaunchUiTests
{
    private const string GameId = "shadow-tower-abyss";
    private const string ImageFolder = @"E:\PS2 Games";
    private const string Image = ImageFolder + @"\Shadow Tower Abyss (Translated).chd";
    private const string Emulator = @"C:\Emulators\PCSX2\pcsx2-qt.exe";
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The launch errors of ADR 0014 (sections 3 and 7) and of the q58 review fixes.</summary>
    internal static readonly GameLaunchError[] Pcsx2ErrorKinds =
    [
        GameLaunchError.LaunchMethodNotSupported,
        GameLaunchError.EmulatorNotConfigured,
        GameLaunchError.EmulatorNotFound,
        GameLaunchError.EmulatorNotAllowed,
        GameLaunchError.Pcsx2Busy,
        GameLaunchError.EmulatorAlreadyRunning,
        GameLaunchError.EmulatorLaunchInProgress,
        GameLaunchError.DiscImageNotConfigured,
        GameLaunchError.InvalidDiscImagePath,
        GameLaunchError.UnsupportedDiscImageType,
        GameLaunchError.DiscImageNotFound,
        GameLaunchError.DiscImageNotAllowed,
        GameLaunchError.DiscImageInUse
    ];

    public static TheoryData<GameLaunchError> Pcsx2Errors()
    {
        var data = new TheoryData<GameLaunchError>();
        foreach (var error in Pcsx2ErrorKinds)
        {
            data.Add(error);
        }

        return data;
    }

    [AvaloniaFact]
    public void APs2GameIsLaunchableAndEachMissingPieceIsExplained()
    {
        var service = new Pcsx2LaunchService();
        using var launch = new GameLaunchViewModel(GameId, service);

        Assert.True(launch.IsSupported);
        Assert.True(launch.IsPcsx2);
        Assert.True(launch.ShowsPcsx2Options);
        Assert.False(launch.ShowsDirectOptions);

        // Nothing registered.
        Assert.False(launch.CanLaunch);
        Assert.Equal(AppStrings.LaunchUnavailableNoDiscImage, launch.LaunchUnavailableReason);
        Assert.Equal(AppStrings.RunStatusNotConfiguredDiscImage, launch.RunStatusText);

        // An old folder-only registration (O4) cannot start.
        launch.UpdateInstallation(GameInstallationState.ManualPathRegistered, hasExecutable: false);
        Assert.Equal(AppStrings.LaunchUnavailableChooseDiscImage, launch.LaunchUnavailableReason);
        Assert.Equal(AppStrings.RunStatusNotConfiguredDiscImage, launch.RunStatusText);

        // The saved image is gone.
        launch.UpdateInstallation(GameInstallationState.ManualPathUnavailable, hasExecutable: false, Image);
        Assert.Equal(AppStrings.LaunchUnavailableDiscImageUnavailable, launch.LaunchUnavailableReason);

        // The image is chosen; the options are not read yet, then PCSX2 is missing.
        launch.UpdateInstallation(GameInstallationState.ManualPathRegistered, hasExecutable: false, Image);
        Assert.Equal(AppStrings.LaunchUnavailableReadingOptions, launch.LaunchUnavailableReason);
        Assert.Equal(AppStrings.RunStatusStopped, launch.RunStatusText);
        LoadOptions(launch);
        Assert.False(launch.CanLaunch);
        Assert.Equal(AppStrings.LaunchUnavailableChoosePcsx2, launch.LaunchUnavailableReason);
        Assert.Equal(AppStrings.LaunchUnavailableChoosePcsx2, launch.LaunchToolTip);
        Assert.Equal(AppStrings.RunStatusNotConfiguredPcsx2, launch.RunStatusText);
        Assert.Equal(StatusTone.Neutral, launch.RunStatusTone);
        Assert.Equal("Shadow Tower Abyss (Translated).chd", launch.DiscImageFileName);
        Assert.Equal(AppStrings.Pcsx2ProgramNotChosen, launch.EmulatorFileName);
    }

    [AvaloniaFact]
    public void AConfiguredPs2GameLaunchesAndShowsThePcsx2States()
    {
        var service = new Pcsx2LaunchService { Stored = Pcsx2Profile() };
        using var launch = Configured(service);

        Assert.True(launch.CanLaunch);
        Assert.Equal(AppStrings.LaunchGamePcsx2Help, launch.LaunchToolTip);
        Assert.Equal(AppStrings.RunStatusStopped, launch.RunStatusText);
        Assert.Equal("pcsx2-qt.exe", launch.EmulatorFileName);

        service.SetStatus(status => status.BeginLaunch());
        Assert.Equal(AppStrings.RunStatusStartingPcsx2, launch.RunStatusText);
        Assert.Equal(AppStrings.LaunchUnavailableStarting, launch.LaunchUnavailableReason);

        service.SetStatus(status => status.ProcessStarted());
        Assert.Equal(AppStrings.RunStatusRunningPcsx2, launch.RunStatusText);
        Assert.Equal(StatusTone.Success, launch.RunStatusTone);
        Assert.False(launch.CanLaunch);
        Assert.Equal(AppStrings.LaunchUnavailableRunningPcsx2, launch.LaunchUnavailableReason);

        service.SetStatus(status => status.ProcessExited(1, exitedQuickly: true));
        Assert.Equal(AppStrings.Format(AppStrings.RunStatusExited, "1"), launch.RunStatusText);
        Assert.True(launch.ShowQuickExitHint);
        Assert.Equal(AppStrings.QuickExitPcsx2Title, launch.QuickExitTitle);
        Assert.Equal(AppStrings.QuickExitPcsx2Message, launch.QuickExitMessage);
        Assert.True(launch.CanLaunch);

        launch.LaunchCommand.Execute(null);
        WaitUntil(() => service.LaunchCalls == 1, "the launch reaches the service");
    }

    [AvaloniaFact]
    public void AWindowsGameKeepsItsOwnTexts()
    {
        var service = new Pcsx2LaunchService();
        using var launch = new GameLaunchViewModel("inscryption", service);
        launch.UpdateInstallation(GameInstallationState.ManualPathRegistered, hasExecutable: true);

        Assert.False(launch.IsPcsx2);
        Assert.True(launch.ShowsDirectOptions);
        Assert.False(launch.ShowsPcsx2Options);
        Assert.Equal(AppStrings.QuickExitTitle, launch.QuickExitTitle);
        Assert.Equal(AppStrings.QuickExitMessage, launch.QuickExitMessage);
        service.SetStatus(status => status.BeginLaunch(), "inscryption");
        Assert.Equal(AppStrings.RunStatusStarting, launch.RunStatusText);
    }

    [AvaloniaFact]
    public void ThePcsx2OptionsDefaultToBatchOnAndFullScreenOffAndAreSavedAsAPcsx2Profile()
    {
        var service = new Pcsx2LaunchService();
        using var launch = Configured(service);

        Assert.True(launch.ExitWithGame);
        Assert.False(launch.StartFullscreen);
        Assert.False(launch.HasEmulator);
        Assert.False(launch.CanSaveOptions);

        launch.ChooseEmulator(Emulator);
        Assert.True(launch.HasEmulator);
        Assert.Equal("pcsx2-qt.exe", launch.EmulatorFileName);
        Assert.True(launch.CanSaveOptions);
        // Chosen but not saved: Launch still waits for a saved PCSX2.
        Assert.Equal(AppStrings.LaunchUnavailableChoosePcsx2, launch.LaunchUnavailableReason);

        launch.StartFullscreen = true;
        launch.ExitWithGame = false;
        launch.SaveLaunchOptionsCommand.Execute(null);
        WaitUntil(() => service.Saved.Count == 1 && !launch.IsProfileBusy, "the options are saved");

        Assert.Equal(
            new GameLaunchProfile(GameId, method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator, startFullscreen: true, exitWithGame: false),
            service.Saved.Single());
        Assert.False(launch.IsDirty);
        Assert.True(launch.CanLaunch);
        Assert.Equal(AppStrings.LaunchOptionsSavedTitle, launch.OptionsMessageTitle);

        launch.ResetLaunchOptionsCommand.Execute(null);
        WaitUntil(() => service.ResetCalls == 1 && !launch.IsProfileBusy, "the options are reset");
        Assert.False(launch.HasEmulator);
        Assert.True(launch.ExitWithGame);
        Assert.False(launch.StartFullscreen);
        Assert.Equal(AppStrings.LaunchUnavailableChoosePcsx2, launch.LaunchUnavailableReason);
    }

    [AvaloniaTheory]
    [InlineData(@"C:\Windows\System32\cmd.exe")]
    [InlineData(@"C:\Emulators\PCSX2\pcsx2.exe")]
    [InlineData(@"C:\pcsx2-qt.exe")]
    [InlineData(@"\\server\share\PCSX2\pcsx2-qt.exe")]
    [InlineData(@"C:\Emulators\PCSX2\pcsx2-qt.exe:stream")]
    public void AProgramThatIsNotAnAllowedPcsx2IsNotTaken(string path)
    {
        var service = new Pcsx2LaunchService();
        using var launch = Configured(service);

        launch.ChooseEmulator(path);

        Assert.False(launch.HasEmulator);
        Assert.False(launch.IsDirty);
        Assert.True(launch.HasOptionsMessage);
        Assert.Equal(StatusTone.Danger, launch.OptionsMessageTone);
        Assert.Equal(AppStrings.LaunchErrorEmulatorNotAllowed, launch.OptionsMessage);
        Assert.DoesNotContain(path, launch.OptionsMessage, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaTheory]
    [MemberData(nameof(Pcsx2Errors))]
    public void EveryPcsx2LaunchErrorIsShownWithItsOwnTextAndNoPath(GameLaunchError error)
    {
        var service = new Pcsx2LaunchService
        {
            Stored = Pcsx2Profile(),
            OnLaunch = _ => Task.FromResult(new GameLaunchResult(error))
        };
        using var launch = Configured(service);

        launch.LaunchCommand.Execute(null);
        WaitUntil(() => launch.HasLaunchError, "the launch error is shown");

        Assert.Equal(GameLaunchViewModel.GetErrorMessage(error), launch.LaunchErrorMessage);
        Assert.DoesNotContain(":\\", launch.LaunchErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("Shadow Tower Abyss (Translated)", launch.LaunchErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PCSX2\\", launch.LaunchErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ThePcsx2ErrorTextsAreDistinctAndNameNoPath()
    {
        var messages = Pcsx2ErrorKinds.Select(GameLaunchViewModel.GetErrorMessage).ToArray();

        Assert.Equal(messages.Length, messages.Distinct(StringComparer.Ordinal).Count());
        Assert.All(messages, message => Assert.DoesNotContain(":\\", message, StringComparison.Ordinal));
        Assert.Equal("PCSX2 is already running. Close it, then launch the game from here.", GameLaunchViewModel.GetErrorMessage(GameLaunchError.EmulatorAlreadyRunning));
    }

    [AvaloniaFact]
    public void ChoosingTheImageRegistersItAndEnablesTheLaunchOnceConfigured()
    {
        var library = new Ps2LibrarySource();
        var service = new Pcsx2LaunchService { Stored = Pcsx2Profile() };
        using var viewModel = CreateMainWindow(library, service);
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        viewModel.SelectedGame = game;
        WaitUntil(() => game.Launch.CanEditOptions, "the options load");

        Assert.True(game.UsesDiscImage);
        Assert.False(game.CanLocateFolder);
        Assert.False(game.HasDiscImage);
        Assert.Equal(AppStrings.DiscImageNotChosen, game.DiscImageFileName);
        Assert.Equal(AppStrings.InstallationDiscImageNotDetectedExplanation, game.InstallationExplanation);
        Assert.False(game.CanLaunch);

        RegisterImage(game, Image);

        Assert.Equal((GameId, Image), library.Registered.Single());
        Assert.True(game.HasDiscImage);
        Assert.Equal("Shadow Tower Abyss (Translated).chd", game.DiscImageFileName);
        Assert.Equal(ImageFolder, game.InstallLocation);
        Assert.Equal(AppStrings.InstallationDiscImageExplanation, game.InstallationExplanation);
        Assert.False(game.ShowDiscImageFolderOnlyNote);
        Assert.True(game.CanLaunch);
        Assert.Equal("Shadow Tower Abyss (Translated).chd", game.Launch.DiscImageFileName);
    }

    [AvaloniaTheory]
    [InlineData(GamePathOperationError.InvalidDiscImage)]
    [InlineData(GamePathOperationError.DiscImageNotFound)]
    [InlineData(GamePathOperationError.DiscImageNotOnFixedDrive)]
    [InlineData(GamePathOperationError.DiscImageInDriveRoot)]
    [InlineData(GamePathOperationError.DiscImageNotSupported)]
    [InlineData(GamePathOperationError.PersistenceUnavailable)]
    public void ARefusedImageIsExplainedWithoutAPathAndChangesNothing(GamePathOperationError error)
    {
        var library = new Ps2LibrarySource { Failure = error };
        using var viewModel = CreateMainWindow(library, new Pcsx2LaunchService());
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);

        RegisterImage(game, Image);

        Assert.True(game.HasPathError);
        Assert.DoesNotContain(":\\", game.PathErrorMessage, StringComparison.Ordinal);
        Assert.False(game.HasDiscImage);
        Assert.False(game.CanLaunch);
        if (error == GamePathOperationError.DiscImageNotOnFixedDrive)
        {
            Assert.Equal(AppStrings.GamePathErrorDiscImageNotOnFixedDrive, game.PathErrorMessage);
        }

        if (error == GamePathOperationError.DiscImageInDriveRoot)
        {
            Assert.Equal(AppStrings.GamePathErrorDiscImageInDriveRoot, game.PathErrorMessage);
            Assert.False(string.IsNullOrWhiteSpace(game.PathErrorMessage));
        }
    }

    [AvaloniaFact]
    public void AnOldFolderOnlyRegistrationAsksForTheImage()
    {
        var library = new Ps2LibrarySource { FolderOnly = true };
        using var viewModel = CreateMainWindow(library, new Pcsx2LaunchService { Stored = Pcsx2Profile() });
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        viewModel.SelectedGame = game;
        WaitUntil(() => game.Launch.CanEditOptions, "the options load");

        Assert.True(game.ShowDiscImageFolderOnlyNote);
        Assert.False(game.HasDiscImage);
        Assert.Equal(AppStrings.LaunchUnavailableChooseDiscImage, game.LaunchUnavailableReason);

        RegisterImage(game, Image);

        Assert.False(game.ShowDiscImageFolderOnlyNote);
        Assert.True(game.CanLaunch);
    }

    [AvaloniaFact]
    public void TheOverviewShowsThePcsx2PanelAndHidesTheDirectOptions()
    {
        var library = new Ps2LibrarySource { Registered = { (GameId, Image) } };
        var service = new Pcsx2LaunchService();
        using var viewModel = CreateMainWindow(library, service);
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        viewModel.SelectedGame = game;
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            WaitUntil(() => game.Launch.CanEditOptions, "the options load");
            var overview = window.GetVisualDescendants().OfType<GameOverviewView>().Single();

            Assert.True(ByName<StackPanel>(overview, "LaunchOptionsSection").IsEffectivelyVisible);
            Assert.True(ByName<StackPanel>(overview, "Pcsx2Options").IsEffectivelyVisible);
            Assert.False(ByName<StackPanel>(overview, "DirectOptions").IsEffectivelyVisible);
            Assert.False(ByAutomationId<TextBox>(overview, "LaunchArgumentsBox").IsEffectivelyVisible);
            Assert.False(ByAutomationId<TextBox>(overview, "WorkingDirectoryBox").IsEffectivelyVisible);
            Assert.False(ByAutomationId<CheckBox>(overview, "AllowMultipleInstancesCheckBox").IsEffectivelyVisible);
            Assert.False(ByAutomationId<CheckBox>(overview, "LaunchThroughSteamCheckBox").IsEffectivelyVisible);

            Assert.True(ByAutomationId<CheckBox>(overview, "ExitWithGameCheckBox").IsChecked);
            Assert.False(ByAutomationId<CheckBox>(overview, "StartFullscreenCheckBox").IsChecked);
            Assert.True(ByAutomationId<CheckBox>(overview, "ExitWithGameCheckBox").IsEffectivelyEnabled);
            Assert.True(ByAutomationId<Button>(overview, "ChoosePcsx2Button").IsEffectivelyEnabled);
            Assert.True(ByAutomationId<Button>(overview, "ChangeDiscImageButton").IsEffectivelyEnabled);
            Assert.True(ByAutomationId<InfoBar>(overview, "Pcsx2ProfileNotice").IsEffectivelyVisible);
            Assert.Equal(AppStrings.Pcsx2ProgramNotChosen, ByAutomationId<TextBlock>(overview, "Pcsx2ProgramName").Text);
            Assert.Equal("Shadow Tower Abyss (Translated).chd", ByAutomationId<TextBlock>(overview, "DiscImageName").Text);

            // Registration is by image: the folder picker is not offered, the image picker is.
            Assert.False(ByAutomationId<Button>(overview, "LocateGameButton").IsVisible);
            var choose = ByAutomationId<Button>(overview, "ChooseDiscImageButton");
            Assert.True(choose.IsEffectivelyVisible);
            Assert.True(choose.IsEffectivelyEnabled);
            Assert.False(ByAutomationId<Button>(overview, "SelectGameExecutableButton").IsVisible);
            Assert.True(ByAutomationId<Control>(overview, "DiscImageRow").IsEffectivelyVisible);

            // Launch is disabled with the reason until PCSX2 is chosen and saved.
            var launchButton = ByAutomationId<Button>(overview, "LaunchButton");
            Assert.False(launchButton.IsEffectivelyEnabled);
            Assert.Equal(AppStrings.LaunchUnavailableChoosePcsx2, ToolTip.GetTip(launchButton));
            Assert.Equal(AppStrings.LaunchUnavailableChoosePcsx2, AutomationProperties.GetHelpText(launchButton));
            Assert.Equal(AppStrings.RunStatusNotConfiguredPcsx2, ByAutomationId<StatusBadge>(overview, "RunStatusBadge").Text);

            game.Launch.ChooseEmulator(Emulator);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("pcsx2-qt.exe", ByAutomationId<TextBlock>(overview, "Pcsx2ProgramName").Text);
            var save = ByAutomationId<Button>(overview, "SaveLaunchOptionsButton");
            Assert.True(save.IsEffectivelyEnabled);
            save.Command!.Execute(null);
            WaitUntil(() => service.Saved.Count == 1 && !game.Launch.IsProfileBusy, "the options are saved");
            Dispatcher.UIThread.RunJobs();

            Assert.True(launchButton.IsEffectivelyEnabled);
            Assert.Equal(AppStrings.LaunchGamePcsx2Help, ToolTip.GetTip(launchButton));
            Assert.Equal(AppStrings.RunStatusStopped, ByAutomationId<StatusBadge>(overview, "RunStatusBadge").Text);

            // A launch error is shown with its fixed text; the PCSX2 quick-exit hint has its own text.
            service.OnLaunch = _ => Task.FromResult(new GameLaunchResult(GameLaunchError.EmulatorAlreadyRunning));
            launchButton.Command!.Execute(null);
            WaitUntil(() => game.Launch.HasLaunchError, "the launch error is shown");
            Dispatcher.UIThread.RunJobs();
            var errorBar = ByAutomationId<InfoBar>(overview, "LaunchErrorBar");
            Assert.True(errorBar.IsEffectivelyVisible);
            Assert.Equal(AppStrings.LaunchErrorEmulatorAlreadyRunning, errorBar.Message);

            service.SetStatus(status => status.BeginLaunch().ProcessStarted().ProcessExited(0, exitedQuickly: true));
            Dispatcher.UIThread.RunJobs();
            var quickExit = ByAutomationId<InfoBar>(overview, "QuickExitBar");
            Assert.True(quickExit.IsEffectivelyVisible);
            Assert.Equal(AppStrings.QuickExitPcsx2Title, quickExit.Title);
            Assert.Equal(AppStrings.QuickExitPcsx2Message, quickExit.Message);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void WhileTheRegistrationIsBlockedTheImageButtonsAreDisabledWithTheReason()
    {
        var library = new Ps2LibrarySource { Registered = { (GameId, Image) } };
        using var viewModel = CreateMainWindow(library, new Pcsx2LaunchService());
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        const string Reason = "Wait until Remove all mods has finished.";
        game.RegistrationBlockedReason = () => Reason;
        game.RefreshRegistrationAvailability();
        viewModel.SelectedGame = game;
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            WaitUntil(() => game.Launch.CanEditOptions, "the options load");
            var overview = window.GetVisualDescendants().OfType<GameOverviewView>().Single();
            foreach (var id in new[] { "ChooseDiscImageButton", "ChangeDiscImageButton" })
            {
                var button = ByAutomationId<Button>(overview, id);
                Assert.False(button.IsEffectivelyEnabled);
                Assert.Equal(Reason, ToolTip.GetTip(button));
                Assert.Equal(Reason, AutomationProperties.GetHelpText(button));
            }

            RegisterImage(game, Image);
            Assert.Equal(Reason, game.PathErrorMessage);
            Assert.Single(library.Registered);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// q69 Low 2: the chosen image is checked off the UI thread. While the check runs (here blocked
    /// until the test lets it finish) the dispatcher keeps running, the registration buttons are
    /// disabled with an explanation and a note says the image is being checked; the result is applied
    /// on the UI thread afterwards.
    /// </summary>
    [AvaloniaFact]
    public void TheImageIsCheckedOffTheUiThreadWithTheRegistrationButtonsDisabledMeanwhile()
    {
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var library = new Ps2LibrarySource { Release = release, Entered = entered };
        using var viewModel = CreateMainWindow(library, new Pcsx2LaunchService { Stored = Pcsx2Profile() });
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        viewModel.SelectedGame = game;
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            WaitUntil(() => game.Launch.CanEditOptions, "the options load");
            var overview = window.GetVisualDescendants().OfType<GameOverviewView>().Single();
            var checkingChanges = 0;
            game.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(GameViewModel.IsCheckingDiscImage))
                {
                    checkingChanges++;
                }
            };

            var check = game.RegisterManualDiscImageAsync(Image);

            // The call returned while the check is still blocked: the UI thread was not held.
            Assert.False(check.IsCompleted);
            Assert.True(entered.Wait(WaitTimeout));
            Assert.False(library.RegisteredOnUiThread);
            Dispatcher.UIThread.RunJobs();
            Assert.False(check.IsCompleted);
            Assert.True(game.IsCheckingDiscImage);
            Assert.False(game.CanChangeRegistration);
            Assert.False(game.HasDiscImage);
            foreach (var id in new[] { "ChooseDiscImageButton", "ChangeDiscImageButton" })
            {
                var button = ByAutomationId<Button>(overview, id);
                Assert.False(button.IsEffectivelyEnabled);
                Assert.Equal(AppStrings.DiscImageChecking, ToolTip.GetTip(button));
                Assert.Equal(AppStrings.DiscImageChecking, AutomationProperties.GetHelpText(button));
            }

            Assert.True(ByAutomationId<TextBlock>(overview, "DiscImageCheckingNote").IsEffectivelyVisible);

            // A second choice while the first is checked is not started.
            var second = game.RegisterManualDiscImageAsync(ImageFolder + @"\Other.iso");
            Assert.True(second.IsCompleted);
            Assert.False(game.HasPathError);

            release.Set();
            WaitUntil(() => check.IsCompleted, "the image check finishes");

            Assert.False(game.IsCheckingDiscImage);
            Assert.True(game.CanChangeRegistration);
            Assert.Equal(AppStrings.ChooseDiscImageHelp, game.ChooseDiscImageHelp);
            Assert.Equal(2, checkingChanges);
            Assert.Equal((GameId, Image), library.Registered.Single());
            Assert.True(game.HasDiscImage);
            Assert.Equal("Shadow Tower Abyss (Translated).chd", game.DiscImageFileName);
            Assert.False(ByAutomationId<TextBlock>(overview, "DiscImageCheckingNote").IsEffectivelyVisible);
            foreach (var id in new[] { "ChooseDiscImageButton", "ChangeDiscImageButton" })
            {
                var button = ByAutomationId<Button>(overview, id);
                Assert.True(button.IsEffectivelyEnabled);
                Assert.Equal(AppStrings.ChooseDiscImageHelp, ToolTip.GetTip(button));
            }
        }
        finally
        {
            release.Set();
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ACheckThatFailsUnexpectedlyIsExplainedWithoutAPathAndEndsTheBusyState()
    {
        var library = new Ps2LibrarySource { Exception = new IOException(@"E:\PS2 Games is gone") };
        using var viewModel = CreateMainWindow(library, new Pcsx2LaunchService());
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);

        RegisterImage(game, Image);

        Assert.False(game.IsCheckingDiscImage);
        Assert.True(game.CanChangeRegistration);
        Assert.Equal(AppStrings.GamePathErrorPersistence, game.PathErrorMessage);
        Assert.DoesNotContain(":\\", game.PathErrorMessage, StringComparison.Ordinal);
        Assert.False(game.HasDiscImage);
    }

    [Fact]
    public void TheImagePickerOffersChdAndIsoAndTheProgramPickerOnlyPcsx2()
    {
        var image = GameOverviewView.DiscImagePickerOptions();
        var imageType = Assert.Single(image.FileTypeFilter!);
        Assert.Equal(["*.chd", "*.iso"], imageType.Patterns);
        Assert.Equal(AppStrings.DiscImageFileType, imageType.Name);
        Assert.Equal(AppStrings.ChooseDiscImageTitle, image.Title);
        Assert.False(image.AllowMultiple);

        var program = GameOverviewView.Pcsx2PickerOptions();
        var programType = Assert.Single(program.FileTypeFilter!);
        Assert.Equal(["pcsx2-qt.exe"], programType.Patterns);
        Assert.Equal(AppStrings.Pcsx2FileType, programType.Name);
        Assert.Equal(AppStrings.ChoosePcsx2Title, program.Title);
        Assert.False(program.AllowMultiple);
    }

    private static GameLaunchProfile Pcsx2Profile() =>
        new(GameId, method: LaunchMethod.Pcsx2, emulatorExecutablePath: Emulator);

    private static GameLaunchViewModel Configured(Pcsx2LaunchService service)
    {
        var launch = new GameLaunchViewModel(GameId, service);
        launch.UpdateInstallation(GameInstallationState.ManualPathRegistered, hasExecutable: false, Image);
        LoadOptions(launch);
        return launch;
    }

    private static MainWindowViewModel CreateMainWindow(IGameLibrarySource library, IGameLaunchService service) =>
        new(NullLogger<MainWindowViewModel>.Instance, new TestLoggingStatus(), library, launcher: service);

    /// <summary>Chooses an image as the picker does and waits, pumping the dispatcher, until the check has finished.</summary>
    private static void RegisterImage(GameViewModel game, string path)
    {
        var check = game.RegisterManualDiscImageAsync(path);
        WaitUntil(() => check.IsCompleted, "the image check finishes");
        check.GetAwaiter().GetResult();
    }

    private static void LoadOptions(GameLaunchViewModel launch)
    {
        launch.EnsureProfileLoaded();
        WaitUntil(() => launch.CanEditOptions, "the options load");
    }

    private static T ByAutomationId<T>(Control root, string automationId)
        where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(control => AutomationProperties.GetAutomationId(control) == automationId);

    private static T ByName<T>(Control root, string name)
        where T : Control =>
        root.GetVisualDescendants().OfType<T>().First(control => control.Name == name);

    private static void WaitUntil(Func<bool> condition, string description)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            if (elapsed.Elapsed > WaitTimeout)
            {
                Assert.Fail($"Timed out waiting until {description}.");
            }

            Thread.Sleep(5);
        }
    }

    /// <summary>
    /// The library with Shadow Tower Abyss unregistered, registered by an old folder only, or by an
    /// image; registrations are recorded, never written.
    /// </summary>
    internal sealed class Ps2LibrarySource : IGameLibrarySource
    {
        public List<(string GameId, string Path)> Registered { get; } = [];

        public bool FolderOnly { get; init; }

        /// <summary>The registered image is reported unavailable (gone, or not on a fixed drive).</summary>
        public bool ImageUnavailable { get; init; }

        public GamePathOperationError Failure { get; init; }

        /// <summary>When set, the registration waits until it is set (q69 Low 2).</summary>
        public ManualResetEventSlim? Release { get; init; }

        /// <summary>Set when the registration has started.</summary>
        public ManualResetEventSlim? Entered { get; init; }

        /// <summary>Thrown by the registration, as an unexpected failure of the check.</summary>
        public Exception? Exception { get; init; }

        public bool RegisteredOnUiThread { get; private set; }

        public int DiscoveryWarningCount => 0;

        public IReadOnlyList<LibraryGame> GetGames() => SupportedGameCatalog.GetGames()
            .Select(game =>
            {
                if (game.Id != GameId)
                {
                    return game;
                }

                if (Registered.LastOrDefault(entry => entry.GameId == GameId) is { Path: { } image })
                {
                    return WithInstallation(
                        game,
                        ImageUnavailable ? GameInstallationState.ManualPathUnavailable : GameInstallationState.ManualPathRegistered,
                        System.IO.Path.GetDirectoryName(image),
                        image);
                }

                return FolderOnly
                    ? WithInstallation(game, GameInstallationState.ManualPathRegistered, ImageFolder, null)
                    : game;
            })
            .ToArray();

        public GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath) =>
            GamePathOperationResult.Failure(GamePathOperationError.PersistenceUnavailable);

        public GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath) =>
            GamePathOperationResult.Failure(GamePathOperationError.PersistenceUnavailable);

        public GamePathOperationResult RegisterManualDiscImage(string gameId, string discImagePath)
        {
            RegisteredOnUiThread = Dispatcher.UIThread.CheckAccess();
            Entered?.Set();
            if (Release is not null && !Release.Wait(WaitTimeout))
            {
                throw new TimeoutException("The test did not release the image check.");
            }

            if (Exception is not null)
            {
                throw Exception;
            }

            if (Failure != GamePathOperationError.None)
            {
                return GamePathOperationResult.Failure(Failure);
            }

            Registered.Add((gameId, discImagePath));
            return GamePathOperationResult.Success(new GameInstallation(
                gameId, System.IO.Path.GetDirectoryName(discImagePath)!, GameInstallationOrigin.Manual, isAvailable: true, discImagePath: discImagePath));
        }

        public GamePathOperationResult RemoveManualRegistration(string gameId) =>
            GamePathOperationResult.Failure(GamePathOperationError.PersistenceUnavailable);

        private static LibraryGame WithInstallation(LibraryGame game, GameInstallationState state, string? folder, string? image) => new(
            game.Id, game.Title, game.Developer, game.ReleaseYear, game.Artwork, state, folder, discImagePath: image);
    }

    /// <summary>A launch service that supports the three library games; statuses, launches and options are scripted.</summary>
    internal sealed class Pcsx2LaunchService : IGameLaunchService
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, GameRunStatus> _statuses = new(StringComparer.Ordinal);
        private readonly List<GameLaunchProfile> _saved = [];
        private int _launchCalls;
        private int _resetCalls;

        public event EventHandler<GameRunStatusChangedEventArgs>? StatusChanged;

        public GameLaunchProfile? Stored { get; set; }

        public Func<string, Task<GameLaunchResult>>? OnLaunch { get; set; }

        public int LaunchCalls => Volatile.Read(ref _launchCalls);

        public int ResetCalls => Volatile.Read(ref _resetCalls);

        public IReadOnlyList<GameLaunchProfile> Saved
        {
            get
            {
                lock (_gate)
                {
                    return [.. _saved];
                }
            }
        }

        public void SetStatus(Func<GameRunStatus, GameRunStatus> change, string gameId = GameId)
        {
            GameRunStatus status;
            lock (_gate)
            {
                status = change(GetStatus(gameId));
                _statuses[gameId] = status;
            }

            StatusChanged?.Invoke(this, new GameRunStatusChangedEventArgs(gameId, status));
        }

        public bool IsLaunchSupported(string gameId) => EmulatedGames.IsLaunchable(gameId);

        public GameRunStatus GetStatus(string gameId)
        {
            lock (_gate)
            {
                return _statuses.TryGetValue(gameId, out var status) ? status : GameRunStatus.Stopped;
            }
        }

        public Task<GameLaunchResult> LaunchAsync(string gameId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _launchCalls);
            return OnLaunch?.Invoke(gameId) ?? Task.FromResult(GameLaunchResult.Success);
        }

        public LaunchProfileLookup GetProfile(string gameId) =>
            Stored is { } stored && stored.GameId == gameId
                ? new LaunchProfileLookup(stored, GameLaunchError.None, IsStored: true)
                : new LaunchProfileLookup(GameLaunchProfile.CreateDefault(gameId), GameLaunchError.None, IsStored: false);

        public GameLaunchError SaveProfile(GameLaunchProfile profile)
        {
            var error = GameLaunchProfileRules.Validate(profile);
            if (error == GameLaunchError.None)
            {
                lock (_gate)
                {
                    _saved.Add(profile);
                }
            }

            return error;
        }

        public GameLaunchError ResetProfile(string gameId)
        {
            Interlocked.Increment(ref _resetCalls);
            return GameLaunchError.None;
        }
    }
}
