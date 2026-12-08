using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Library;
using Launcher.Core.Catalog;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Launcher.Infrastructure.Diagnostics;

namespace Launcher.App.Tests;

/// <summary>A scripted "remove all mods" service that records what the view model asks of it.</summary>
internal sealed class FakeModRemovalService : IManagedModRemovalService
{
    public ManagedModRemovalPlan Plan { get; set; } = new(true, []);

    /// <summary>The result of the next run; by default every planned item is removed.</summary>
    public Func<ManagedModRemovalPlan?, ManagedModRemovalResult>? Result { get; set; }

    /// <summary>Steps reported before the run finishes.</summary>
    public IReadOnlyList<ManagedModRemovalStep> Steps { get; set; } = [];

    /// <summary>When set, the run waits here after reporting its steps.</summary>
    public TaskCompletionSource? Gate { get; set; }

    public Exception? PlanFailure { get; set; }

    public int PlanCalls { get; private set; }

    public int RemoveCalls { get; private set; }

    public ManagedModRemovalPlan? ConfirmedPlan { get; private set; }

    public CancellationToken RunToken { get; private set; }

    public Task<ManagedModRemovalPlan> PlanAsync(CancellationToken cancellationToken)
    {
        PlanCalls++;
        return PlanFailure is null ? Task.FromResult(Plan) : Task.FromException<ManagedModRemovalPlan>(PlanFailure);
    }

    public async Task<ManagedModRemovalResult> RemoveAllAsync(
        ManagedModRemovalPlan? confirmedPlan,
        IProgress<ManagedModRemovalStep>? progress,
        CancellationToken cancellationToken)
    {
        RemoveCalls++;
        ConfirmedPlan = confirmedPlan;
        RunToken = cancellationToken;
        foreach (var step in Steps)
        {
            progress?.Report(step);
        }

        if (Gate is not null)
        {
            await Gate.Task;
        }

        return Result?.Invoke(confirmedPlan) ?? new ManagedModRemovalResult(
            ManagedModRemovalOutcome.Completed,
            Plan.Games.Select(game => game.GameId).ToList(),
            Plan.ModCount,
            Plan.LoaderCount,
            null,
            new ManagedModRemovalPlan(true, []));
    }

    /// <summary>Inscryption with two mods and a managed loader, Skul with one mod.</summary>
    public static ManagedModRemovalPlan TwoGames() => new(
        true,
        [
            new ManagedGameContent("inscryption", ["cryostation-sample", "inscryption-extras"], HasManagedLoader: true),
            new ManagedGameContent("skul", ["skul-coop"], HasManagedLoader: false)
        ]);
}

internal sealed class RecordedInstalledMods(InstalledModsSnapshot snapshot) : IInstalledModsSource
{
    public InstalledModsSnapshot GetSnapshot() => snapshot;

    /// <summary>Ownership records that match <see cref="FakeModRemovalService.TwoGames"/>.</summary>
    public static RecordedInstalledMods TwoGames(bool developmentPreview = false, bool available = true) => new(
        new InstalledModsSnapshot(
            [
                new InstalledModInfo("inscryption", "cryostation-sample", SemanticVersion.Parse("1.0.0")),
                new InstalledModInfo("inscryption", "inscryption-extras", SemanticVersion.Parse("2.1.0")),
                new InstalledModInfo("skul", "skul-coop", SemanticVersion.Parse("0.4.1"))
            ],
            developmentPreview,
            available));
}

/// <summary>A loader service with a fixed state that counts the changes it is asked to make.</summary>
internal sealed class ScriptedLoaderService(BepInExLoaderState state) : IBepInExLoaderService
{
    public event EventHandler? StateChanged
    {
        add { }
        remove { }
    }

    public int StatusCalls { get; private set; }

    public int InstallCalls { get; private set; }

    public int UninstallCalls { get; private set; }

    /// <summary>When set, the next install or uninstall stays in flight until the test completes this.</summary>
    public TaskCompletionSource<InstallationResult>? Held { get; set; }

    public bool SupportsGame(string gameId) => gameId is "inscryption" or "skul";

    public Task<BepInExLoaderStatus> GetStatusAsync(string gameId, string gameRootPath, CancellationToken cancellationToken)
    {
        StatusCalls++;
        return Task.FromResult(new BepInExLoaderStatus(state, "5.4.23.6"));
    }

    public Task<InstallationResult> InstallAsync(string gameId, string gameRootPath, CancellationToken cancellationToken)
    {
        InstallCalls++;
        return Held?.Task ?? Task.FromResult(new InstallationResult(InstallationOutcome.Succeeded, "Installed."));
    }

    public Task<InstallationResult> UninstallAsync(string gameId, string gameRootPath, CancellationToken cancellationToken)
    {
        UninstallCalls++;
        return Held?.Task ?? Task.FromResult(new InstallationResult(InstallationOutcome.Succeeded, "Removed."));
    }
}

/// <summary>
/// An installation service whose install and uninstall stay in flight until the test ends
/// them, with a result or with an exception. No interrupted change is recorded for its games
/// (ADR 0013, O7), unless a test says otherwise.
/// </summary>
internal sealed class HeldInstallationService : IModInstallationService
{
    /// <summary>What a read of the recovery state reports.</summary>
    public InstallationRecoveryState RecoveryState { get; set; } = InstallationRecoveryState.NothingRecorded;

    public Task<InstallationRecoveryState> CheckRecoveryAsync(string gameId, string gameRootPath, CancellationToken cancellationToken) =>
        Task.FromResult(RecoveryState);

    private TaskCompletionSource<InstallationResult>? _inFlight;

    public event EventHandler? InstalledStateChanged
    {
        add { }
        remove { }
    }

    public int InstallCalls { get; private set; }

    public int UninstallCalls { get; private set; }

    public bool SupportsGame(string gameId) => gameId is "inscryption" or "skul";

    /// <summary>What the advance check that opens a confirmation reports (ADR 0015 phase 3).</summary>
    public InstallationResult CheckResult { get; set; } = new(InstallationOutcome.Succeeded, "The installation can proceed.");

    /// <summary>When set, the advance check waits here.</summary>
    public TaskCompletionSource? CheckGate { get; set; }

    public int CheckCalls { get; private set; }

    public async Task<InstallationResult> CheckInstallAsync(ModInstallCommand command, CancellationToken cancellationToken)
    {
        CheckCalls++;
        if (CheckGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        return CheckResult;
    }

    public Task<InstallationResult> InstallAsync(ModInstallCommand command, CancellationToken cancellationToken)
    {
        InstallCalls++;
        LastInstallCommand = command;
        return Hold();
    }

    /// <summary>The command of the last installation, with what the confirmation acknowledged (q78).</summary>
    public ModInstallCommand? LastInstallCommand { get; private set; }

    public Task<InstallationResult> UninstallAsync(ModUninstallCommand command, CancellationToken cancellationToken)
    {
        UninstallCalls++;
        return Hold();
    }

    /// <summary>Ends the operation in flight with this outcome.</summary>
    public void Finish(InstallationOutcome outcome) =>
        Take().SetResult(new InstallationResult(outcome, $"Ended with {outcome}."));

    /// <summary>Ends the operation in flight with this result.</summary>
    public void Finish(InstallationResult result) => Take().SetResult(result);

    /// <summary>Ends the operation in flight with an unexpected exception.</summary>
    public void Fail() => Take().SetException(new IOException("secret detail"));

    private Task<InstallationResult> Hold()
    {
        Assert.Null(_inFlight);
        _inFlight = new TaskCompletionSource<InstallationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        return _inFlight.Task;
    }

    private TaskCompletionSource<InstallationResult> Take()
    {
        var inFlight = _inFlight ?? throw new InvalidOperationException("No operation is in flight.");
        _inFlight = null;
        return inFlight;
    }
}

/// <summary>
/// An installation service whose recovery state (ADR 0013, O7) and "Recover now" result a test
/// chooses. Install and uninstall are counted and refused; nothing here touches a file.
/// </summary>
internal sealed class RecoveringInstallationService : IModInstallationService
{
    public event EventHandler? InstalledStateChanged
    {
        add { }
        remove { }
    }

    /// <summary>What the next read of the recovery state reports.</summary>
    public InstallationRecoveryState State { get; set; } = InstallationRecoveryState.InterruptedChangeRecorded;

    public InstallationResult RecoverResult { get; set; } = new(InstallationOutcome.Succeeded, "The interrupted change was recovered.");

    /// <summary>When set, "Recover now" waits here.</summary>
    public TaskCompletionSource? RecoverGate { get; set; }

    public Exception? RecoverFailure { get; set; }

    public int CheckCalls { get; private set; }

    public List<(string GameId, string RootPath)> Recovered { get; } = [];

    public int InstallCalls { get; private set; }

    public int UninstallCalls { get; private set; }

    public bool SupportsGame(string gameId) => gameId is "inscryption" or "skul";

    /// <summary>When set, a read of the recovery state waits here, then reports <see cref="State"/> as it is then.</summary>
    public TaskCompletionSource? CheckGate { get; set; }

    /// <summary>When set, a read of the recovery state throws this.</summary>
    public Exception? CheckFailure { get; set; }

    /// <summary>
    /// When set and it returns a task for a read's 1-based number, that read waits for the task and
    /// reports its value instead of <see cref="State"/>.
    /// </summary>
    public Func<int, Task<InstallationRecoveryState>?>? CheckScript { get; set; }

    /// <summary>
    /// True: a read that starts while another read is in flight reports <see cref="InstallationRecoveryState.Busy"/>,
    /// as the game's lock that the real read takes for a moment would.
    /// </summary>
    public bool ReadsTakeTheLock { get; set; }

    /// <summary>The most reads that were in flight at the same time.</summary>
    public int MaxConcurrentChecks { get; private set; }

    private int _checksInFlight;

    public async Task<InstallationRecoveryState> CheckRecoveryAsync(string gameId, string gameRootPath, CancellationToken cancellationToken)
    {
        CheckCalls++;
        var number = CheckCalls;
        _checksInFlight++;
        MaxConcurrentChecks = Math.Max(MaxConcurrentChecks, _checksInFlight);
        try
        {
            if (ReadsTakeTheLock && _checksInFlight > 1)
            {
                return InstallationRecoveryState.Busy;
            }

            if (CheckScript?.Invoke(number) is { } scripted)
            {
                return await scripted;
            }

            if (CheckGate is { } gate)
            {
                await gate.Task;
            }

            return CheckFailure is { } failure ? throw failure : State;
        }
        finally
        {
            _checksInFlight--;
        }
    }

    public async Task<InstallationResult> RecoverAsync(string gameId, string gameRootPath, CancellationToken cancellationToken)
    {
        Recovered.Add((gameId, gameRootPath));
        if (RecoverGate is not null)
        {
            await RecoverGate.Task;
        }

        if (RecoverFailure is not null)
        {
            throw RecoverFailure;
        }

        if (RecoverResult.Succeeded)
        {
            // A recovery that succeeded leaves nothing recorded.
            State = InstallationRecoveryState.NothingRecorded;
        }

        return RecoverResult;
    }

    public Task<InstallationResult> InstallAsync(ModInstallCommand command, CancellationToken cancellationToken)
    {
        InstallCalls++;
        return Task.FromResult(new InstallationResult(InstallationOutcome.Rejected, "Not used by this test."));
    }

    public Task<InstallationResult> UninstallAsync(ModUninstallCommand command, CancellationToken cancellationToken)
    {
        UninstallCalls++;
        return Task.FromResult(new InstallationResult(InstallationOutcome.Rejected, "Not used by this test."));
    }
}

/// <summary>A scripted diagnostics exporter.</summary>
internal sealed class FakeDiagnosticsExporter : IDiagnosticsExporter
{
    public DiagnosticsExportResult Result { get; set; } = new(DiagnosticsExportOutcome.Exported, 3, 0, false, 1234);

    public Exception? Failure { get; set; }

    public TaskCompletionSource? Gate { get; set; }

    public List<(string Path, bool Overwrite)> Calls { get; } = [];

    public async Task<DiagnosticsExportResult> ExportAsync(string destinationPath, bool overwrite, CancellationToken cancellationToken)
    {
        Calls.Add((destinationPath, overwrite));
        if (Gate is not null)
        {
            await Gate.Task;
        }

        return Failure is null ? Result : throw Failure;
    }
}

/// <summary>A scripted "verify files" service that records what the view models ask of it.</summary>
internal sealed class ScriptedVerificationService : IInstallationVerificationService
{
    public InstallationVerificationReport ModReport { get; set; } = VerificationReports.Intact();

    public InstallationVerificationReport LoaderReport { get; set; } = VerificationReports.IntactLoader();

    public Exception? Failure { get; set; }

    /// <summary>When set, a verification stays in flight until the test completes this.</summary>
    public TaskCompletionSource? Gate { get; set; }

    public List<ModVerificationCommand> ModCalls { get; } = [];

    public List<(string GameId, string RootPath)> LoaderCalls { get; } = [];

    public bool SupportsGame(string gameId) => gameId is "inscryption" or "skul";

    public async Task<InstallationVerificationReport> VerifyModAsync(ModVerificationCommand command, CancellationToken cancellationToken)
    {
        ModCalls.Add(command);
        if (Gate is not null)
        {
            await Gate.Task;
        }

        return Failure is null ? ModReport : throw Failure;
    }

    public async Task<InstallationVerificationReport> VerifyLoaderAsync(string gameId, string gameRootPath, CancellationToken cancellationToken)
    {
        LoaderCalls.Add((gameId, gameRootPath));
        if (Gate is not null)
        {
            await Gate.Task;
        }

        return Failure is null ? LoaderReport : throw Failure;
    }
}

internal static class VerificationReports
{
    public const string PackageSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    public static InstallationVerificationReport Intact(int files = 3, int folders = 2) => new(
        VerificationStatus.Intact,
        "1.0.0",
        PackageSha256,
        new VerificationCounts(files, 0, 0, 0),
        new VerificationCounts(folders, 0, 0, 0),
        VerificationCounts.None,
        []);

    public static InstallationVerificationReport IntactLoader() => new(
        VerificationStatus.Intact,
        "5.4.23.6",
        null,
        new VerificationCounts(14, 0, 0, 0),
        VerificationCounts.None,
        new VerificationCounts(2, 0, 0, 0),
        []);

    /// <summary>A damaged mod: the given findings plus this many intact files and one intact created folder.</summary>
    public static InstallationVerificationReport Damaged(int intactFiles, params VerificationFinding[] findings)
    {
        VerificationCounts Count(VerifiedItemKind item, int intact) => new(
            intact,
            findings.Count(finding => finding.Item == item && finding.State == VerifiedItemState.Modified),
            findings.Count(finding => finding.Item == item && finding.State == VerifiedItemState.Missing),
            findings.Count(finding => finding.Item == item && finding.State == VerifiedItemState.Unexpected));

        return new InstallationVerificationReport(
            VerificationStatus.Damaged,
            "1.0.0",
            PackageSha256,
            Count(VerifiedItemKind.File, intactFiles),
            Count(VerifiedItemKind.CreatedFolder, 1),
            Count(VerifiedItemKind.OriginalBackup, 0),
            findings.OrderBy(finding => finding.Path, StringComparer.Ordinal).ToList());
    }

    public static VerificationFinding MissingFile(string path) =>
        new(VerifiedItemKind.File, path, VerifiedItemState.Missing, VerificationDetail.None);

    public static VerificationFinding ChangedFile(string path) =>
        new(VerifiedItemKind.File, path, VerifiedItemState.Modified, VerificationDetail.ContentChanged);

    public static VerificationFinding MissingFolder(string path) =>
        new(VerifiedItemKind.CreatedFolder, path, VerifiedItemState.Missing, VerificationDetail.None);
}

/// <summary>A scripted repair service: a fixed offer, reported steps, and a result the test chooses.</summary>
internal sealed class ScriptedRepairService : IModRepairService
{
    public ModRepairOffer Offer { get; set; } = new(ModRepairAvailability.Available, "1.0.0", true, []);

    /// <summary>The result of the next repair; by default the mod is repaired.</summary>
    public Func<ModRepairResult>? Result { get; set; }

    public Exception? Failure { get; set; }

    /// <summary>Steps reported before the repair waits at <see cref="Gate"/>.</summary>
    public IReadOnlyList<ModRepairStep> Steps { get; set; } = [ModRepairStep.Checking, ModRepairStep.FetchingPackage];

    /// <summary>When set, the repair waits here; a cancelled token ends it as cancelled.</summary>
    public TaskCompletionSource? Gate { get; set; }

    /// <summary>Steps reported after <see cref="Gate"/>, each followed by a wait at <see cref="StepGate"/> when set.</summary>
    public IReadOnlyList<ModRepairStep> LaterSteps { get; set; } =
        [ModRepairStep.Repairing, ModRepairStep.Verifying];

    public TaskCompletionSource? StepGate { get; set; }

    public int CheckCalls { get; private set; }

    public int RepairCalls { get; private set; }

    public ModRepairCommand? LastCommand { get; private set; }

    public CancellationToken RunToken { get; private set; }

    public Task<ModRepairOffer> CheckAsync(ModRepairCommand command, InstallationVerificationReport report, CancellationToken cancellationToken)
    {
        CheckCalls++;
        LastCommand = command;
        return Task.FromResult(Offer);
    }

    public async Task<ModRepairResult> RepairAsync(ModRepairCommand command, IProgress<ModRepairStep>? progress, CancellationToken cancellationToken)
    {
        RepairCalls++;
        LastCommand = command;
        RunToken = cancellationToken;
        foreach (var step in Steps)
        {
            progress?.Report(step);
        }

        if (Gate is not null)
        {
            try
            {
                await Gate.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return new ModRepairResult(
                    ModRepairOutcome.Cancelled, ModRepairAvailability.Available, VerificationReports.Damaged(2), null, null, []);
            }
        }

        if (Failure is not null)
        {
            throw Failure;
        }

        foreach (var step in LaterSteps)
        {
            progress?.Report(step);
            if (StepGate is not null)
            {
                await StepGate.Task;
            }
        }

        return Result?.Invoke() ?? Repaired();
    }

    public static ModRepairResult Repaired() => new(
        ModRepairOutcome.Repaired,
        ModRepairAvailability.Available,
        VerificationReports.Damaged(2, VerificationReports.MissingFile("SampleMod/Sample.dll")),
        new InstallationResult(InstallationOutcome.Succeeded, "The changes were applied."),
        VerificationReports.Intact(),
        []);
}

/// <summary>
/// The supported games, with Inscryption (and optionally Skul) registered at a folder, so
/// game-changing actions are available for them.
/// </summary>
internal sealed class RegisteredGameLibrarySource(string rootPath, string? skulRootPath = null, bool executableDetected = false) : IGameLibrarySource
{
    public int DiscoveryWarningCount => 0;

    public IReadOnlyList<LibraryGame> GetGames() =>
        SupportedGameCatalog.GetGames()
            .Select(game => game.Id switch
            {
                "inscryption" => Registered(game, rootPath),
                "skul" when skulRootPath is not null => Registered(game, skulRootPath),
                _ => game
            })
            .ToList();

    public Launcher.Core.GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath) =>
        Launcher.Core.GamePathOperationResult.Failure(Launcher.Core.GamePathOperationError.PersistenceUnavailable);

    public Launcher.Core.GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath) =>
        Launcher.Core.GamePathOperationResult.Failure(Launcher.Core.GamePathOperationError.PersistenceUnavailable);

    public Launcher.Core.GamePathOperationResult RemoveManualRegistration(string gameId) =>
        Launcher.Core.GamePathOperationResult.Failure(Launcher.Core.GamePathOperationError.PersistenceUnavailable);

    private LibraryGame Registered(LibraryGame game, string path) => executableDetected
        ? new(
            game.Id,
            game.Title,
            game.Developer,
            game.ReleaseYear,
            game.Artwork,
            GameInstallationState.SteamDetected,
            path,
            System.IO.Path.Combine(path, "Game.exe"),
            game.AllowsExecutableSelection,
            true)
        : new(
            game.Id,
            game.Title,
            game.Developer,
            game.ReleaseYear,
            game.Artwork,
            GameInstallationState.SteamDetected,
            path);
}

internal static class HeadlessInput
{
    /// <summary>Clicks a control with the headless mouse, after scrolling it into view.</summary>
    public static void Click(Window window, Control control)
    {
        control.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)
            ?? throw new InvalidOperationException("The control is not in the window.");
        Assert.InRange(center.X, 0, window.Bounds.Width);
        Assert.InRange(center.Y, 0, window.Bounds.Height);
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    public static T ByAutomationId<T>(Window window, string automationId)
        where T : Control =>
        Assert.Single(
            window.GetVisualDescendants().OfType<T>(),
            control => AutomationProperties.GetAutomationId(control) == automationId);

    /// <summary>
    /// Pumps the dispatcher until a background operation has reported back. The limit is wall-clock
    /// time, not a number of attempts: on a loaded two-core CI runner each short delay can take far
    /// longer than requested. A passing wait still ends as soon as the condition holds.
    /// </summary>
    public static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && deadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), "The operation did not finish in time.");
    }
}

/// <summary>
/// Launch of a game waits until its recovery state has been read (ADR 0013, O7; security review
/// M2). The overview reads it when it opens; this reads it for games whose overview a test does
/// not open. The scripted services answer at once.
/// </summary>
internal static class RecoveryStates
{
    public static void Read(params Launcher.App.ViewModels.GameViewModel[] games)
    {
        foreach (var game in games)
        {
            var read = game.Mods.Recovery.ReloadAsync();
            Assert.True(read.IsCompletedSuccessfully, "The scripted recovery read did not complete at once.");
        }
    }
}
