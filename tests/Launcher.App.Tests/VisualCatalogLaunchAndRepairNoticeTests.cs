using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Controls;
using Launcher.App.Library;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Core.Installations;
using Launcher.Core.Launching;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// The "Repair interrupted" notice (UML-F5a), the "interrupted change recorded" banner with
/// "Recover now" (ADR 0013, O7) and the "Launch through Steam" states (ADR 0012) on a game overview. Like the other feature shots they have no stored baseline until the owner has
/// reviewed the new controls: rendered and checked, not compared. Every service is scripted; no
/// game, Steam client or launcher process is started.
/// </summary>
public sealed class VisualCatalogLaunchAndRepairNoticeTests
{
    private const string Root = @"C:\CatalogueGames\Inscryption";

    public static TheoryData<int, string> Shots()
    {
        var data = new TheoryData<int, string>();
        foreach (var width in VisualCatalog.Widths)
        {
            foreach (var shot in new[]
            {
                "overview-repair-interrupted", "overview-repair-interrupted-damaged",
                "overview-repair-interrupted-one-transaction", "overview-recovery-recorded", "overview-recovery-running",
                "overview-recovery-failed", "overview-recovery-done", "overview-recovery-checking",
                "overview-recovery-uncertain", "overview-recovery-check-again-running", "overview-launch-steam-options", "overview-launch-steam-manual",
                "overview-launch-steam-waiting", "overview-launch-steam-handed-off"
            })
            {
                data.Add(VisualCatalog.Row(width, shot));
            }
        }

        return data;
    }

    [AvaloniaTheory]
    [MemberData(nameof(Shots))]
    public async Task StatesRenderCompleteOpaqueFrames(int width, string shot)
    {
        var records = new NoticeRecords();
        if (shot == "overview-repair-interrupted")
        {
            records.Notes.Add(new InterruptedRepair(
                "key",
                new RepairRecord("inscryption", "cryostation-sample", "1.0.0", new string('1', 64), "Cryostation Sample", DateTimeOffset.UnixEpoch)));
        }
        else if (shot == "overview-repair-interrupted-damaged")
        {
            records.Notes.Add(new InterruptedRepair("key", null));
        }
        else if (shot == "overview-repair-interrupted-one-transaction")
        {
            records.Notes.Add(new InterruptedRepair(
                "key",
                new RepairRecord("inscryption", "cryostation-sample", "1.0.0", new string('1', 64), "Cryostation Sample", DateTimeOffset.UnixEpoch)
                {
                    IsOneTransaction = true
                }));
        }

        // An interrupted one-transaction repair is also recorded as an interrupted change of the game.
        var recovering = shot.StartsWith("overview-recovery", StringComparison.Ordinal)
            || shot == "overview-repair-interrupted-one-transaction";
        var recovery = new RecoveringInstallationService();
        if (shot == "overview-recovery-running")
        {
            recovery.RecoverGate = new TaskCompletionSource();
        }
        else if (shot == "overview-recovery-checking")
        {
            // The first read is still in flight: Launch waits with "checking", nothing else is shown.
            recovery.CheckGate = new TaskCompletionSource();
        }
        else if (shot is "overview-recovery-uncertain" or "overview-recovery-check-again-running")
        {
            // The first read found the game busy: the state is unknown, Launch waits and a notice says why.
            recovery.State = InstallationRecoveryState.Busy;
        }
        else if (shot == "overview-recovery-failed")
        {
            recovery.RecoverResult = new InstallationResult(
                InstallationOutcome.RecoveryRequired, "An interrupted installation could not be finished safely.");
        }

        // The registered-by-hand shot shows the direct launch with the Steam option unavailable.
        var launch = new ScriptedLaunchService(
            steam: shot.StartsWith("overview-launch-steam", StringComparison.Ordinal) && shot != "overview-launch-steam-manual");
        IGameLibrarySource library = shot == "overview-launch-steam-manual"
            ? new ManualLibrarySource()
            : new RegisteredGameLibrarySource(Root, @"C:\CatalogueGames\Skul", executableDetected: true);
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            library,
            launcher: launch,
            installedMods: RecordedInstalledMods.TwoGames(),
            installation: recovering ? recovery : new HeldInstallationService(),
            loaderService: new ScriptedLoaderService(BepInExLoaderState.InstalledByCryostation),
            verification: new ScriptedVerificationService(),
            modRepair: new ScriptedRepairService(),
            repairRecords: records);
        var height = VisualCatalogTests.HeightFor(width);
        var window = new MainWindow(viewModel) { Width = width, Height = height };
        window.Show();
        try
        {
            var game = viewModel.Games.Single(candidate => candidate.Id == "inscryption");
            viewModel.SelectedGame = game;
            Dispatcher.UIThread.RunJobs();
            var overview = Assert.IsType<GameOverviewViewModel>(viewModel.CurrentScreen);
            await HeadlessInput.WaitUntilAsync(() => !overview.BepInExLoader.IsBusy && game.Launch.CanEditOptions);
            var view = Assert.Single(window.GetVisualDescendants().OfType<GameOverviewView>());

            Control focus;
            switch (shot)
            {
                case "overview-repair-interrupted":
                case "overview-repair-interrupted-damaged":
                case "overview-repair-interrupted-one-transaction":
                    focus = Assert.IsType<ItemsControl>(view.FindControl<ItemsControl>("InterruptedRepairNotices"));
                    break;
                case "overview-recovery-checking":
                    Assert.Equal(1, recovery.CheckCalls);
                    Assert.False(game.Launch.CanLaunch);
                    Assert.Equal(AppStrings.RecoveryLaunchChecking, game.Launch.LaunchToolTip);
                    Assert.False(game.Mods.Recovery.IsVisible);
                    focus = Assert.IsType<WrapPanel>(view.FindControl<WrapPanel>("ActionRow"));
                    break;
                case "overview-recovery-uncertain":
                    await HeadlessInput.WaitUntilAsync(() => game.Mods.Recovery.IsUncertain);
                    Assert.False(game.Launch.CanLaunch);
                    Assert.Equal(AppStrings.RecoveryLaunchUncertain, game.Launch.LaunchToolTip);
                    Assert.True(HeadlessInput.ByAutomationId<InfoBar>(window, "InstallationRecoveryUncertain").IsEffectivelyVisible);
                    Assert.True(HeadlessInput.ByAutomationId<Button>(window, "InstallationRecoveryCheckAgainButton").IsEffectivelyEnabled);
                    focus = Assert.IsType<StackPanel>(view.FindControl<StackPanel>("InstallationRecoveryArea"));
                    break;
                case "overview-recovery-check-again-running":
                    // "Check again" (owner decision D2) while its read is in flight: disabled, with the caption.
                    await HeadlessInput.WaitUntilAsync(() => game.Mods.Recovery.IsUncertain);
                    recovery.CheckGate = new TaskCompletionSource();
                    game.Mods.Recovery.CheckAgainCommand.Execute(null);
                    await HeadlessInput.WaitUntilAsync(() => game.Mods.Recovery.IsCheckingAgain);
                    Assert.False(game.Launch.CanLaunch);
                    Assert.False(HeadlessInput.ByAutomationId<Button>(window, "InstallationRecoveryCheckAgainButton").IsEffectivelyEnabled);
                    Assert.True(HeadlessInput.ByAutomationId<TextBlock>(window, "InstallationRecoveryCheckAgainProgress").IsEffectivelyVisible);
                    focus = Assert.IsType<StackPanel>(view.FindControl<StackPanel>("InstallationRecoveryArea"));
                    break;
                case "overview-recovery-recorded":
                case "overview-recovery-running":
                case "overview-recovery-failed":
                case "overview-recovery-done":
                    await HeadlessInput.WaitUntilAsync(() => game.Mods.Recovery.IsRecorded);
                    if (shot != "overview-recovery-recorded")
                    {
                        game.Mods.Recovery.RecoverCommand.Execute(null);
                        await HeadlessInput.WaitUntilAsync(() => shot == "overview-recovery-running"
                            ? game.Mods.Recovery.IsRecovering
                            : game.Mods.Recovery.HasResult && !game.Mods.Recovery.IsRecovering);
                    }

                    // Launch waits for the recovery while a change is recorded or being recovered.
                    Assert.Equal(shot != "overview-recovery-done", !game.Launch.CanLaunch);
                    focus = Assert.IsType<StackPanel>(view.FindControl<StackPanel>("InstallationRecoveryArea"));
                    break;
                case "overview-launch-steam-waiting":
                    launch.SetStatus(status => status.BeginLaunch());
                    focus = Assert.IsType<InfoBar>(view.FindControl<InfoBar>("SteamWaitingBar"));
                    break;
                case "overview-launch-steam-handed-off":
                    launch.SetStatus(status => status.BeginLaunch().LaunchHandedOff());
                    focus = Assert.IsType<InfoBar>(view.FindControl<InfoBar>("HandedOffBar"));
                    break;
                default:
                    focus = Assert.IsType<StackPanel>(view.FindControl<StackPanel>("LaunchOptionsSection"));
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

            switch (shot)
            {
                case "overview-launch-steam-options":
                    Assert.True(HeadlessInput.ByAutomationId<CheckBox>(window, "LaunchThroughSteamCheckBox").IsChecked);
                    Assert.False(HeadlessInput.ByAutomationId<TextBox>(window, "WorkingDirectoryBox").IsEffectivelyEnabled);
                    break;
                case "overview-launch-steam-manual":
                    Assert.False(HeadlessInput.ByAutomationId<CheckBox>(window, "LaunchThroughSteamCheckBox").IsEffectivelyEnabled);
                    break;
            }
        }
        finally
        {
            recovery.RecoverGate?.TrySetResult();
            recovery.CheckGate?.TrySetResult();
            await HeadlessInput.WaitUntilAsync(() => !viewModel.Games.Single(candidate => candidate.Id == "inscryption").Mods.Recovery.IsRecovering);
            window.Close();
        }
    }

    /// <summary>Inscryption registered by hand (as the test copies are), with an executable.</summary>
    private sealed class ManualLibrarySource : IGameLibrarySource
    {
        public int DiscoveryWarningCount => 0;

        public IReadOnlyList<LibraryGame> GetGames() => SupportedGameCatalog.GetGames()
            .Select(game => game.Id == "inscryption"
                ? new LibraryGame(
                    game.Id,
                    game.Title,
                    game.Developer,
                    game.ReleaseYear,
                    game.Artwork,
                    GameInstallationState.ManualPathRegistered,
                    Root,
                    Root + @"\Inscryption.exe",
                    game.AllowsExecutableSelection,
                    false)
                : game)
            .ToList();

        public Launcher.Core.GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath) =>
            Launcher.Core.GamePathOperationResult.Failure(Launcher.Core.GamePathOperationError.PersistenceUnavailable);

        public Launcher.Core.GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath) =>
            Launcher.Core.GamePathOperationResult.Failure(Launcher.Core.GamePathOperationError.PersistenceUnavailable);

        public Launcher.Core.GamePathOperationResult RemoveManualRegistration(string gameId) =>
            Launcher.Core.GamePathOperationResult.Failure(Launcher.Core.GamePathOperationError.PersistenceUnavailable);
    }

    /// <summary>A launch service with a stored profile and a status the test sets; it never starts anything.</summary>
    private sealed class ScriptedLaunchService(bool steam) : IGameLaunchService
    {
        private GameRunStatus _status = GameRunStatus.Stopped;

        public event EventHandler<GameRunStatusChangedEventArgs>? StatusChanged;

        public void SetStatus(Func<GameRunStatus, GameRunStatus> change)
        {
            _status = change(_status);
            StatusChanged?.Invoke(this, new GameRunStatusChangedEventArgs("inscryption", _status));
        }

        public bool IsLaunchSupported(string gameId) => gameId is "inscryption" or "skul";

        public GameRunStatus GetStatus(string gameId) => gameId == "inscryption" ? _status : GameRunStatus.Stopped;

        public Task<GameLaunchResult> LaunchAsync(string gameId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The catalogue never launches.");

        public LaunchProfileLookup GetProfile(string gameId) => new(
            steam
                ? new GameLaunchProfile(gameId, ["-windowed", "-screen-width", "1920"], method: LaunchMethod.Steam)
                : GameLaunchProfile.CreateDefault(gameId),
            GameLaunchError.None,
            IsStored: steam);

        public GameLaunchError SaveProfile(GameLaunchProfile profile) => GameLaunchError.None;

        public GameLaunchError ResetProfile(string gameId) => GameLaunchError.None;
    }

    private sealed class NoticeRecords : IRepairRecordStore
    {
        public List<InterruptedRepair> Notes { get; } = [];

        public IRepairRecordScope? Begin(RepairRecord record) => throw new InvalidOperationException("The catalogue never repairs.");

        public InterruptedRepairScan FindInterrupted(string gameId) =>
            new(true, gameId == "inscryption" ? [.. Notes] : []);

        public bool Dismiss(string gameId, InterruptedRepair shown) => false;

        public bool IsRunningElsewhere(string gameId) => false;
    }
}
