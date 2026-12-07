using Launcher.Core.Catalog;
using Launcher.Core.Installations;
using Launcher.Core.Mods;

namespace Launcher.Core.Tests.Installations;

/// <summary>
/// The rules that bind a "remove all mods" run to the list the user confirmed, against scripted
/// records, registrations and uninstall services. No file is touched: the game folders named
/// here do not exist and are only compared as text.
/// </summary>
public sealed class ManagedModRemovalServiceTests
{
    private const string Inscryption = "inscryption";
    private const string Skul = "skul";

    private static readonly string Games = Path.Combine(Path.GetTempPath(), "cryostation-removal-fixture-not-created");
    private static readonly string InscryptionRoot = Path.Combine(Games, "Inscryption");
    private static readonly string SkulRoot = Path.Combine(Games, "Skul");

    [Fact]
    public async Task ALoaderThatBecomesManagedDuringTheRunWasNeverConfirmedAndStays()
    {
        var world = new World();
        world.Register(Skul, SkulRoot);
        world.Record(Skul, "skul-alpha");
        world.Loader[Skul] = BepInExLoaderState.NotInstalled;
        var confirmed = await world.Service.PlanAsync(TestContext.Current.CancellationToken);
        Assert.False(Assert.Single(confirmed.Games).HasManagedLoader);
        // After the confirmed mod is gone, a Cryostation loader is found that the list did not show.
        world.AfterModUninstall = _ => world.Loader[Skul] = BepInExLoaderState.InstalledByCryostation;

        var result = await world.Service.RemoveAllAsync(confirmed, null, TestContext.Current.CancellationToken);

        Assert.Equal(ManagedModRemovalOutcome.PlanChanged, result.Outcome);
        Assert.Equal(1, result.RemovedModCount);
        Assert.Equal(0, result.RemovedLoaderCount);
        Assert.Empty(result.RestoredGameIds);
        Assert.Null(result.Failure);
        Assert.Equal([$"mod:{Skul}:skul-alpha@{SkulRoot}"], world.Calls);
        // What remains is the loader, now listed so that it can be confirmed.
        var remaining = Assert.Single(result.Remaining.Games);
        Assert.Empty(remaining.ModIds);
        Assert.True(remaining.HasManagedLoader);
    }

    [Fact]
    public async Task ALoaderStateThatChangedBeforeTheRunStartsRemovesNothing()
    {
        var world = new World();
        world.Register(Skul, SkulRoot);
        world.Record(Skul, "skul-alpha");
        world.Loader[Skul] = BepInExLoaderState.InstalledExternally;
        var confirmed = await world.Service.PlanAsync(TestContext.Current.CancellationToken);
        world.Loader[Skul] = BepInExLoaderState.InstalledByCryostation;

        var result = await world.Service.RemoveAllAsync(confirmed, null, TestContext.Current.CancellationToken);

        Assert.Equal(ManagedModRemovalOutcome.PlanChanged, result.Outcome);
        Assert.Equal(0, result.RemovedModCount);
        Assert.Empty(world.Calls);
    }

    [Fact]
    public async Task ARegistrationMovedToAnotherFolderWithTheSameModListRemovesNothingAnywhere()
    {
        var world = new World();
        world.Register(Inscryption, InscryptionRoot);
        world.Register(Skul, SkulRoot);
        world.Record(Inscryption, "inscryption-alpha");
        world.Record(Skul, "skul-alpha");
        world.Loader[Inscryption] = BepInExLoaderState.InstalledByCryostation;
        var confirmed = await world.Service.PlanAsync(TestContext.Current.CancellationToken);
        // The same game ID now points at another copy that lists the same mods and loader.
        var otherCopy = Path.Combine(Games, "Skul second copy");
        world.Register(Skul, otherCopy);
        var steps = new List<ManagedModRemovalStep>();

        var result = await world.Service.RemoveAllAsync(
            confirmed, new SynchronousProgress(steps.Add), TestContext.Current.CancellationToken);

        Assert.Equal(ManagedModRemovalOutcome.PlanChanged, result.Outcome);
        Assert.Equal(0, result.RemovedModCount);
        Assert.Equal(0, result.RemovedLoaderCount);
        Assert.Empty(steps);
        // Nothing was uninstalled: not at the new folder, not at the confirmed one, not in the other game.
        Assert.Empty(world.Calls);
        Assert.Equal(
            confirmed.Games.Select(game => (game.GameId, game.ModIds.Count, game.HasManagedLoader)),
            result.Remaining.Games.Select(game => (game.GameId, game.ModIds.Count, game.HasManagedLoader)));
        Assert.NotEqual(confirmed.Games[1].RootBinding, result.Remaining.Games[1].RootBinding);
        Assert.Equal(confirmed.Games[0].RootBinding, result.Remaining.Games[0].RootBinding);

        // The current list, confirmed again, runs at the folder it was read for.
        var finished = await world.Service.RemoveAllAsync(result.Remaining, null, TestContext.Current.CancellationToken);
        Assert.Equal(ManagedModRemovalOutcome.Completed, finished.Outcome);
        Assert.Equal(
            [
                $"mod:{Inscryption}:inscryption-alpha@{InscryptionRoot}",
                $"loader:{Inscryption}@{InscryptionRoot}",
                $"mod:{Skul}:skul-alpha@{otherCopy}"
            ],
            world.Calls);
    }

    [Fact]
    public async Task TheRootBindingIsNotAPathIgnoresSpellingAndBelongsToOneServiceInstance()
    {
        var world = new World();
        world.Register(Skul, SkulRoot);
        world.Record(Skul, "skul-alpha");
        var confirmed = await world.Service.PlanAsync(TestContext.Current.CancellationToken);
        var binding = Assert.Single(confirmed.Games).RootBinding;

        Assert.NotNull(binding);
        Assert.Matches("^[0-9a-f]{64}$", binding);
        // Printing the plan or its entry never shows the folder.
        Assert.DoesNotContain("cryostation-removal-fixture", confirmed.ToString() + confirmed.Games[0], StringComparison.OrdinalIgnoreCase);

        // The same folder in another spelling is the same target.
        world.Register(Skul, SkulRoot.ToUpperInvariant() + Path.DirectorySeparatorChar);
        var again = await world.Service.PlanAsync(TestContext.Current.CancellationToken);
        Assert.Equal(binding, again.Games[0].RootBinding);

        // A plan from another service instance, or one built by hand without a binding, confirms nothing.
        var other = new World();
        other.Register(Skul, SkulRoot);
        other.Record(Skul, "skul-alpha");
        var foreign = await other.Service.PlanAsync(TestContext.Current.CancellationToken);
        Assert.NotEqual(binding, foreign.Games[0].RootBinding);
        var handMade = new ManagedModRemovalPlan(true, [new ManagedGameContent(Skul, ["skul-alpha"], HasManagedLoader: false)]);

        Assert.Equal(
            ManagedModRemovalOutcome.PlanChanged,
            (await world.Service.RemoveAllAsync(foreign, null, TestContext.Current.CancellationToken)).Outcome);
        Assert.Equal(
            ManagedModRemovalOutcome.PlanChanged,
            (await world.Service.RemoveAllAsync(handMade, null, TestContext.Current.CancellationToken)).Outcome);
        Assert.Empty(world.Calls);
    }

    [Fact]
    public async Task ARecordedInterruptedOperationAllowsRemovingTheLoaderThatAppearsOnceTheModsAreGone()
    {
        var world = new World();
        world.Register(Inscryption, InscryptionRoot);
        world.Record(Inscryption, "inscryption-alpha");
        world.Loader[Inscryption] = BepInExLoaderState.RecoveryRequired;
        var confirmed = await world.Service.PlanAsync(TestContext.Current.CancellationToken);
        var entry = Assert.Single(confirmed.Games);
        Assert.True(entry.NeedsRecovery);
        Assert.False(entry.HasManagedLoader);
        // Uninstalling the mod finishes the interrupted operation; the loader state is readable again.
        world.AfterModUninstall = _ => world.Loader[Inscryption] = BepInExLoaderState.InstalledByCryostation;

        var result = await world.Service.RemoveAllAsync(confirmed, null, TestContext.Current.CancellationToken);

        Assert.Equal(ManagedModRemovalOutcome.Completed, result.Outcome);
        Assert.Equal(1, result.RemovedLoaderCount);
        Assert.Equal(
            [$"mod:{Inscryption}:inscryption-alpha@{InscryptionRoot}", $"loader:{Inscryption}@{InscryptionRoot}"],
            world.Calls);
    }

    [Theory]
    [InlineData(BepInExLoaderState.Unavailable)]
    [InlineData(BepInExLoaderState.Incompatible)]
    public async Task AGameWithAnUnreadableLoaderStateAndNoRecordedModsIsListedAndStopsTheRun(BepInExLoaderState state)
    {
        var world = new World();
        world.Register(Inscryption, InscryptionRoot);
        world.Register(Skul, SkulRoot);
        world.Record(Inscryption, "inscryption-alpha");
        world.Loader[Inscryption] = BepInExLoaderState.InstalledByCryostation;
        // No recorded mod, and the loader state cannot be read: a recorded loader could be hidden here.
        world.Loader[Skul] = state;

        var plan = await world.Service.PlanAsync(TestContext.Current.CancellationToken);

        Assert.True(plan.IsAvailable);
        Assert.False(plan.IsEmpty);
        Assert.Equal([Inscryption, Skul], plan.Games.Select(game => game.GameId));
        Assert.False(plan.Games[0].LoaderStateUnknown);
        var unknown = plan.Games[1];
        Assert.True(unknown.LoaderStateUnknown);
        Assert.Empty(unknown.ModIds);
        Assert.False(unknown.HasManagedLoader);
        Assert.False(unknown.NeedsRecovery);

        var result = await world.Service.RemoveAllAsync(plan, null, TestContext.Current.CancellationToken);

        // The first game is restored; the run stops at the game it cannot vouch for.
        Assert.Equal(ManagedModRemovalOutcome.Failed, result.Outcome);
        var failure = Assert.IsType<ManagedModRemovalFailure>(result.Failure);
        Assert.Equal((Skul, ManagedModRemovalStepKind.Loader), (failure.GameId, failure.Kind));
        Assert.Equal(InstallationOutcome.Rejected, failure.Result.Outcome);
        Assert.Equal([Inscryption], result.RestoredGameIds);
        Assert.Equal(
            [$"mod:{Inscryption}:inscryption-alpha@{InscryptionRoot}", $"loader:{Inscryption}@{InscryptionRoot}"],
            world.Calls);
        Assert.True(Assert.Single(result.Remaining.Games).LoaderStateUnknown);

        // Alone, such a game is still something to report, never "nothing to remove".
        var only = new World();
        only.Register(Skul, SkulRoot);
        only.Loader[Skul] = state;
        var onlyPlan = await only.Service.PlanAsync(TestContext.Current.CancellationToken);
        Assert.False(onlyPlan.IsEmpty);
        foreach (var confirmed in new ManagedModRemovalPlan?[] { onlyPlan, null })
        {
            var alone = await only.Service.RemoveAllAsync(confirmed, null, TestContext.Current.CancellationToken);
            Assert.Equal(ManagedModRemovalOutcome.Failed, alone.Outcome);
            Assert.Empty(alone.RestoredGameIds);
        }

        Assert.Empty(only.Calls);
    }

    [Fact]
    public async Task AnUnknownLoaderStateThatTurnsOutToBeAManagedLoaderIsNotRemovedWithoutANewConfirmation()
    {
        var world = new World();
        world.Register(Skul, SkulRoot);
        world.Record(Skul, "skul-alpha");
        world.Loader[Skul] = BepInExLoaderState.Unavailable;
        var confirmed = await world.Service.PlanAsync(TestContext.Current.CancellationToken);
        Assert.True(Assert.Single(confirmed.Games).LoaderStateUnknown);
        world.AfterModUninstall = _ => world.Loader[Skul] = BepInExLoaderState.InstalledByCryostation;

        var result = await world.Service.RemoveAllAsync(confirmed, null, TestContext.Current.CancellationToken);

        Assert.Equal(ManagedModRemovalOutcome.PlanChanged, result.Outcome);
        Assert.Equal([$"mod:{Skul}:skul-alpha@{SkulRoot}"], world.Calls);

        // When the state resolves to "no managed loader", the game is simply restored.
        var resolved = new World();
        resolved.Register(Skul, SkulRoot);
        resolved.Record(Skul, "skul-alpha");
        resolved.Loader[Skul] = BepInExLoaderState.Incompatible;
        var plan = await resolved.Service.PlanAsync(TestContext.Current.CancellationToken);
        resolved.AfterModUninstall = _ => resolved.Loader[Skul] = BepInExLoaderState.InstalledExternally;
        var finished = await resolved.Service.RemoveAllAsync(plan, null, TestContext.Current.CancellationToken);
        Assert.Equal(ManagedModRemovalOutcome.Completed, finished.Outcome);
        Assert.Equal([Skul], finished.RestoredGameIds);
    }

    [Fact]
    public async Task StoppingDuringAnUninstallLetsThatStepFinishAndStopsBeforeTheNext()
    {
        var world = new World();
        world.Register(Inscryption, InscryptionRoot);
        world.Record(Inscryption, "inscryption-alpha");
        world.Record(Inscryption, "inscryption-beta");
        world.Loader[Inscryption] = BepInExLoaderState.InstalledByCryostation;
        using var cancellation = new CancellationTokenSource();
        // "Stop after this step" is pressed while the first uninstall is at work.
        world.DuringModUninstall = modId =>
        {
            if (modId == "inscryption-alpha")
            {
                cancellation.Cancel();
            }
        };
        var steps = new List<ManagedModRemovalStep>();

        var result = await world.Service.RemoveAllAsync(null, new SynchronousProgress(steps.Add), cancellation.Token);

        Assert.Equal(ManagedModRemovalOutcome.Cancelled, result.Outcome);
        Assert.Null(result.Failure);
        // The step in flight completed; the next one never started.
        Assert.Equal(1, result.RemovedModCount);
        Assert.Equal(0, result.RemovedLoaderCount);
        Assert.Equal([$"mod:{Inscryption}:inscryption-alpha@{InscryptionRoot}"], world.Calls);
        Assert.Single(steps);
        // No uninstall was handed a token that the run could cancel.
        Assert.Equal([false], world.UninstallTokensCanBeCancelled);
        var remaining = Assert.Single(result.Remaining.Games);
        Assert.Equal(["inscryption-beta"], remaining.ModIds);
        Assert.True(remaining.HasManagedLoader);
    }

    [Fact]
    public async Task StoppingDuringTheLastModOrTheLoaderNeverCancelsAnUninstallInFlight()
    {
        var world = new World();
        world.Register(Inscryption, InscryptionRoot);
        world.Register(Skul, SkulRoot);
        world.Record(Inscryption, "inscryption-alpha");
        world.Record(Skul, "skul-alpha");
        world.Loader[Inscryption] = BepInExLoaderState.InstalledByCryostation;
        using var duringLastMod = new CancellationTokenSource();
        world.DuringModUninstall = _ => duringLastMod.Cancel();

        var stopped = await world.Service.RemoveAllAsync(null, null, duringLastMod.Token);

        // The mod was removed; the loader step, which had not started, is not run.
        Assert.Equal(ManagedModRemovalOutcome.Cancelled, stopped.Outcome);
        Assert.Equal((1, 0), (stopped.RemovedModCount, stopped.RemovedLoaderCount));
        Assert.Equal([$"mod:{Inscryption}:inscryption-alpha@{InscryptionRoot}"], world.Calls);

        world.Calls.Clear();
        world.DuringModUninstall = null;
        using var duringLoader = new CancellationTokenSource();
        world.DuringLoaderUninstall = duringLoader.Cancel;

        var afterLoader = await world.Service.RemoveAllAsync(null, null, duringLoader.Token);

        // The loader uninstall in flight completed and its game counts as restored; the next game is untouched.
        Assert.Equal(ManagedModRemovalOutcome.Cancelled, afterLoader.Outcome);
        Assert.Equal((0, 1), (afterLoader.RemovedModCount, afterLoader.RemovedLoaderCount));
        Assert.Equal([Inscryption], afterLoader.RestoredGameIds);
        Assert.Equal([$"loader:{Inscryption}@{InscryptionRoot}"], world.Calls);
        Assert.All(world.UninstallTokensCanBeCancelled, Assert.False);
        Assert.Equal([Skul], afterLoader.Remaining.Games.Select(game => game.GameId));
    }

    [Fact]
    public async Task AModInstalledBetweenTwoStepsStopsTheRunAndKeepsTheLoader()
    {
        var world = new World();
        world.Register(Inscryption, InscryptionRoot);
        world.Register(Skul, SkulRoot);
        world.Record(Inscryption, "inscryption-alpha");
        world.Record(Inscryption, "inscryption-beta");
        world.Record(Skul, "skul-alpha");
        world.Loader[Inscryption] = BepInExLoaderState.InstalledByCryostation;
        var confirmed = await world.Service.PlanAsync(TestContext.Current.CancellationToken);
        // While the second mod is being removed, an install of a mod that needs the loader completes.
        world.AfterModUninstall = modId =>
        {
            if (modId == "inscryption-beta")
            {
                world.Record(Inscryption, "installed-meanwhile");
            }
        };

        var result = await world.Service.RemoveAllAsync(confirmed, null, TestContext.Current.CancellationToken);

        Assert.Equal(ManagedModRemovalOutcome.PlanChanged, result.Outcome);
        Assert.Equal(2, result.RemovedModCount);
        Assert.Equal(0, result.RemovedLoaderCount);
        Assert.Empty(result.RestoredGameIds);
        // The unconfirmed mod and the loader it needs stay; the next game is not started.
        Assert.Equal(
            [$"mod:{Inscryption}:inscryption-alpha@{InscryptionRoot}", $"mod:{Inscryption}:inscryption-beta@{InscryptionRoot}"],
            world.Calls);
        Assert.Equal(
            [(Inscryption, "installed-meanwhile", true), (Skul, "skul-alpha", false)],
            result.Remaining.Games.Select(game => (game.GameId, string.Join(",", game.ModIds), game.HasManagedLoader)));
    }

    [Fact]
    public async Task RecordsThatCannotBeReadAgainBeforeTheLoaderStepStopTheRunAndKeepTheLoader()
    {
        var world = new World();
        world.Register(Inscryption, InscryptionRoot);
        world.Record(Inscryption, "inscryption-alpha");
        world.Loader[Inscryption] = BepInExLoaderState.InstalledByCryostation;
        world.AfterModUninstall = _ => world.RecordsAvailable = false;

        var result = await world.Service.RemoveAllAsync(null, null, TestContext.Current.CancellationToken);

        Assert.Equal(ManagedModRemovalOutcome.Failed, result.Outcome);
        var failure = Assert.IsType<ManagedModRemovalFailure>(result.Failure);
        Assert.Equal((Inscryption, ManagedModRemovalStepKind.Loader), (failure.GameId, failure.Kind));
        Assert.Equal(0, result.RemovedLoaderCount);
        Assert.Equal([$"mod:{Inscryption}:inscryption-alpha@{InscryptionRoot}"], world.Calls);
        Assert.False(result.Remaining.IsAvailable);
    }

    /// <summary>Scripted records, registrations and uninstall services that note every call.</summary>
    private sealed class World : IInstalledModsSource, IGameInstallationService, IModInstallationService, IBepInExLoaderService
    {
        private readonly List<(string GameId, string RootPath)> _registrations = [];
        private readonly List<InstalledModInfo> _records = [];

        public World()
        {
            Service = new ManagedModRemovalService(this, this, this, this);
        }

        public ManagedModRemovalService Service { get; }

        public Dictionary<string, BepInExLoaderState> Loader { get; } = new(StringComparer.Ordinal);

        public List<string> Calls { get; } = [];

        public List<bool> UninstallTokensCanBeCancelled { get; } = [];

        public bool RecordsAvailable { get; set; } = true;

        /// <summary>Runs inside a mod uninstall, before the records change.</summary>
        public Action<string>? DuringModUninstall { get; set; }

        /// <summary>Runs after a mod uninstall has updated the records, before it returns.</summary>
        public Action<string>? AfterModUninstall { get; set; }

        public Action? DuringLoaderUninstall { get; set; }

        public event EventHandler? InstalledStateChanged
        {
            add { }
            remove { }
        }

        public event EventHandler? StateChanged
        {
            add { }
            remove { }
        }

        public void Register(string gameId, string rootPath)
        {
            _registrations.RemoveAll(entry => entry.GameId == gameId);
            _registrations.Add((gameId, rootPath));
            _registrations.Sort((left, right) => string.CompareOrdinal(left.GameId, right.GameId));
            Loader.TryAdd(gameId, BepInExLoaderState.NotInstalled);
        }

        public void Record(string gameId, string modId) =>
            _records.Add(new InstalledModInfo(gameId, modId, SemanticVersion.Parse("1.0.0")));

        public InstalledModsSnapshot GetSnapshot() =>
            new([.. _records], IsDevelopmentPreview: false, IsAvailable: RecordsAvailable);

        GameInstallationSnapshot IGameInstallationService.GetSnapshot() => new(
            _registrations
                .Select(entry => new GameInstallation(entry.GameId, entry.RootPath, GameInstallationOrigin.Manual, isAvailable: true))
                .ToList(),
            0);

        public GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath) =>
            throw new InvalidOperationException("Removing mods must not change a registration.");

        public GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath) =>
            throw new InvalidOperationException("Removing mods must not change a registration.");

        public GamePathOperationResult RegisterManualDiscImage(string gameId, string discImagePath) =>
            throw new InvalidOperationException("Removing mods must not change a registration.");

        public GamePathOperationResult RemoveManualRegistration(string gameId) =>
            throw new InvalidOperationException("Removing mods must not change a registration.");

        public bool SupportsGame(string gameId) => true;

        public Task<InstallationResult> InstallAsync(ModInstallCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Removing mods must not install anything.");

        public Task<InstallationResult> UninstallAsync(ModUninstallCommand command, CancellationToken cancellationToken)
        {
            UninstallTokensCanBeCancelled.Add(cancellationToken.CanBeCanceled);
            Calls.Add($"mod:{command.GameId}:{command.ModId}@{command.GameRootPath}");
            DuringModUninstall?.Invoke(command.ModId);
            // A real uninstall observes its token; this one would refuse if it had been cancelled.
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromResult(new InstallationResult(InstallationOutcome.Cancelled, "cancelled"));
            }

            _records.RemoveAll(record => record.GameId == command.GameId && record.ModId == command.ModId);
            AfterModUninstall?.Invoke(command.ModId);
            return Task.FromResult(new InstallationResult(InstallationOutcome.Succeeded, "removed"));
        }

        public Task<BepInExLoaderStatus> GetStatusAsync(string gameId, string gameRootPath, CancellationToken cancellationToken) =>
            Task.FromResult(new BepInExLoaderStatus(
                // As the real service does: a cancelled read reports "unavailable" instead of throwing.
                cancellationToken.IsCancellationRequested ? BepInExLoaderState.Unavailable : Loader[gameId]));

        Task<InstallationResult> IBepInExLoaderService.InstallAsync(string gameId, string gameRootPath, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Removing mods must not install a loader.");

        Task<InstallationResult> IBepInExLoaderService.UninstallAsync(string gameId, string gameRootPath, CancellationToken cancellationToken)
        {
            UninstallTokensCanBeCancelled.Add(cancellationToken.CanBeCanceled);
            Calls.Add($"loader:{gameId}@{gameRootPath}");
            DuringLoaderUninstall?.Invoke();
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromResult(new InstallationResult(InstallationOutcome.Cancelled, "cancelled"));
            }

            Loader[gameId] = BepInExLoaderState.NotInstalled;
            return Task.FromResult(new InstallationResult(InstallationOutcome.Succeeded, "removed"));
        }
    }

    private sealed class SynchronousProgress(Action<ManagedModRemovalStep> onStep) : IProgress<ManagedModRemovalStep>
    {
        public void Report(ManagedModRemovalStep value) => onStep(value);
    }
}
