using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Controls;
using Launcher.App.Library;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Core.Installations;
using Launcher.Core.Launching;
using Launcher.Infrastructure.Launching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

public sealed class LaunchUiTests
{
    private const string GameId = "inscryption";
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public void ArgumentLinesRoundTripExactly()
    {
        string[][] cases =
        [
            [],
            [""],
            ["", ""],
            ["-windowed"],
            ["a", ""],
            ["", "b"],
            ["x", "", "y"],
            ["two words", "\"quoted\"", "trailing\\", "ünïcødé ✓", "&^>|<", "%PATH%", "$(whoami)", "`tick`"]
        ];
        foreach (var arguments in cases)
        {
            var text = GameLaunchViewModel.FormatArguments(arguments);
            Assert.Equal(arguments, GameLaunchViewModel.ParseArguments(text).ToArray());
        }

        Assert.Empty(GameLaunchViewModel.ParseArguments(null));
        Assert.Empty(GameLaunchViewModel.ParseArguments(string.Empty));
        Assert.Equal([""], GameLaunchViewModel.ParseArguments("\n").ToArray());
        Assert.Equal(["a", "b"], GameLaunchViewModel.ParseArguments("a\r\nb\r\n").ToArray());
        Assert.Equal(["a", "b"], GameLaunchViewModel.ParseArguments("a\rb").ToArray());
        Assert.Equal([" a ", "\tb"], GameLaunchViewModel.ParseArguments(" a \n\tb").ToArray());
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(3, "3")]
    [InlineData(int.MaxValue, "2147483647")]
    [InlineData(-1, "0xFFFFFFFF")]
    [InlineData(unchecked((int)0xC0000005), "0xC0000005")]
    public void ExitCodesAreShownAsReported(int exitCode, string expected)
    {
        Assert.Equal(expected, GameLaunchViewModel.FormatExitCode(exitCode));
    }

    [Fact]
    public void EveryLaunchErrorHasItsOwnCompleteMessage()
    {
        var errors = Enum.GetValues<GameLaunchError>().Where(error => error != GameLaunchError.None).ToArray();
        var messages = errors.Select(GameLaunchViewModel.GetErrorMessage).ToArray();

        Assert.All(messages, message =>
        {
            Assert.False(string.IsNullOrWhiteSpace(message));
            Assert.DoesNotContain("{", message, StringComparison.Ordinal);
        });
        Assert.Equal(messages.Length, messages.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains("32", GameLaunchViewModel.GetErrorMessage(GameLaunchError.InvalidArguments), StringComparison.Ordinal);
        Assert.Throws<ArgumentOutOfRangeException>(() => GameLaunchViewModel.GetErrorMessage(GameLaunchError.None));
        Assert.Throws<ArgumentOutOfRangeException>(() => GameLaunchViewModel.GetErrorMessage((GameLaunchError)999));
    }

    /// <summary>ADR 0012, O7: an unverified Steam client has its own text, which names no path and says what to do.</summary>
    [Fact]
    public void AnUnverifiedSteamClientHasItsOwnMessage()
    {
        var message = GameLaunchViewModel.GetErrorMessage(GameLaunchError.SteamClientNotVerified);

        Assert.Equal(AppStrings.LaunchErrorSteamClientNotVerified, message);
        Assert.NotEqual(GameLaunchViewModel.GetErrorMessage(GameLaunchError.SteamClientNotAllowed), message);
        Assert.Contains("Valve", message, StringComparison.Ordinal);
        Assert.Contains("reinstall Steam", message, StringComparison.Ordinal);
        Assert.DoesNotContain(":\\", message, StringComparison.Ordinal);
        Assert.DoesNotContain("steam.exe", message, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact]
    public void RunStatusTextToneAndLaunchAvailabilityFollowTheService()
    {
        var service = new FakeGameLaunchService();
        using var launch = CreateLaunchable(service);

        AssertStatus(launch, AppStrings.RunStatusStopped, StatusTone.Neutral, canLaunch: true);
        Assert.Equal(AppStrings.LaunchGameHelp, launch.LaunchToolTip);
        Assert.Equal(string.Empty, launch.LaunchUnavailableReason);
        Assert.Equal(AppStrings.LaunchGame, launch.LaunchButtonText);

        service.SetStatus(GameId, status => status.BeginLaunch());
        AssertStatus(launch, AppStrings.RunStatusStarting, StatusTone.Info, canLaunch: false);
        Assert.True(launch.IsStarting);
        Assert.Equal(AppStrings.LaunchGameStarting, launch.LaunchButtonText);
        Assert.Equal(AppStrings.LaunchUnavailableStarting, launch.LaunchUnavailableReason);

        service.SetStatus(GameId, status => status.ProcessStarted());
        AssertStatus(launch, AppStrings.RunStatusRunning, StatusTone.Success, canLaunch: false);
        Assert.Equal(AppStrings.LaunchUnavailableRunning, launch.LaunchUnavailableReason);
        Assert.Equal(AppStrings.LaunchUnavailableRunning, launch.LaunchToolTip);

        service.SetStatus(GameId, status => status.ProcessStarted());
        AssertStatus(launch, AppStrings.Format(AppStrings.RunStatusRunningInstances, 2), StatusTone.Success, canLaunch: false);

        service.SetStatus(GameId, status => status.ProcessExited(5, exitedQuickly: true));
        AssertStatus(launch, AppStrings.RunStatusRunning, StatusTone.Success, canLaunch: false);
        Assert.False(launch.ShowQuickExitHint);

        service.SetStatus(GameId, status => status.ProcessExited(0, exitedQuickly: false));
        AssertStatus(launch, AppStrings.Format(AppStrings.RunStatusExited, "0"), StatusTone.Neutral, canLaunch: true);
        Assert.False(launch.ShowQuickExitHint);

        service.SetStatus(GameId, status => status.BeginLaunch().ProcessStarted().ProcessExited(unchecked((int)0xC0000005), exitedQuickly: true));
        AssertStatus(launch, AppStrings.Format(AppStrings.RunStatusExited, "0xC0000005"), StatusTone.Warning, canLaunch: true);
        Assert.True(launch.ShowQuickExitHint);

        service.SetStatus(GameId, status => status.BeginLaunch().ProcessStarted().ProcessExited(null, exitedQuickly: false));
        AssertStatus(launch, AppStrings.RunStatusExitedUnknown, StatusTone.Neutral, canLaunch: true);

        service.SetStatus(GameId, status => status.BeginLaunch().LaunchFailed(GameLaunchError.AccessDenied));
        AssertStatus(launch, AppStrings.RunStatusFailed, StatusTone.Danger, canLaunch: true);
        Assert.Equal(AppStrings.RunStatusScope, launch.RunStatusHelp);
    }

    [AvaloniaFact]
    public void EachBlockedLaunchExplainsWhy()
    {
        using (var withoutService = new GameLaunchViewModel(GameId, service: null))
        {
            withoutService.UpdateInstallation(GameInstallationState.ManualPathRegistered, hasExecutable: true);
            Assert.False(withoutService.IsSupported);
            Assert.False(withoutService.CanLaunch);
            Assert.Equal(AppStrings.LaunchUnavailable, withoutService.LaunchUnavailableReason);
            Assert.Equal(AppStrings.LaunchUnavailable, withoutService.LaunchToolTip);
            withoutService.EnsureProfileLoaded();
            Assert.False(withoutService.CanEditOptions);
        }

        var service = new FakeGameLaunchService();
        using (var shadowTower = new GameLaunchViewModel("shadow-tower-abyss", service))
        {
            shadowTower.UpdateInstallation(GameInstallationState.ManualPathRegistered, hasExecutable: false);
            Assert.False(shadowTower.IsSupported);
            Assert.Equal(AppStrings.LaunchUnavailableNotSupported, shadowTower.LaunchUnavailableReason);
            shadowTower.EnsureProfileLoaded();
            Assert.Equal(0, service.ProfileReads);
        }

        using var launch = new GameLaunchViewModel(GameId, service);
        Assert.True(launch.IsSupported);
        Assert.Equal(AppStrings.LaunchUnavailableNoInstallation, launch.LaunchUnavailableReason);
        launch.UpdateInstallation(GameInstallationState.ManualPathUnavailable, hasExecutable: true);
        Assert.Equal(AppStrings.LaunchUnavailableFolderUnavailable, launch.LaunchUnavailableReason);
        launch.UpdateInstallation(GameInstallationState.SteamDetected, hasExecutable: false);
        Assert.Equal(AppStrings.LaunchUnavailableNoExecutable, launch.LaunchUnavailableReason);
        launch.UpdateInstallation(GameInstallationState.SteamDetected, hasExecutable: true);
        Assert.True(launch.CanLaunch);
        launch.UpdateInstallation(GameInstallationState.NotDetected, hasExecutable: false);
        Assert.False(launch.CanLaunch);
    }

    [AvaloniaFact]
    public void OnlyTheSavedMultipleInstanceSettingAllowsAnotherLaunchWhileRunning()
    {
        var service = new FakeGameLaunchService
        {
            OnGetProfile = id => new LaunchProfileLookup(new GameLaunchProfile(id, allowMultipleInstances: true), GameLaunchError.None, IsStored: true)
        };
        using var launch = CreateLaunchable(service);
        LoadOptions(launch);
        service.SetStatus(GameId, status => status.BeginLaunch().ProcessStarted());

        Assert.True(launch.CanLaunch);
        launch.AllowMultipleInstances = false;
        Assert.True(launch.CanLaunch);

        launch.SaveLaunchOptionsCommand.Execute(null);
        WaitUntil(() => !launch.IsProfileBusy && launch.HasOptionsMessage, "the options are saved");
        Assert.False(launch.CanLaunch);
        Assert.Equal(AppStrings.LaunchUnavailableRunning, launch.LaunchUnavailableReason);

        launch.AllowMultipleInstances = true;
        Assert.False(launch.CanLaunch);
    }

    [AvaloniaFact]
    public void LaunchingReturnsAtOnceAndIgnoresRepeatedClicksUntilTheServiceAnswers()
    {
        var service = new FakeGameLaunchService();
        var pending = new TaskCompletionSource<GameLaunchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.OnLaunch = id =>
        {
            service.SetStatus(id, status => status.BeginLaunch());
            return pending.Task;
        };
        using var launch = CreateLaunchable(service);

        var elapsed = Stopwatch.StartNew();
        launch.LaunchCommand.Execute(null);
        launch.LaunchCommand.Execute(null);
        elapsed.Stop();

        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2), $"Launching blocked the UI thread for {elapsed.Elapsed}.");
        Assert.Equal(1, service.LaunchCalls);
        Assert.True(launch.IsStarting);
        Assert.False(launch.CanLaunch);
        Assert.Equal(AppStrings.RunStatusStarting, launch.RunStatusText);

        var dispatcherRan = false;
        Dispatcher.UIThread.Post(() => dispatcherRan = true);
        WaitUntil(() => dispatcherRan, "the UI thread runs other work during the launch");
        Assert.True(launch.IsStarting);

        service.SetStatus(GameId, status => status.ProcessStarted());
        pending.SetResult(GameLaunchResult.Success);
        WaitUntil(() => !launch.IsStarting, "the launch finishes");

        Assert.Equal(GameRunState.Running, launch.RunState);
        Assert.False(launch.HasLaunchError);
        Assert.Equal(AppStrings.LaunchGame, launch.LaunchButtonText);
        Assert.Equal(1, service.LaunchCalls);
    }

    [AvaloniaFact]
    public void LaunchFailuresAreShownAndCancellationIsNot()
    {
        var service = new FakeGameLaunchService();
        service.OnLaunch = id =>
        {
            service.SetStatus(id, status => status.BeginLaunch().LaunchFailed(GameLaunchError.WorkingDirectoryNotFound));
            return Task.FromResult(new GameLaunchResult(GameLaunchError.WorkingDirectoryNotFound));
        };
        using var launch = CreateLaunchable(service);

        launch.LaunchCommand.Execute(null);
        WaitUntil(() => launch.HasLaunchError, "the failure is shown");
        Assert.Equal(GameLaunchViewModel.GetErrorMessage(GameLaunchError.WorkingDirectoryNotFound), launch.LaunchErrorMessage);
        Assert.Equal(GameRunState.Failed, launch.RunState);
        Assert.True(launch.CanLaunch);

        service.OnLaunch = _ => Task.FromResult(new GameLaunchResult(GameLaunchError.Cancelled));
        launch.LaunchCommand.Execute(null);
        WaitUntil(() => !launch.IsStarting, "the cancelled launch ends");
        Assert.False(launch.HasLaunchError);
        Assert.Equal(string.Empty, launch.LaunchErrorMessage);
    }

    [AvaloniaFact]
    public void UnexpectedLaunchExceptionsBecomeAFailureWithoutLoggingDetails()
    {
        const string Secret = @"C:\Users\Someone\Secret Game\game.exe --token=hunter2";
        var logger = new CapturingLogger();
        var service = new FakeGameLaunchService
        {
            OnLaunch = _ => Task.FromException<GameLaunchResult>(new IOException(Secret))
        };
        using var launch = new GameLaunchViewModel(GameId, service, logger);
        launch.UpdateInstallation(GameInstallationState.ManualPathRegistered, hasExecutable: true);

        launch.LaunchCommand.Execute(null);
        WaitUntil(() => launch.HasLaunchError, "the failure is shown");

        Assert.Equal(GameLaunchViewModel.GetErrorMessage(GameLaunchError.StartFailed), launch.LaunchErrorMessage);
        Assert.DoesNotContain("Secret", launch.LaunchErrorMessage, StringComparison.OrdinalIgnoreCase);
        var entry = Assert.Single(logger.Entries);
        Assert.Contains(typeof(IOException).FullName!, entry, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret", entry, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hunter2", entry, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\", entry, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void StatusChangesFromOtherThreadsAreAppliedOnTheUiThread()
    {
        var service = new FakeGameLaunchService();
        using var launch = CreateLaunchable(service);
        var changesOffTheUiThread = 0;
        launch.PropertyChanged += (_, _) =>
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Interlocked.Increment(ref changesOffTheUiThread);
            }
        };

        RunOnAnotherThread(() => service.SetStatus("skul", status => status.BeginLaunch().ProcessStarted()));
        RunOnAnotherThread(() => service.SetStatus(GameId, status => status.BeginLaunch().ProcessStarted()));
        Assert.Equal(GameRunState.Stopped, launch.RunState);

        WaitUntil(() => launch.RunState == GameRunState.Running, "the change reaches the UI thread");
        Assert.Equal(0, changesOffTheUiThread);

        RunOnAnotherThread(() => service.SetStatus(GameId, status => status.ProcessExited(0, exitedQuickly: false)));
        WaitUntil(() => launch.RunState == GameRunState.Exited, "the exit reaches the UI thread");
        Assert.Equal(0, changesOffTheUiThread);

        launch.Dispose();
        RunOnAnotherThread(() => service.SetStatus(GameId, status => status.BeginLaunch().ProcessStarted()));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(GameRunState.Exited, launch.RunState);
        Assert.Equal(0, service.SubscriberCount);
    }

    /// <summary>A dedicated thread, because waiting on a task can run it inline on the UI thread.</summary>
    private static void RunOnAnotherThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.Start();
        Assert.True(thread.Join(WaitTimeout));
        if (failure is not null)
        {
            throw new InvalidOperationException("The background action failed.", failure);
        }
    }

    [AvaloniaFact]
    public void LaunchOptionsLoadInTheBackgroundAndTrackUnsavedChanges()
    {
        using var gate = new ManualResetEventSlim(false);
        var stored = new GameLaunchProfile(GameId, ["-windowed", "two words"], @"D:\Games\Inscryption\Data", allowMultipleInstances: true);
        var service = new FakeGameLaunchService
        {
            OnGetProfile = _ =>
            {
                Assert.True(gate.Wait(WaitTimeout));
                return new LaunchProfileLookup(stored, GameLaunchError.None, IsStored: true);
            }
        };
        using var launch = CreateLaunchable(service);

        launch.EnsureProfileLoaded();
        Assert.True(launch.IsProfileBusy);
        Assert.False(launch.CanEditOptions);
        Assert.False(launch.CanSaveOptions);
        Assert.True(launch.CanLaunch);
        gate.Set();
        WaitUntil(() => launch.CanEditOptions, "the options load");

        launch.EnsureProfileLoaded();
        Assert.Equal(1, service.ProfileReads);
        Assert.Equal("-windowed\ntwo words", launch.ArgumentsText);
        Assert.Equal(stored.WorkingDirectory, launch.WorkingDirectoryText);
        Assert.True(launch.AllowMultipleInstances);
        Assert.False(launch.IsDirty);
        Assert.False(launch.CanSaveOptions);
        Assert.True(launch.CanResetOptions);
        Assert.False(launch.HasOptionsMessage);

        launch.ArgumentsText = "-windowed\r\ntwo words\r\n";
        Assert.False(launch.IsDirty);
        launch.WorkingDirectoryText = "   ";
        Assert.True(launch.IsDirty);
        launch.WorkingDirectoryText = stored.WorkingDirectory!;
        launch.ArgumentsText = "x\n\ny\n\n";
        Assert.True(launch.CanSaveOptions);

        launch.SaveLaunchOptionsCommand.Execute(null);
        WaitUntil(() => !launch.IsProfileBusy && launch.HasOptionsMessage, "the options are saved");
        var saved = Assert.Single(service.SavedProfiles);
        Assert.Equal(new GameLaunchProfile(GameId, ["x", "", "y", ""], stored.WorkingDirectory, true), saved);
        Assert.Equal(StatusTone.Success, launch.OptionsMessageTone);
        Assert.Equal(AppStrings.LaunchOptionsSavedTitle, launch.OptionsMessageTitle);
        Assert.False(launch.IsDirty);

        service.SaveResult = GameLaunchError.InvalidArguments;
        launch.ArgumentsText = new string('a', 300);
        launch.SaveLaunchOptionsCommand.Execute(null);
        WaitUntil(() => !launch.IsProfileBusy && launch.OptionsMessageTone == StatusTone.Danger, "the rejected save is reported");
        Assert.Equal(AppStrings.LaunchOptionsNotSavedTitle, launch.OptionsMessageTitle);
        Assert.Equal(GameLaunchViewModel.GetErrorMessage(GameLaunchError.InvalidArguments), launch.OptionsMessage);
        Assert.True(launch.IsDirty);

        launch.ResetLaunchOptionsCommand.Execute(null);
        WaitUntil(() => !launch.IsProfileBusy && launch.OptionsMessageTone == StatusTone.Success, "the options are reset");
        Assert.Equal(1, service.ResetCalls);
        Assert.Equal(AppStrings.LaunchOptionsResetTitle, launch.OptionsMessageTitle);
        Assert.Equal(string.Empty, launch.ArgumentsText);
        Assert.Equal(string.Empty, launch.WorkingDirectoryText);
        Assert.False(launch.AllowMultipleInstances);
        Assert.False(launch.IsDirty);
        Assert.False(launch.CanResetOptions);
    }

    [AvaloniaFact]
    public void DamagedOrUnreadableLaunchOptionsAreReportedAndStillEditable()
    {
        var damaged = new FakeGameLaunchService
        {
            OnGetProfile = id => new LaunchProfileLookup(GameLaunchProfile.CreateDefault(id), GameLaunchError.InvalidProfile, IsStored: true)
        };
        using (var launch = CreateLaunchable(damaged))
        {
            LoadOptions(launch);
            Assert.Equal(StatusTone.Warning, launch.OptionsMessageTone);
            Assert.Equal(AppStrings.LaunchOptionsDamagedTitle, launch.OptionsMessageTitle);
            Assert.Equal(GameLaunchViewModel.GetErrorMessage(GameLaunchError.InvalidProfile), launch.OptionsMessage);
            Assert.True(launch.CanResetOptions);
        }

        var unreadable = new FakeGameLaunchService { OnGetProfile = _ => throw new InvalidOperationException(@"C:\private") };
        using (var launch = CreateLaunchable(unreadable))
        {
            LoadOptions(launch);
            Assert.Equal(StatusTone.Danger, launch.OptionsMessageTone);
            Assert.Equal(AppStrings.LaunchOptionsUnavailableTitle, launch.OptionsMessageTitle);
            Assert.Equal(GameLaunchViewModel.GetErrorMessage(GameLaunchError.ProfileUnavailable), launch.OptionsMessage);
            Assert.True(launch.CanEditOptions);
            Assert.Equal(string.Empty, launch.ArgumentsText);
        }

        var saveThrows = new FakeGameLaunchService { OnSave = _ => throw new IOException("disk") };
        using (var launch = CreateLaunchable(saveThrows))
        {
            LoadOptions(launch);
            launch.ShowOptionsPickerError(AppStrings.GamePathPickerFailed);
            Assert.Equal(AppStrings.LaunchOptionsPickerFailedTitle, launch.OptionsMessageTitle);
            launch.AllowMultipleInstances = true;
            launch.SaveLaunchOptionsCommand.Execute(null);
            WaitUntil(() => !launch.IsProfileBusy && launch.OptionsMessageTitle == AppStrings.LaunchOptionsNotSavedTitle, "the failed save is reported");
            Assert.Equal(GameLaunchViewModel.GetErrorMessage(GameLaunchError.ProfileUnavailable), launch.OptionsMessage);
            Assert.True(launch.IsDirty);
        }
    }

    [AvaloniaFact]
    public void TheOverviewShowsRunStatusAndLaunchOptionsAndLaunchesFromTheKeyboard()
    {
        var pending = new TaskCompletionSource<GameLaunchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new FakeGameLaunchService
        {
            OnGetProfile = id => new LaunchProfileLookup(new GameLaunchProfile(id, ["-windowed"]), GameLaunchError.None, IsStored: true)
        };
        service.OnLaunch = id =>
        {
            service.SetStatus(id, status => status.BeginLaunch());
            return pending.Task;
        };
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance, new TestLoggingStatus(), new RegisteredLibrarySource(), launcher: service);
        var game = viewModel.Games[0];
        viewModel.SelectedGame = game;
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            var overview = FindOverview(window, viewModel);
            WaitUntil(() => game.Launch.CanEditOptions, "the launch options load");

            var launchButton = FindByAutomationId<Button>(overview, "LaunchButton");
            var badge = FindByAutomationId<StatusBadge>(overview, "RunStatusBadge");
            var arguments = FindByAutomationId<TextBox>(overview, "LaunchArgumentsBox");
            var workingDirectory = FindByAutomationId<TextBox>(overview, "WorkingDirectoryBox");
            var multiple = FindByAutomationId<CheckBox>(overview, "AllowMultipleInstancesCheckBox");
            var save = FindByAutomationId<Button>(overview, "SaveLaunchOptionsButton");
            var reset = FindByAutomationId<Button>(overview, "ResetLaunchOptionsButton");
            Assert.True(FindByAutomationId<Button>(overview, "BrowseWorkingDirectoryButton").IsEnabled);
            Assert.True(FindByName<StackPanel>(overview, "LaunchOptionsSection").IsEffectivelyVisible);

            Assert.True(launchButton.IsEnabled);
            Assert.Equal(AppStrings.LaunchGameHelp, ToolTip.GetTip(launchButton));
            Assert.Equal(AppStrings.LaunchGameHelp, AutomationProperties.GetHelpText(launchButton));
            Assert.True(badge.IsEffectivelyVisible);
            Assert.Equal(AppStrings.RunStatusStopped, badge.Text);
            Assert.Equal(AppStrings.RunStatusStopped, AutomationProperties.GetName(badge));
            Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(badge));
            var launchPeer = ControlAutomationPeer.CreatePeerForElement(launchButton);
            var badgePeer = ControlAutomationPeer.CreatePeerForElement(badge);
            Assert.Equal(AppStrings.LaunchGame, launchPeer.GetName());
            Assert.True(badgePeer.IsControlElement());
            Assert.Equal(AutomationControlType.Text, badgePeer.GetAutomationControlType());
            Assert.Equal(AppStrings.RunStatusStopped, badgePeer.GetName());
            Assert.Equal(AutomationLiveSetting.Polite, badgePeer.GetLiveSetting());
            Assert.True(ControlAutomationPeer.CreatePeerForElement(FindByAutomationId<InfoBar>(overview, "LaunchErrorBar")).IsControlElement());
            Assert.True(ControlAutomationPeer.CreatePeerForElement(FindByAutomationId<InfoBar>(overview, "LaunchOptionsMessage")).IsControlElement());
            Assert.Equal("-windowed", arguments.Text);
            Assert.True(arguments.AcceptsReturn);
            Assert.Equal(AppStrings.LaunchArgumentsLabel, AutomationProperties.GetName(arguments));
            Assert.Equal(AppStrings.WorkingDirectoryLabel, AutomationProperties.GetName(workingDirectory));
            Assert.True(arguments.IsEnabled && workingDirectory.IsEnabled && multiple.IsEnabled);
            Assert.False(save.IsEnabled);
            Assert.True(reset.IsEnabled);

            arguments.Text = "-windowed\n-skip-intro";
            Assert.Equal(["-windowed", "-skip-intro"], GameLaunchViewModel.ParseArguments(game.Launch.ArgumentsText).ToArray());
            Assert.True(save.IsEnabled);
            multiple.IsChecked = true;
            Assert.True(game.Launch.AllowMultipleInstances);

            Assert.True(launchButton.Focus());
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, service.LaunchCalls);
            Assert.False(launchButton.IsEnabled);
            Assert.Equal(AppStrings.RunStatusStarting, badge.Text);
            Assert.Equal(AppStrings.RunStatusStarting, badgePeer.GetName());
            Assert.Equal(AppStrings.LaunchGameStarting, launchPeer.GetName());
            Assert.Equal(AppStrings.LaunchUnavailableStarting, ToolTip.GetTip(launchButton));

            service.SetStatus(GameId, status => status.ProcessStarted());
            pending.SetResult(GameLaunchResult.Success);
            WaitUntil(() => !game.Launch.IsStarting, "the launch finishes");
            Assert.Equal(AppStrings.RunStatusRunning, badge.Text);
            Assert.False(launchButton.IsEnabled);
            Assert.Equal(AppStrings.LaunchUnavailableRunning, ToolTip.GetTip(launchButton));
            Assert.False(FindByAutomationId<InfoBar>(overview, "LaunchErrorBar").IsVisible);

            service.SetStatus(GameId, status => status.ProcessExited(1, exitedQuickly: true));
            Assert.Equal(AppStrings.Format(AppStrings.RunStatusExited, "1"), badge.Text);
            Assert.True(FindByAutomationId<InfoBar>(overview, "QuickExitBar").IsEffectivelyVisible);
            Assert.Equal(AppStrings.QuickExitTitle, ControlAutomationPeer.CreatePeerForElement(FindByAutomationId<InfoBar>(overview, "QuickExitBar")).GetName());
            Assert.True(launchButton.IsEnabled);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void AGameTheLaunchServiceDoesNotSupportHasNoLaunchStatusOrOptions()
    {
        var service = new FakeGameLaunchService();
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance, new TestLoggingStatus(), new RegisteredLibrarySource(), launcher: service);
        var game = viewModel.Games[2];
        viewModel.SelectedGame = game;
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            var overview = FindOverview(window, viewModel);
            var launchButton = FindByAutomationId<Button>(overview, "LaunchButton");

            Assert.False(launchButton.IsEnabled);
            Assert.Equal(AppStrings.LaunchUnavailableNotSupported, ToolTip.GetTip(launchButton));
            Assert.False(FindByAutomationId<StatusBadge>(overview, "RunStatusBadge").IsVisible);
            Assert.False(FindByName<StackPanel>(overview, "LaunchOptionsSection").IsVisible);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, service.ProfileReads);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ADetectedExecutableIsExplainedAndAUserSelectedOneIsNot()
    {
        foreach (var detected in new[] { true, false })
        {
            using var viewModel = new MainWindowViewModel(
                NullLogger<MainWindowViewModel>.Instance,
                new TestLoggingStatus(),
                new RegisteredLibrarySource(executableDetected: detected),
                launcher: new FakeGameLaunchService());
            var game = viewModel.Games[0];
            viewModel.SelectedGame = game;
            var window = new MainWindow(viewModel);
            window.Show();
            try
            {
                var overview = FindOverview(window, viewModel);
                var note = FindByAutomationId<TextBlock>(overview, "ExecutableDetectedNote");

                Assert.Equal(detected, note.IsEffectivelyVisible);
                Assert.Equal(AppStrings.ExecutableDetectedNote, note.Text);
                Assert.True(game.CanLaunch);
                Assert.True(FindByAutomationId<Button>(overview, "SelectGameExecutableButton").IsEffectivelyVisible);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaFact]
    public void FormControlsUseTheDesignTokensInEachState()
    {
        var text = new TextBox { Text = "-windowed" };
        var disabledText = new TextBox { IsEnabled = false };
        var off = new CheckBox { Content = "Off" };
        var on = new CheckBox { Content = "On", IsChecked = true };
        var disabledOff = new CheckBox { Content = "Disabled off", IsEnabled = false };
        var disabledOn = new CheckBox { Content = "Disabled on", IsChecked = true, IsEnabled = false };
        var window = new Window
        {
            Width = 400,
            Height = 400,
            Content = new StackPanel { Spacing = 8, Children = { text, disabledText, off, on, disabledOff, disabledOn } }
        };
        window.Show();
        try
        {
            var textBorder = FindByName<Border>(text, "PART_BorderElement");
            AssertToken(window, "Brush.Control", textBorder.Background);
            AssertToken(window, "Brush.Stroke", textBorder.BorderBrush);
            AssertToken(window, "Brush.Text.Primary", text.Foreground);
            AssertToken(window, "Brush.Text.Primary", text.CaretBrush);
            AssertToken(window, "Brush.Text.Tertiary", text.PlaceholderForeground);
            Assert.True(text.Focus());
            AssertToken(window, "Brush.Accent", textBorder.BorderBrush);
            AssertToken(window, "Brush.Control", textBorder.Background);

            AssertToken(window, "Brush.Text.Disabled", disabledText.Foreground);
            AssertToken(window, "Brush.Surface", FindByName<Border>(disabledText, "PART_BorderElement").Background);

            AssertToken(window, "Brush.Control", FindByName<Border>(off, "NormalRectangle").Background);
            AssertToken(window, "Brush.Stroke.Strong", FindByName<Border>(off, "NormalRectangle").BorderBrush);
            AssertToken(window, "Brush.Text.Primary", FindByName<ContentPresenter>(off, "PART_ContentPresenter").Foreground);
            AssertToken(window, "Brush.Accent", FindByName<Border>(on, "NormalRectangle").Background);
            AssertToken(window, "Brush.Accent.Foreground", FindByName<Avalonia.Controls.Shapes.Path>(on, "CheckGlyph").Fill);
            AssertToken(window, "Brush.Surface", FindByName<Border>(disabledOff, "NormalRectangle").Background);
            AssertToken(window, "Brush.Text.Disabled", FindByName<ContentPresenter>(disabledOff, "PART_ContentPresenter").Foreground);
            AssertToken(window, "Brush.Accent.Disabled", FindByName<Border>(disabledOn, "NormalRectangle").Background);
            AssertToken(window, "Brush.Accent.DisabledForeground", FindByName<Avalonia.Controls.Shapes.Path>(disabledOn, "CheckGlyph").Fill);
            Assert.NotNull(on.FocusAdorner);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void TheComposedLauncherOffersLaunchingForEveryLibraryGame()
    {
        using var services = AppComposition.Create(null, ":memory:", enableSteamDiscovery: false);
        Assert.IsType<GameLaunchService>(services.GetRequiredService<IGameLaunchService>());
        var viewModel = services.GetRequiredService<MainWindowViewModel>();

        // ADR 0014 phase 2: Shadow Tower Abyss is launched in PCSX2 once its disc image and PCSX2 are chosen.
        Assert.Equal([true, true, true], viewModel.Games.Select(game => game.Launch.IsSupported).ToArray());
        Assert.Equal([false, false, true], viewModel.Games.Select(game => game.Launch.IsPcsx2).ToArray());
        Assert.All(viewModel.Games, game => Assert.False(game.CanLaunch));
        Assert.Equal(AppStrings.LaunchUnavailableNoInstallation, viewModel.Games[0].LaunchUnavailableReason);
        Assert.Equal(AppStrings.LaunchUnavailableNoDiscImage, viewModel.Games[2].LaunchUnavailableReason);
        Assert.All(viewModel.Games, game => Assert.Equal(GameRunState.Stopped, game.Launch.RunState));
    }

    // Launch through Steam (ADR 0012) .................................................

    [AvaloniaFact]
    public void LaunchThroughSteamIsOfferedForTheSteamInstallationAndChangesWhatTheOtherFieldsSay()
    {
        var service = new FakeGameLaunchService();
        using var launch = new GameLaunchViewModel(GameId, service);
        launch.UpdateInstallation(GameInstallationState.SteamDetected, hasExecutable: true);
        LoadOptions(launch);

        Assert.True(launch.IsSteamInstallation);
        Assert.True(launch.CanEditLaunchMethod);
        Assert.False(launch.LaunchThroughSteam);
        Assert.Equal(AppStrings.LaunchThroughSteamHelp, launch.LaunchThroughSteamHelp);
        Assert.True(launch.CanEditWorkingDirectory);
        Assert.Equal(AppStrings.WorkingDirectoryHelp, launch.WorkingDirectoryHelp);

        launch.ArgumentsText = "-windowed";
        launch.WorkingDirectoryText = @"C:\Games\Inscryption\Data";
        launch.LaunchThroughSteam = true;

        Assert.True(launch.IsDirty);
        Assert.False(launch.CanEditWorkingDirectory);
        Assert.Equal(AppStrings.WorkingDirectorySteamHelp, launch.WorkingDirectoryHelp);
        Assert.Equal(AppStrings.Format(AppStrings.LaunchArgumentsSteamHelp, 16, 256), launch.ArgumentsHelp);

        launch.SaveLaunchOptionsCommand.Execute(null);
        WaitUntil(() => service.SavedProfiles.Count == 1 && launch.CanEditOptions, "the options are saved");

        // The working directory is kept for the direct launch and never passed through Steam.
        Assert.Equal(
            new GameLaunchProfile(GameId, ["-windowed"], @"C:\Games\Inscryption\Data", method: LaunchMethod.Steam),
            service.SavedProfiles[0]);
        Assert.Equal(AppStrings.LaunchGameSteamHelp, launch.LaunchToolTip);
        Assert.True(launch.CanLaunch);
    }

    [AvaloniaFact]
    public void AFolderRegisteredByHandCannotTurnSteamOnButAStoredSteamSettingCanBeTurnedOff()
    {
        var service = new FakeGameLaunchService();
        using (var manual = CreateLaunchable(service))
        {
            LoadOptions(manual);
            Assert.False(manual.IsSteamInstallation);
            Assert.False(manual.CanEditLaunchMethod);
            Assert.Equal(AppStrings.LaunchThroughSteamNeedsSteamInstallation, manual.LaunchThroughSteamHelp);
        }

        service.OnGetProfile = gameId => new LaunchProfileLookup(
            new GameLaunchProfile(gameId, method: LaunchMethod.Steam), GameLaunchError.None, IsStored: true);
        using var stored = CreateLaunchable(service);
        LoadOptions(stored);

        Assert.True(stored.LaunchThroughSteam);
        Assert.True(stored.CanEditLaunchMethod);
        Assert.False(stored.CanLaunch);
        Assert.Equal(AppStrings.LaunchThroughSteamNeedsSteamInstallation, stored.LaunchUnavailableReason);

        stored.LaunchThroughSteam = false;
        stored.SaveLaunchOptionsCommand.Execute(null);
        WaitUntil(() => service.SavedProfiles.Count == 1 && stored.CanEditOptions, "the options are saved");

        Assert.Equal(LaunchMethod.Direct, service.SavedProfiles[0].Method);
        Assert.True(stored.CanLaunch);
        Assert.False(stored.CanEditLaunchMethod);
    }

    [AvaloniaFact]
    public void WaitingForSteamAndAHandOffAreShownWithTheirHints()
    {
        var service = new FakeGameLaunchService
        {
            OnGetProfile = gameId => new LaunchProfileLookup(
                new GameLaunchProfile(gameId, method: LaunchMethod.Steam), GameLaunchError.None, IsStored: true)
        };
        using var launch = new GameLaunchViewModel(GameId, service);
        launch.UpdateInstallation(GameInstallationState.SteamDetected, hasExecutable: true);
        LoadOptions(launch);

        service.SetStatus(GameId, status => status.BeginLaunch());
        AssertStatus(launch, AppStrings.RunStatusStartingSteam, StatusTone.Info, canLaunch: false);
        Assert.True(launch.ShowSteamWaitingHint);
        Assert.False(launch.ShowHandedOffHint);

        service.SetStatus(GameId, status => status.LaunchHandedOff());
        AssertStatus(launch, AppStrings.RunStatusHandedOff, StatusTone.Info, canLaunch: true);
        Assert.False(launch.ShowSteamWaitingHint);
        Assert.True(launch.ShowHandedOffHint);
        Assert.False(launch.ShowQuickExitHint);

        service.SetStatus(GameId, status => status.BeginLaunch().ProcessStarted());
        AssertStatus(launch, AppStrings.RunStatusRunning, StatusTone.Success, canLaunch: false);
        Assert.False(launch.ShowHandedOffHint);
    }

    [AvaloniaFact]
    public void LaunchIsBlockedDuringARepairOfTheGameAndDuringRemoveAllWithTheirReasons()
    {
        var gate = new GameChangeGate();

        Assert.Null(gate.LaunchBlockReason("inscryption"));
        using (gate.BeginRepair("inscryption"))
        {
            Assert.Equal(AppStrings.RepairLaunchBlocked, gate.LaunchBlockReason("inscryption"));
            Assert.Null(gate.LaunchBlockReason("skul"));
        }

        Assert.Null(gate.LaunchBlockReason("inscryption"));
        gate.SetRemoveAllRunning(true);
        Assert.Equal(AppStrings.RemoveAllLaunchBlocked, gate.LaunchBlockReason("inscryption"));
        Assert.Equal(AppStrings.RemoveAllLaunchBlocked, gate.LaunchBlockReason("skul"));
        gate.SetRemoveAllRunning(false);

        using (gate.BeginSwitch("skul"))
        {
            Assert.Equal(AppStrings.ProfileSwitchLaunchBlocked, gate.LaunchBlockReason("skul"));
            Assert.Null(gate.LaunchBlockReason("inscryption"));
        }
    }

    [AvaloniaFact]
    public void AnyOperationOfThisWindowOnAGameDisablesLaunchOfThatGameOnly()
    {
        var gate = new GameChangeGate();
        var raised = 0;
        gate.GameOperationGamesChanged += (_, _) => raised++;

        // ADR 0013, item 32: an install, uninstall, loader, verify or profile operation on the game.
        var first = gate.BeginGameOperation("inscryption");
        Assert.Equal(1, raised);
        Assert.True(gate.IsGameOperationRunningFor("inscryption"));
        Assert.Equal(AppStrings.GameOperationLaunchBlocked, gate.LaunchBlockReason("inscryption"));
        Assert.True(gate.BlocksLaunch("inscryption"));
        Assert.False(gate.IsGameOperationRunningFor("skul"));
        Assert.Null(gate.LaunchBlockReason("skul"));

        // Overlapping operations on the same game: Launch comes back only when the last one ends,
        // and the event is raised only when the game starts or stops having one.
        var second = gate.BeginGameOperation("inscryption");
        var other = gate.BeginGameOperation("skul");
        Assert.Equal(2, raised);
        Assert.Equal(AppStrings.GameOperationLaunchBlocked, gate.LaunchBlockReason("skul"));
        first.Dispose();
        first.Dispose();
        Assert.Equal(AppStrings.GameOperationLaunchBlocked, gate.LaunchBlockReason("inscryption"));
        second.Dispose();
        Assert.Equal(3, raised);
        Assert.Null(gate.LaunchBlockReason("inscryption"));
        Assert.Equal(AppStrings.GameOperationLaunchBlocked, gate.LaunchBlockReason("skul"));
        other.Dispose();
        Assert.Equal(4, raised);
        Assert.Null(gate.LaunchBlockReason("skul"));

        // A repair whose game is not known blocks every game's Launch; a named one only its own.
        using (gate.BeginRepair())
        {
            Assert.Equal(AppStrings.RepairLaunchBlocked, gate.LaunchBlockReason("inscryption"));
            Assert.Equal(AppStrings.RepairLaunchBlocked, gate.LaunchBlockReason("skul"));
            Assert.True(gate.IsGameOperationRunningFor("skul"));
        }

        Assert.Null(gate.LaunchBlockReason("skul"));
        Assert.Throws<ArgumentException>(() => gate.BeginGameOperation(string.Empty));
        Assert.False(gate.IsGameOperationRunning);
    }

    [AvaloniaFact]
    public void AGameOperationWhoseListenerFailsIsNotLeftBlockingLaunch()
    {
        var gate = new GameChangeGate();
        var fail = true;
        gate.GameOperationGamesChanged += (_, _) =>
        {
            if (fail)
            {
                throw new InvalidOperationException("listener failed");
            }
        };

        // Nobody receives the scope, so the operation is not counted and Launch is not blocked.
        Assert.Throws<InvalidOperationException>(() => gate.BeginGameOperation("inscryption"));
        Assert.Null(gate.LaunchBlockReason("inscryption"));
        Assert.False(gate.IsGameOperationRunning);

        fail = false;
        var operation = gate.BeginGameOperation("inscryption");
        fail = true;
        // The operation has ended all the same.
        Assert.Throws<InvalidOperationException>(operation.Dispose);
        Assert.Null(gate.LaunchBlockReason("inscryption"));
        Assert.False(gate.IsGameOperationRunningFor("inscryption"));
    }

    [AvaloniaFact]
    public void AListenerToldThatAnOperationStartedIsToldItEndedWhenALaterListenerFails()
    {
        var gate = new GameChangeGate();
        var seen = new List<bool>();
        var gamesSeen = new List<bool>();
        gate.GameOperationsChanged += (_, _) => seen.Add(gate.IsGameOperationRunning);
        gate.GameOperationGamesChanged += (_, _) => gamesSeen.Add(gate.IsGameOperationRunningFor("inscryption"));
        gate.GameOperationGamesChanged += (_, _) => throw new InvalidOperationException("listener failed");

        var failure = Assert.Throws<InvalidOperationException>(() => gate.BeginGameOperation("inscryption"));

        // The caller gets the listener's own failure; every listener that heard "started" last
        // heard "nothing runs", and nothing is counted.
        Assert.Equal("listener failed", failure.Message);
        Assert.Equal([true, false], seen);
        Assert.Equal([true, false], gamesSeen);
        Assert.False(gate.IsGameOperationRunning);
        Assert.Null(gate.LaunchBlockReason("inscryption"));
    }

    [AvaloniaFact]
    public void ABeginUndoneWhileTellingAnEarlierUndoDoesNotRecurse()
    {
        var gate = new GameChangeGate();
        var nestedBegins = 0;
        gate.GameOperationsChanged += (_, _) =>
        {
            // A listener that tries again when it hears that nothing runs, bounded for the test.
            if (!gate.IsGameOperationRunning && nestedBegins < 5)
            {
                nestedBegins++;
                try
                {
                    gate.BeginGameOperation("skul").Dispose();
                }
                catch (InvalidOperationException)
                {
                }
            }
        };
        gate.GameOperationGamesChanged += (_, _) => throw new InvalidOperationException("listener failed");

        Assert.Throws<InvalidOperationException>(() => gate.BeginGameOperation("inscryption"));

        // Told once; the nested begin fails too, but is not told again from inside the first telling.
        Assert.Equal(1, nestedBegins);
        Assert.False(gate.IsGameOperationRunning);
        Assert.Null(gate.LaunchBlockReason("skul"));
    }

    [AvaloniaFact]
    public async Task LaunchOfAGameWaitsForAVerificationOfItsModsInThisWindowAndOtherGamesAreUnaffected()
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "uml-launch-game-operation-never-created");
        var verification = new ScriptedVerificationService { Gate = new TaskCompletionSource() };
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new Launcher.App.Tests.RegisteredGameLibrarySource(
                System.IO.Path.Combine(root, "inscryption"), System.IO.Path.Combine(root, "skul"), executableDetected: true),
            launcher: new FakeGameLaunchService(),
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: new HeldInstallationService(),
            verification: verification,
            modRepair: new ScriptedRepairService());
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        var skul = viewModel.Games.Single(candidate => candidate.Id == "skul");
        RecoveryStates.Read(game, skul);
        Assert.True(game.Launch.CanLaunch, game.Launch.LaunchToolTip);
        var changes = new List<string?>();
        game.Launch.PropertyChanged += (_, args) => changes.Add(args.PropertyName);

        var verifying = game.Mods.Integrity.VerifyAsync(
            new Launcher.Core.Mods.InstalledModInfo(GameId, "cryostation-sample", Launcher.Core.Catalog.SemanticVersion.Parse("1.0.0")),
            "Cryostation Sample");

        // Disabled with an explanation while this window works on the game's mods.
        Assert.False(game.Launch.CanLaunch);
        Assert.Equal(AppStrings.GameOperationLaunchBlocked, game.Launch.LaunchBlockedReason!());
        Assert.Contains(nameof(GameLaunchViewModel.CanLaunch), changes);
        Assert.True(skul.Launch.CanLaunch, skul.Launch.LaunchToolTip);
        Assert.Null(skul.Launch.LaunchBlockedReason!());

        changes.Clear();
        verification.Gate.SetResult();
        await verifying;

        Assert.True(game.Launch.CanLaunch, game.Launch.LaunchToolTip);
        Assert.Null(game.Launch.LaunchBlockedReason!());
        Assert.Contains(nameof(GameLaunchViewModel.CanLaunch), changes);
    }

    [AvaloniaFact]
    public void ARepairInAnotherWindowDisablesLaunchOfThatGameOnly()
    {
        var records = new OtherWindowRepairs();
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "uml-launch-other-window-never-created");
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new Launcher.App.Tests.RegisteredGameLibrarySource(
                System.IO.Path.Combine(root, "inscryption"), System.IO.Path.Combine(root, "skul"), executableDetected: true),
            launcher: new FakeGameLaunchService(),
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: new HeldInstallationService(),
            verification: new ScriptedVerificationService(),
            modRepair: new ScriptedRepairService(),
            repairRecords: records);
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        var skul = viewModel.Games.Single(candidate => candidate.Id == "skul");
        RecoveryStates.Read(game, skul);
        Assert.True(game.Launch.CanLaunch);

        // The gate caches each probe answer for its probe interval: wait until the cached "not
        // running" answer has expired and the new answer disables Launch.
        records.Running.Add(GameId);
        WaitUntil(() => !game.Launch.CanLaunch, "the repair in the other window disables Launch");
        game.Launch.RefreshLaunchAvailability();

        Assert.False(game.Launch.CanLaunch);
        Assert.Equal(AppStrings.RepairLaunchBlockedElsewhere, game.Launch.LaunchUnavailableReason);
        Assert.True(skul.Launch.CanLaunch);
        Assert.Contains(GameId, records.Asked);

        // A probe that fails counts as a repair that runs: that game's Launch waits. Wait until the
        // failing probe has actually been asked (not just the cached "running" answer read again).
        records.Running.Clear();
        records.Failure = new IOException("secret detail");
        WaitUntil(
            () =>
            {
                // Reading the reason asks the probe again once the cached answer has expired.
                _ = game.Launch.LaunchUnavailableReason;
                return records.FailedProbes > 0;
            },
            "the failing probe is asked again");
        Assert.Equal(AppStrings.RepairLaunchBlockedElsewhere, game.Launch.LaunchUnavailableReason);
    }

    private sealed class OtherWindowRepairs : IRepairRecordStore
    {
        public HashSet<string> Running { get; } = [];

        public ConcurrentBag<string> Asked { get; } = [];

        public Exception? Failure { get; set; }

        /// <summary>How often the probe was asked while <see cref="Failure"/> was set.</summary>
        public int FailedProbes { get; private set; }

        public IRepairRecordScope? Begin(RepairRecord record) => throw new InvalidOperationException();

        public InterruptedRepairScan FindInterrupted(string gameId) => InterruptedRepairScan.None;

        public bool Dismiss(string gameId, InterruptedRepair shown) => false;

        public bool IsRunningElsewhere(string gameId)
        {
            Asked.Add(gameId);
            if (Failure is not null)
            {
                FailedProbes++;
                throw Failure;
            }

            return Running.Contains(gameId);
        }
    }

    [AvaloniaFact]
    public async Task TheOverviewDisablesLaunchWhileAModOfTheGameIsRepaired()
    {
        var verification = new ScriptedVerificationService
        {
            ModReport = VerificationReports.Damaged(2, VerificationReports.MissingFile("SampleMod/Sample.dll"))
        };
        var repair = new ScriptedRepairService { Gate = new TaskCompletionSource() };
        var service = new FakeGameLaunchService();
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new Launcher.App.Tests.RegisteredGameLibrarySource(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "uml-launch-repair-never-created", "inscryption"),
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "uml-launch-repair-never-created", "skul"),
                executableDetected: true),
            launcher: service,
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: new HeldInstallationService(),
            verification: verification,
            modRepair: repair);
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        var skul = viewModel.Games.Single(candidate => candidate.Id == "skul");
        RecoveryStates.Read(game, skul);
        Assert.True(game.Launch.CanLaunch);

        var integrity = game.Mods.Integrity;
        await integrity.VerifyAsync(
            new Launcher.Core.Mods.InstalledModInfo(GameId, "cryostation-sample", Launcher.Core.Catalog.SemanticVersion.Parse("1.0.0")),
            "Cryostation Sample");
        integrity.RequestRepairCommand.Execute(null);
        WaitUntil(() => integrity.CanConfirmRepair, "the repair can be confirmed");
        integrity.ConfirmRepairCommand.Execute(null);
        WaitUntil(() => integrity.IsRepairing, "the repair runs");

        Assert.False(game.Launch.CanLaunch);
        Assert.Equal(AppStrings.RepairLaunchBlocked, game.Launch.LaunchUnavailableReason);
        Assert.True(skul.Launch.CanLaunch);

        repair.Gate.SetResult();
        WaitUntil(() => !integrity.IsBusy, "the repair ends");
        Assert.True(game.Launch.CanLaunch);
    }

    /// <summary>
    /// ADR 0013, O7: an interrupted change recorded for a game disables Launch of that game until
    /// "Recover now" has finished or undone it. Nothing is read at startup and nothing recovers
    /// automatically: the state is read when the game's overview opens.
    /// </summary>
    [AvaloniaFact]
    public void ARecordedInterruptedChangeDisablesLaunchOfThatGameUntilRecoverNowEndsIt()
    {
        var installation = new RecoveringInstallationService { RecoverGate = new TaskCompletionSource() };
        var service = new FakeGameLaunchService();
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new Launcher.App.Tests.RegisteredGameLibrarySource(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "uml-launch-recovery-never-created", "inscryption"),
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "uml-launch-recovery-never-created", "skul"),
                executableDetected: true),
            launcher: service,
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: installation);
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        var skul = viewModel.Games.Single(candidate => candidate.Id == "skul");
        var recovery = game.Mods.Recovery;

        // Nothing is read before the overview opens, and until it has been read Launch waits
        // (fail closed, security review M2).
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, installation.CheckCalls);
        Assert.False(game.Launch.CanLaunch);
        Assert.Equal(AppStrings.RecoveryLaunchChecking, game.Launch.LaunchUnavailableReason);

        viewModel.SelectedGame = game;
        WaitUntil(() => recovery.IsRecorded, "the recorded change is read");

        Assert.False(game.Launch.CanLaunch);
        Assert.Equal(AppStrings.RecoveryLaunchBlocked, game.Launch.LaunchUnavailableReason);
        Assert.Equal(AppStrings.RecoveryLaunchBlocked, game.Launch.LaunchToolTip);
        // The other game's state is its own: not read yet, so it is still being checked.
        Assert.Equal(AppStrings.RecoveryLaunchChecking, skul.Launch.LaunchUnavailableReason);
        Assert.True(recovery.CanRecover);
        Assert.Empty(installation.Recovered);

        recovery.RecoverCommand.Execute(null);
        WaitUntil(() => recovery.IsRecovering, "the recovery runs");
        Assert.False(game.Launch.CanLaunch);
        Assert.False(recovery.CanRecover);
        Assert.Equal(AppStrings.RecoverNowRunning, recovery.RecoverHelp);

        installation.RecoverGate.SetResult();
        WaitUntil(() => !recovery.IsRecovering && !recovery.IsRecorded, "the recovery ends");

        Assert.True(game.Launch.CanLaunch);
        Assert.Equal(StatusTone.Success, recovery.ResultTone);
        Assert.Equal(AppStrings.RecoveryDoneTitle, recovery.ResultTitle);
        Assert.Single(installation.Recovered);
        Assert.Equal(0, installation.InstallCalls + installation.UninstallCalls);
    }

    /// <summary>
    /// Security review M2: Launch reads the recovery state once more immediately before the game
    /// is started. A change that another launcher window recorded after the overview read the
    /// state, a busy game and an unreadable state all keep the game from starting (fail closed),
    /// and the reason is shown; nothing recorded lets the launch go ahead.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(InstallationRecoveryState.InterruptedChangeRecorded)]
    [InlineData(InstallationRecoveryState.Busy)]
    [InlineData(InstallationRecoveryState.Unavailable)]
    [InlineData(InstallationRecoveryState.NothingRecorded)]
    public void LaunchReadsTheRecoveryStateAgainImmediatelyBeforeTheGameIsStarted(InstallationRecoveryState atLaunch)
    {
        var installation = new RecoveringInstallationService { State = InstallationRecoveryState.NothingRecorded };
        var service = new FakeGameLaunchService();
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new Launcher.App.Tests.RegisteredGameLibrarySource(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "uml-launch-precheck-never-created", "inscryption"),
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "uml-launch-precheck-never-created", "skul"),
                executableDetected: true),
            launcher: service,
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: installation);
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        var recovery = game.Mods.Recovery;
        viewModel.SelectedGame = game;
        WaitUntil(() => game.Launch.CanLaunch, "the overview read that nothing is recorded");
        Assert.Equal(1, installation.CheckCalls);

        // Another launcher window changes the game after the overview read its state.
        installation.State = atLaunch;
        game.Launch.LaunchCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(2, installation.CheckCalls);
        if (atLaunch == InstallationRecoveryState.NothingRecorded)
        {
            Assert.Equal(1, service.LaunchCalls);
            return;
        }

        Assert.Equal(0, service.LaunchCalls);
        Assert.False(game.Launch.IsStarting);
        Assert.False(game.Launch.CanLaunch);
        Assert.False(game.Launch.HasLaunchError);
        if (atLaunch == InstallationRecoveryState.InterruptedChangeRecorded)
        {
            Assert.True(recovery.IsRecorded);
            Assert.Equal(AppStrings.RecoveryLaunchBlocked, game.Launch.LaunchUnavailableReason);
        }
        else
        {
            // Nothing definite is known any more: the page says so and Launch waits.
            Assert.True(recovery.IsUncertain);
            Assert.True(recovery.IsVisible);
            Assert.Equal(AppStrings.RecoveryLaunchUncertain, game.Launch.LaunchUnavailableReason);
        }
    }

    /// <summary>A failing launch-path read keeps the game from starting as well.</summary>
    [AvaloniaFact]
    public void ALaunchPathReadThatFailsDoesNotStartTheGame()
    {
        var installation = new RecoveringInstallationService { State = InstallationRecoveryState.NothingRecorded };
        var service = new FakeGameLaunchService();
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new Launcher.App.Tests.RegisteredGameLibrarySource(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "uml-launch-precheck-never-created", "inscryption"),
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "uml-launch-precheck-never-created", "skul"),
                executableDetected: true),
            launcher: service,
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: installation);
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        viewModel.SelectedGame = game;
        WaitUntil(() => game.Launch.CanLaunch, "the overview read that nothing is recorded");

        installation.CheckFailure = new IOException("secret detail");
        game.Launch.LaunchCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(0, service.LaunchCalls);
        Assert.Equal(AppStrings.RecoveryLaunchUncertain, game.Launch.LaunchUnavailableReason);
        Assert.True(game.Mods.Recovery.IsUncertain);
    }

    /// <summary>
    /// Security re-check: a value the recovery contract does not define is not an answer. The
    /// launch path treats it as unreadable: the game is not started and the page says it could not check.
    /// </summary>
    [AvaloniaFact]
    public void ALaunchPathReadWithAnUndefinedValueDoesNotStartTheGame()
    {
        var installation = new RecoveringInstallationService { State = InstallationRecoveryState.NothingRecorded };
        var service = new FakeGameLaunchService();
        using var viewModel = CreateRecoveryMainWindow(installation, service);
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        viewModel.SelectedGame = game;
        WaitUntil(() => game.Launch.CanLaunch, "the overview read that nothing is recorded");

        installation.State = (InstallationRecoveryState)99;
        game.Launch.LaunchCommand.Execute(null);
        WaitUntil(() => installation.CheckCalls == 2 && !game.Launch.IsStarting, "the launch-path read ends");

        Assert.Equal(0, service.LaunchCalls);
        Assert.False(game.Launch.CanLaunch);
        Assert.True(game.Mods.Recovery.IsUncertain);
        Assert.Equal(AppStrings.RecoveryLaunchUncertain, game.Launch.LaunchUnavailableReason);
    }

    /// <summary>
    /// Security re-check: an App-level check that throws, at once or after an await, never lets
    /// the launch through; the failure is shown as a failed start.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALaunchPrecheckThatThrowsNeverCallsTheLaunchService(bool afterAnAwait)
    {
        var service = new FakeGameLaunchService();
        using var launch = CreateLaunchable(service);
        var checks = 0;
        launch.LaunchPrecheck = afterAnAwait
            ? async () =>
            {
                checks++;
                await Task.Yield();
                throw new InvalidOperationException("secret detail");
            }
            : () =>
            {
                checks++;
                throw new InvalidOperationException("secret detail");
            };
        Assert.True(launch.CanLaunch);

        launch.LaunchCommand.Execute(null);
        WaitUntil(() => checks == 1 && !launch.IsStarting, "the check fails");

        Assert.Equal(0, service.LaunchCalls);
        Assert.True(launch.HasLaunchError);
        Assert.Equal(AppStrings.LaunchErrorStartFailed, launch.LaunchErrorMessage);
        Assert.DoesNotContain("secret", launch.LaunchErrorMessage, StringComparison.Ordinal);
    }

    /// <summary>
    /// Security re-check: an overview read that started before Launch was clicked and ends after
    /// the launch path's read must not replace that newer answer. The launch path found a recorded
    /// change, so Launch stays disabled even though the older read says nothing was recorded.
    /// </summary>
    [AvaloniaFact]
    public async Task AnOlderOverviewReadThatEndsLastDoesNotReleaseLaunchAfterTheLaunchPathFoundARecordedChange()
    {
        var installation = new RecoveringInstallationService { State = InstallationRecoveryState.NothingRecorded };
        var service = new FakeGameLaunchService();
        using var viewModel = CreateRecoveryMainWindow(installation, service);
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        var recovery = game.Mods.Recovery;
        viewModel.SelectedGame = game;
        WaitUntil(() => game.Launch.CanLaunch, "the overview read that nothing is recorded");
        Assert.Equal(1, installation.CheckCalls);

        // Read 2: the overview reads again and is slow; read 3: the launch path finds a recorded change.
        var slowOverviewRead = new TaskCompletionSource<InstallationRecoveryState>();
        installation.CheckScript = number => number switch
        {
            2 => slowOverviewRead.Task,
            3 => Task.FromResult(InstallationRecoveryState.InterruptedChangeRecorded),
            _ => null
        };
        var overviewRead = recovery.ReloadAsync();
        Assert.False(overviewRead.IsCompleted);
        Assert.True(game.Launch.CanLaunch);

        game.Launch.LaunchCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        slowOverviewRead.SetResult(InstallationRecoveryState.NothingRecorded);
        await overviewRead;
        WaitUntil(() => installation.CheckCalls == 3 && !game.Launch.IsStarting, "both reads end");
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(0, service.LaunchCalls);
        Assert.True(recovery.IsRecorded);
        Assert.False(game.Launch.CanLaunch);
        Assert.Equal(AppStrings.RecoveryLaunchBlocked, game.Launch.LaunchUnavailableReason);
    }

    /// <summary>
    /// Security re-check: the launch path's read waits for a read already in flight instead of
    /// running beside it. Both take the game's lock for a moment; side by side, one of them would
    /// find the game busy and Launch would wrongly say it could not check.
    /// </summary>
    [AvaloniaFact]
    public async Task TheLaunchPathReadWaitsForAReadInFlightInsteadOfFindingTheGameBusy()
    {
        var installation = new RecoveringInstallationService
        {
            State = InstallationRecoveryState.NothingRecorded,
            ReadsTakeTheLock = true
        };
        var service = new FakeGameLaunchService();
        using var viewModel = CreateRecoveryMainWindow(installation, service);
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        var recovery = game.Mods.Recovery;
        viewModel.SelectedGame = game;
        WaitUntil(() => game.Launch.CanLaunch, "the overview read that nothing is recorded");

        var slowOverviewRead = new TaskCompletionSource<InstallationRecoveryState>();
        installation.CheckScript = number => number == 2 ? slowOverviewRead.Task : null;
        var overviewRead = recovery.ReloadAsync();
        game.Launch.LaunchCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        // The launch path has not read yet: it waits for the overview read.
        Assert.Equal(2, installation.CheckCalls);
        Assert.Equal(0, service.LaunchCalls);

        slowOverviewRead.SetResult(InstallationRecoveryState.NothingRecorded);
        await overviewRead;
        WaitUntil(() => service.LaunchCalls == 1, "the game is started");

        Assert.Equal(3, installation.CheckCalls);
        Assert.Equal(1, installation.MaxConcurrentChecks);
        Assert.False(recovery.IsUncertain);
    }

    /// <summary>
    /// Security re-check (ADR 0013, item 33): a launch-path read that never ends does not leave
    /// Launch pending for ever. After the read's time limit the game is not started and the page
    /// says it could not check; the read queue is released, so the next read works; and the hung
    /// read's late answer is never applied.
    /// </summary>
    [AvaloniaFact]
    public async Task ALaunchPathReadThatNeverEndsBlocksLaunchAfterTheTimeLimitAndTheNextReadStillWorks()
    {
        var installation = new RecoveringInstallationService { State = InstallationRecoveryState.NothingRecorded };
        var service = new FakeGameLaunchService();
        using var viewModel = CreateRecoveryMainWindow(installation, service);
        var game = viewModel.Games.Single(candidate => candidate.Id == GameId);
        var recovery = game.Mods.Recovery;
        Assert.Equal(TimeSpan.FromSeconds(15), recovery.ReadTimeLimit);
        recovery.ReadTimeLimit = TimeSpan.FromMilliseconds(300);
        viewModel.SelectedGame = game;
        WaitUntil(() => game.Launch.CanLaunch, "the overview read that nothing is recorded");

        // Read 2, the launch path's, hangs and ignores its cancellation token, as stuck file I/O would.
        var hungRead = new TaskCompletionSource<InstallationRecoveryState>(TaskCreationOptions.RunContinuationsAsynchronously);
        installation.CheckScript = number => number == 2 ? hungRead.Task : null;
        var clicked = Stopwatch.StartNew();
        game.Launch.LaunchCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(game.Launch.IsStarting);
        WaitUntil(() => !game.Launch.IsStarting, "the launch-path read reaches its time limit");

        Assert.True(clicked.Elapsed >= TimeSpan.FromMilliseconds(250), $"The read was abandoned after {clicked.Elapsed}.");
        Assert.Equal(2, installation.CheckCalls);
        Assert.False(hungRead.Task.IsCompleted);
        Assert.Equal(0, service.LaunchCalls);
        Assert.False(game.Launch.CanLaunch);
        Assert.True(recovery.IsUncertain);
        Assert.Equal(AppStrings.RecoveryLaunchUncertain, game.Launch.LaunchUnavailableReason);

        // The hung read answers late: that answer is not applied, so Launch stays blocked.
        hungRead.SetResult(InstallationRecoveryState.NothingRecorded);
        await hungRead.Task;
        Dispatcher.UIThread.RunJobs();
        Assert.True(recovery.IsUncertain);
        Assert.False(game.Launch.CanLaunch);

        // The queue was released: the next read runs and its answer releases Launch again.
        await recovery.ReloadAsync();
        Assert.Equal(3, installation.CheckCalls);
        Assert.False(recovery.IsUncertain);
        Dispatcher.UIThread.RunJobs();
        Assert.True(game.Launch.CanLaunch);

        game.Launch.LaunchCommand.Execute(null);
        WaitUntil(() => service.LaunchCalls == 1, "the game is started after a read that ends");
        Assert.Equal(4, installation.CheckCalls);
    }

    private static MainWindowViewModel CreateRecoveryMainWindow(RecoveringInstallationService installation, FakeGameLaunchService service) => new(
        NullLogger<MainWindowViewModel>.Instance,
        new TestLoggingStatus(),
        new Launcher.App.Tests.RegisteredGameLibrarySource(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "uml-launch-precheck-never-created", "inscryption"),
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "uml-launch-precheck-never-created", "skul"),
            executableDetected: true),
        launcher: service,
        installedMods: RecordedInstalledMods.TwoGames(),
        installation: installation);

    private static GameLaunchViewModel CreateLaunchable(FakeGameLaunchService service)
    {
        var launch = new GameLaunchViewModel(GameId, service);
        launch.UpdateInstallation(GameInstallationState.ManualPathRegistered, hasExecutable: true);
        return launch;
    }

    private static void LoadOptions(GameLaunchViewModel launch)
    {
        launch.EnsureProfileLoaded();
        WaitUntil(() => launch.CanEditOptions, "the options load");
    }

    private static void AssertStatus(GameLaunchViewModel launch, string text, StatusTone tone, bool canLaunch)
    {
        Assert.Equal(text, launch.RunStatusText);
        Assert.Equal(tone, launch.RunStatusTone);
        Assert.Equal(canLaunch, launch.CanLaunch);
    }

    private static void AssertToken(Window window, string key, IBrush? actual)
    {
        var expected = Assert.IsAssignableFrom<ISolidColorBrush>(window.FindResource(key));
        var brush = Assert.IsAssignableFrom<ISolidColorBrush>(actual);
        Assert.True(expected.Color == brush.Color, $"Expected {key} ({expected.Color}) but found {brush.Color}.");
    }

    private static GameOverviewView FindOverview(Window window, MainWindowViewModel viewModel)
    {
        return window.GetVisualDescendants().OfType<GameOverviewView>()
            .Single(control => ReferenceEquals(control.DataContext, viewModel.CurrentScreen));
    }

    private static T FindByAutomationId<T>(Visual root, string automationId)
        where T : Control
    {
        return root.GetVisualDescendants().OfType<T>()
            .Single(control => AutomationProperties.GetAutomationId(control) == automationId);
    }

    private static T FindByName<T>(Visual root, string name)
        where T : Control
    {
        return root.GetVisualDescendants().OfType<T>().First(control => control.Name == name);
    }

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

    /// <summary>Registers Inscryption and Skul with executables and Shadow Tower Abyss as a folder; nothing is read from disk.</summary>
    private sealed class RegisteredLibrarySource(bool executableDetected = false) : IGameLibrarySource
    {
        private static readonly string Root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "uml-launch-ui-never-created");

        public int DiscoveryWarningCount => 0;

        public IReadOnlyList<LibraryGame> GetGames() => SupportedGameCatalog.GetGames()
            .Select(game =>
            {
                var folder = System.IO.Path.Combine(Root, game.Id);
                return new LibraryGame(
                    game.Id,
                    game.Title,
                    game.Developer,
                    game.ReleaseYear,
                    game.Artwork,
                    GameInstallationState.ManualPathRegistered,
                    folder,
                    game.AllowsExecutableSelection ? System.IO.Path.Combine(folder, "Game.exe") : null,
                    game.AllowsExecutableSelection,
                    executableDetected);
            })
            .ToArray();

        public Launcher.Core.GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath) =>
            Launcher.Core.GamePathOperationResult.Failure(Launcher.Core.GamePathOperationError.PersistenceUnavailable);

        public Launcher.Core.GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath) =>
            Launcher.Core.GamePathOperationResult.Failure(Launcher.Core.GamePathOperationError.PersistenceUnavailable);

        public Launcher.Core.GamePathOperationResult RemoveManualRegistration(string gameId) =>
            Launcher.Core.GamePathOperationResult.Failure(Launcher.Core.GamePathOperationError.PersistenceUnavailable);
    }

    /// <summary>A launch service whose status, launches and stored options are driven by the test.</summary>
    private sealed class FakeGameLaunchService : IGameLaunchService
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, GameRunStatus> _statuses = new(StringComparer.Ordinal);
        private readonly List<GameLaunchProfile> _savedProfiles = [];
        private EventHandler<GameRunStatusChangedEventArgs>? _statusChanged;
        private int _launchCalls;
        private int _profileReads;
        private int _resetCalls;

        public event EventHandler<GameRunStatusChangedEventArgs>? StatusChanged
        {
            add { lock (_gate) { _statusChanged += value; } }
            remove { lock (_gate) { _statusChanged -= value; } }
        }

        public Func<string, Task<GameLaunchResult>>? OnLaunch { get; set; }
        public Func<string, LaunchProfileLookup>? OnGetProfile { get; set; }
        public Func<GameLaunchProfile, GameLaunchError>? OnSave { get; set; }
        public GameLaunchError SaveResult { get; set; }
        public int LaunchCalls => Volatile.Read(ref _launchCalls);
        public int ProfileReads => Volatile.Read(ref _profileReads);
        public int ResetCalls => Volatile.Read(ref _resetCalls);

        public int SubscriberCount
        {
            get
            {
                lock (_gate)
                {
                    return _statusChanged?.GetInvocationList().Length ?? 0;
                }
            }
        }

        public IReadOnlyList<GameLaunchProfile> SavedProfiles
        {
            get
            {
                lock (_gate)
                {
                    return [.. _savedProfiles];
                }
            }
        }

        public void SetStatus(string gameId, Func<GameRunStatus, GameRunStatus> change)
        {
            GameRunStatus status;
            EventHandler<GameRunStatusChangedEventArgs>? handlers;
            lock (_gate)
            {
                status = change(GetStatus(gameId));
                _statuses[gameId] = status;
                handlers = _statusChanged;
            }

            handlers?.Invoke(this, new GameRunStatusChangedEventArgs(gameId, status));
        }

        public bool IsLaunchSupported(string gameId) => gameId is "inscryption" or "skul";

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
            if (OnLaunch is { } onLaunch)
            {
                return onLaunch(gameId);
            }

            SetStatus(gameId, status => status.BeginLaunch().ProcessStarted());
            return Task.FromResult(GameLaunchResult.Success);
        }

        public LaunchProfileLookup GetProfile(string gameId)
        {
            Interlocked.Increment(ref _profileReads);
            return OnGetProfile?.Invoke(gameId)
                ?? new LaunchProfileLookup(GameLaunchProfile.CreateDefault(gameId), GameLaunchError.None, IsStored: false);
        }

        public GameLaunchError SaveProfile(GameLaunchProfile profile)
        {
            var error = OnSave?.Invoke(profile) ?? SaveResult;
            if (error == GameLaunchError.None)
            {
                lock (_gate)
                {
                    _savedProfiles.Add(profile);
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

    /// <summary>Records each formatted message together with its structured values and any exception.</summary>
    private sealed class CapturingLogger : ILogger
    {
        private readonly ConcurrentQueue<string> _entries = new();

        public IReadOnlyCollection<string> Entries => _entries;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(" ", pairs.Select(pair => $"{pair.Key}={pair.Value}"))
                : string.Empty;
            _entries.Enqueue($"{formatter(state, exception)} | {values} | {exception}");
        }
    }
}
