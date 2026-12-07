using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Controls;
using Launcher.App.Library;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// "Remove all mods" on the Installed Mods page: confirmation, progress and summary in the view
/// model, and the button, confirmation and result wiring in the real view.
/// </summary>
public sealed class RemoveAllModsTests
{
    [AvaloniaFact]
    public async Task RequestingListsGamesAndCountsAndChangesNothingUntilConfirmed()
    {
        var service = new FakeModRemovalService { Plan = FakeModRemovalService.TwoGames() };
        var viewModel = CreateViewModel(service);
        Assert.True(viewModel.CanRequest);
        Assert.Equal(AppStrings.RemoveAllDescription, viewModel.RequestHelp);
        Assert.False(viewModel.ShowConfirmation);

        await viewModel.RequestAsync();

        Assert.True(viewModel.ShowConfirmation);
        Assert.False(viewModel.CanRequest);
        Assert.Equal(1, service.PlanCalls);
        Assert.Equal(0, service.RemoveCalls);
        Assert.Equal("Remove everything Cryostation installed in 2 games?", viewModel.ConfirmationTitle);
        Assert.Equal(
            [("Inscryption", "2 mods and the BepInEx loader"), ("Skul: The Hero Slayer", "1 mod")],
            viewModel.ConfirmationGames.Select(row => (row.Title, row.Detail)));

        viewModel.CancelCommand.Execute(null);

        Assert.False(viewModel.ShowConfirmation);
        Assert.True(viewModel.CanRequest);
        Assert.False(viewModel.HasResult);
        Assert.Equal(0, service.RemoveCalls);

        // Confirming without a pending confirmation does nothing.
        await viewModel.ConfirmAsync();
        Assert.Equal(0, service.RemoveCalls);
    }

    [AvaloniaFact]
    public async Task ConfirmingRunsTheConfirmedListShowsProgressAndSummarisesSuccess()
    {
        var gate = new TaskCompletionSource();
        var service = new FakeModRemovalService
        {
            Plan = FakeModRemovalService.TwoGames(),
            Gate = gate,
            Steps =
            [
                new ManagedModRemovalStep("inscryption", ManagedModRemovalStepKind.Mod, "cryostation-sample", 1, 4),
                new ManagedModRemovalStep("inscryption", ManagedModRemovalStepKind.Loader, null, 3, 4)
            ]
        };
        var viewModel = CreateViewModel(service);
        await viewModel.RequestAsync();

        var run = viewModel.ConfirmAsync();

        Assert.True(viewModel.IsRunning);
        Assert.False(viewModel.ShowConfirmation);
        Assert.False(viewModel.CanRequest);
        Assert.True(viewModel.CanStop);
        Assert.Same(service.Plan, service.ConfirmedPlan);
        Assert.Equal(4, viewModel.ProgressMaximum);
        Assert.Equal(2, viewModel.ProgressValue);
        Assert.Equal("Removing the BepInEx loader from Inscryption (step 3 of 4)", viewModel.ProgressText);
        Assert.Equal(AppStrings.RemoveAllRunning, viewModel.RequestButtonText);
        Assert.False(viewModel.HasResult);

        gate.SetResult();
        await run;

        Assert.False(viewModel.IsRunning);
        Assert.True(viewModel.CanRequest);
        Assert.True(viewModel.HasResult);
        Assert.Equal(StatusTone.Success, viewModel.ResultTone);
        Assert.Equal(AppStrings.RemoveAllCompletedTitle, viewModel.ResultTitle);
        Assert.StartsWith("Removed: 3 mods and 1 loader.", viewModel.ResultMessage, StringComparison.Ordinal);
        Assert.False(viewModel.HasRemaining);
        Assert.Equal(1, service.RemoveCalls);
    }

    [AvaloniaFact]
    public async Task AFailureNamesTheGameAndTheModAndListsWhatIsStillInstalled()
    {
        var logger = new CapturingLogger();
        var service = new FakeModRemovalService
        {
            Plan = FakeModRemovalService.TwoGames(),
            Result = _ => new ManagedModRemovalResult(
                ManagedModRemovalOutcome.Failed,
                ["inscryption"],
                2,
                1,
                new ManagedModRemovalFailure(
                    "skul",
                    ManagedModRemovalStepKind.Mod,
                    "skul-coop",
                    new InstallationResult(InstallationOutcome.Conflict, "A file owned by this mod was changed.")),
                new ManagedModRemovalPlan(true, [new ManagedGameContent("skul", ["skul-coop"], HasManagedLoader: false)]))
        };
        var viewModel = CreateViewModel(service, logger: logger);
        await viewModel.RequestAsync();

        await viewModel.ConfirmAsync();

        Assert.True(viewModel.HasResult);
        Assert.Equal(StatusTone.Warning, viewModel.ResultTone);
        Assert.Equal("Stopped at Skul: The Hero Slayer", viewModel.ResultTitle);
        Assert.Equal(
            "skul-coop could not be uninstalled: A file owned by this mod was changed. Removed before that: 2 mods and 1 loader. "
            + "Nothing was forced and nothing after it was changed; everything listed below is still installed.",
            viewModel.ResultMessage);
        Assert.True(viewModel.HasRemaining);
        Assert.Equal(("Skul: The Hero Slayer", "1 mod"), Assert.Single(viewModel.RemainingGames.Select(row => (row.Title, row.Detail))));
        Assert.True(viewModel.CanRequest);
        Assert.Contains(logger.Entries, entry => entry.Contains("GameId=skul", StringComparison.Ordinal)
            && entry.Contains("InstallationOutcome=Conflict", StringComparison.Ordinal));
        // The uninstall operation's message stays on screen and out of the log.
        Assert.DoesNotContain(logger.Entries, entry => entry.Contains("A file owned by this mod", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public async Task ALoaderFailureAnUnexpectedExceptionAndAChangedListAreReportedWithoutClaimingSuccess()
    {
        var service = new FakeModRemovalService
        {
            Plan = FakeModRemovalService.TwoGames(),
            Result = _ => new ManagedModRemovalResult(
                ManagedModRemovalOutcome.Failed,
                [],
                2,
                0,
                new ManagedModRemovalFailure(
                    "inscryption",
                    ManagedModRemovalStepKind.Loader,
                    null,
                    new InstallationResult(InstallationOutcome.Rejected, "The Cryostation-managed loader files have changed; no files were removed.")),
                new ManagedModRemovalPlan(true, [new ManagedGameContent("inscryption", [], HasManagedLoader: true)]))
        };
        var viewModel = CreateViewModel(service);
        await viewModel.RequestAsync();
        await viewModel.ConfirmAsync();

        Assert.Equal(StatusTone.Danger, viewModel.ResultTone);
        Assert.Equal("Stopped at Inscryption", viewModel.ResultTitle);
        Assert.StartsWith(
            "The BepInEx loader could not be removed: The Cryostation-managed loader files have changed; no files were removed.",
            viewModel.ResultMessage,
            StringComparison.Ordinal);
        Assert.Equal(("Inscryption", AppStrings.RemoveAllGameLoaderOnly), Assert.Single(viewModel.RemainingGames.Select(row => (row.Title, row.Detail))));

        service.Result = _ => throw new InvalidOperationException("secret detail");
        await viewModel.RequestAsync();
        await viewModel.ConfirmAsync();

        Assert.Equal(StatusTone.Danger, viewModel.ResultTone);
        Assert.Equal(AppStrings.RemoveAllFailedGenericTitle, viewModel.ResultTitle);
        Assert.DoesNotContain("secret detail", viewModel.ResultMessage, StringComparison.Ordinal);

        service.Result = _ => new ManagedModRemovalResult(
            ManagedModRemovalOutcome.PlanChanged, [], 0, 0, null, FakeModRemovalService.TwoGames());
        await viewModel.RequestAsync();
        await viewModel.ConfirmAsync();

        Assert.Equal(StatusTone.Warning, viewModel.ResultTone);
        Assert.Equal(AppStrings.RemoveAllChangedTitle, viewModel.ResultTitle);
        Assert.Equal(AppStrings.RemoveAllChangedMessage, viewModel.ResultMessage);
        Assert.Contains("nothing was removed", viewModel.ResultMessage, StringComparison.Ordinal);
        Assert.Equal(2, viewModel.RemainingGames.Count);
    }

    [AvaloniaFact]
    public async Task AListThatChangedDuringTheRunSaysWhatWasRemovedBeforeItStopped()
    {
        var service = new FakeModRemovalService
        {
            Plan = FakeModRemovalService.TwoGames(),
            // Two confirmed mods were removed; then an unconfirmed mod was found and the loader was kept.
            Result = _ => new ManagedModRemovalResult(
                ManagedModRemovalOutcome.PlanChanged,
                [],
                2,
                0,
                null,
                new ManagedModRemovalPlan(
                    true,
                    [
                        new ManagedGameContent("inscryption", ["installed-meanwhile"], HasManagedLoader: true),
                        new ManagedGameContent("skul", ["skul-coop"], HasManagedLoader: false)
                    ]))
        };
        var viewModel = CreateViewModel(service);
        await viewModel.RequestAsync();

        await viewModel.ConfirmAsync();

        Assert.Equal(StatusTone.Warning, viewModel.ResultTone);
        Assert.Equal(AppStrings.RemoveAllChangedTitle, viewModel.ResultTitle);
        Assert.Equal(
            "Removed: 2 mods and no loader. Then the installed mods or a loader no longer matched the list you confirmed, "
            + "so the run stopped and removed nothing else. Everything listed below is still installed.",
            viewModel.ResultMessage);
        Assert.DoesNotContain("nothing was removed", viewModel.ResultMessage, StringComparison.Ordinal);
        Assert.Equal(
            [("Inscryption", "1 mod and the BepInEx loader"), ("Skul: The Hero Slayer", "1 mod")],
            viewModel.RemainingGames.Select(row => (row.Title, row.Detail)));
    }

    [AvaloniaFact]
    public async Task AnUnknownLoaderStateAndAnInterruptedOperationAreSpelledOutBeforeTheUserConfirms()
    {
        var service = new FakeModRemovalService
        {
            Plan = new ManagedModRemovalPlan(
                true,
                [
                    new ManagedGameContent("inscryption", ["cryostation-sample"], HasManagedLoader: false, NeedsRecovery: true),
                    // No recorded mod, but the loader state could not be read: listed, never dropped.
                    new ManagedGameContent("skul", [], HasManagedLoader: false) { LoaderStateUnknown = true }
                ])
        };
        var viewModel = CreateViewModel(service);

        await viewModel.RequestAsync();

        // A game that cannot be vouched for is a confirmation with its note, not "nothing to remove".
        Assert.True(viewModel.ShowConfirmation);
        Assert.False(viewModel.HasResult);
        Assert.Equal("Remove everything Cryostation installed in 2 games?", viewModel.ConfirmationTitle);
        Assert.Equal(
            [
                ("Inscryption", "1 mod; an interrupted operation is recorded, and the BepInEx loader may be removed"),
                ("Skul: The Hero Slayer", "No mods; the BepInEx loader state could not be read, and the run stops here if it stays unreadable")
            ],
            viewModel.ConfirmationGames.Select(row => (row.Title, row.Detail)));

        // A plan that holds only such a game is shown the same way.
        service.Plan = new ManagedModRemovalPlan(
            true, [new ManagedGameContent("skul", [], HasManagedLoader: false) { LoaderStateUnknown = true }]);
        viewModel.CancelCommand.Execute(null);
        await viewModel.RequestAsync();
        Assert.True(viewModel.ShowConfirmation);
        Assert.NotEqual(AppStrings.RemoveAllNothingTitle, viewModel.ResultTitle);
        Assert.NotEqual(AppStrings.RemoveAllCompletedTitle, viewModel.ResultTitle);
    }

    [AvaloniaFact]
    public async Task TheGameChangeGateIsClosedExactlyWhileAConfirmedRunIsInProgress()
    {
        var gate = new GameChangeGate();
        var changes = new List<bool>();
        gate.Changed += (_, _) => changes.Add(gate.IsRemoveAllRunning);
        var wait = new TaskCompletionSource();
        var service = new FakeModRemovalService { Plan = FakeModRemovalService.TwoGames(), Gate = wait };
        var viewModel = CreateViewModel(service, gate: gate);

        // Reading the list and showing the confirmation block nothing.
        await viewModel.RequestAsync();
        Assert.False(gate.IsRemoveAllRunning);
        Assert.Empty(changes);

        var run = viewModel.ConfirmAsync();

        Assert.True(viewModel.IsRunning);
        Assert.True(gate.IsRemoveAllRunning);
        viewModel.StopCommand.Execute(null);
        Assert.True(gate.IsRemoveAllRunning);

        wait.SetResult();
        await run;

        Assert.False(gate.IsRemoveAllRunning);
        Assert.Equal([true, false], changes);

        // A run that fails unexpectedly opens the gate again as well.
        service.Gate = null;
        service.Result = _ => throw new InvalidOperationException("secret detail");
        await viewModel.RequestAsync();
        await viewModel.ConfirmAsync();
        Assert.False(gate.IsRemoveAllRunning);
        Assert.Equal([true, false, true, false], changes);
    }

    [AvaloniaFact]
    public async Task WhileAPerGameOperationIsInFlightRemoveAllCanBeNeitherRequestedNorConfirmed()
    {
        var gate = new GameChangeGate();
        var service = new FakeModRemovalService { Plan = FakeModRemovalService.TwoGames() };
        var viewModel = CreateViewModel(service, gate: gate);
        var notified = new List<string?>();
        viewModel.PropertyChanged += (_, args) => notified.Add(args.PropertyName);
        Assert.True(viewModel.CanRequest);

        // A per-game install, update, uninstall or loader operation is in flight.
        var first = gate.BeginGameOperation("inscryption");

        Assert.False(viewModel.CanRequest);
        Assert.Equal(AppStrings.RemoveAllBlockedByGameOperation, viewModel.RequestHelp);
        Assert.Contains(nameof(RemoveAllModsViewModel.CanRequest), notified);
        Assert.Contains(nameof(RemoveAllModsViewModel.RequestHelp), notified);
        await viewModel.RequestAsync();
        viewModel.RequestCommand.Execute(null);
        Assert.Equal(0, service.PlanCalls);
        Assert.False(viewModel.ShowConfirmation);

        // A second one overlaps; the action comes back only when the last one has ended.
        var second = gate.BeginGameOperation("inscryption");
        first.Dispose();
        first.Dispose();
        Assert.False(viewModel.CanRequest);
        notified.Clear();
        second.Dispose();
        Assert.True(viewModel.CanRequest);
        Assert.Equal(AppStrings.RemoveAllDescription, viewModel.RequestHelp);
        Assert.Contains(nameof(RemoveAllModsViewModel.CanRequest), notified);

        // An operation that starts while the confirmation is open: the list stays, confirming waits.
        await viewModel.RequestAsync();
        Assert.True(viewModel.CanConfirm);
        Assert.Null(viewModel.ConfirmBlockedReason);
        Assert.Equal(AppStrings.RemoveAllConfirmMessage, viewModel.ConfirmHelp);
        notified.Clear();
        var third = gate.BeginGameOperation("inscryption");

        Assert.False(viewModel.CanConfirm);
        Assert.Equal(AppStrings.RemoveAllBlockedByGameOperation, viewModel.ConfirmBlockedReason);
        Assert.Equal(AppStrings.RemoveAllBlockedByGameOperation, viewModel.ConfirmHelp);
        Assert.Contains(nameof(RemoveAllModsViewModel.CanConfirm), notified);
        Assert.True(viewModel.ShowConfirmation);
        await viewModel.ConfirmAsync();
        viewModel.ConfirmCommand.Execute(null);
        Assert.Equal(0, service.RemoveCalls);
        Assert.False(gate.IsRemoveAllRunning);
        Assert.False(viewModel.IsRunning);
        Assert.True(viewModel.ShowConfirmation);

        third.Dispose();

        Assert.True(viewModel.CanConfirm);
        Assert.Null(viewModel.ConfirmBlockedReason);
        await viewModel.ConfirmAsync();
        Assert.Equal(1, service.RemoveCalls);
        Assert.Same(service.Plan, service.ConfirmedPlan);
        // Without a confirmation there is nothing to confirm, blocked or not.
        Assert.False(viewModel.CanConfirm);
    }

    [Fact]
    public void TheGateCountsOverlappingOperationsAndAFailingListenerCannotLeaveOneCounted()
    {
        var gate = new GameChangeGate();
        var removeAllChanges = 0;
        gate.Changed += (_, _) => removeAllChanges++;
        var changes = new List<bool>();
        var fail = false;
        gate.GameOperationsChanged += (_, _) =>
        {
            changes.Add(gate.IsGameOperationRunning);
            if (fail)
            {
                throw new InvalidOperationException("listener failed");
            }
        };
        Assert.False(gate.IsGameOperationRunning);

        var first = gate.BeginGameOperation("inscryption");
        var second = gate.BeginGameOperation("inscryption");
        Assert.True(gate.IsGameOperationRunning);
        first.Dispose();
        first.Dispose();
        Assert.True(gate.IsGameOperationRunning);
        second.Dispose();
        Assert.False(gate.IsGameOperationRunning);
        // Listeners hear only the two edges, and the "Remove all mods" state is a separate matter.
        Assert.Equal([true, false], changes);
        Assert.Equal(0, removeAllChanges);
        Assert.False(gate.IsRemoveAllRunning);

        // A listener that fails when an operation begins: the operation is not counted, because nobody could end it.
        fail = true;
        Assert.Throws<InvalidOperationException>(() => gate.BeginGameOperation("inscryption"));
        Assert.False(gate.IsGameOperationRunning);

        // A listener that fails when the last operation ends: the operation has ended all the same.
        fail = false;
        var third = gate.BeginGameOperation("inscryption");
        fail = true;
        Assert.Throws<InvalidOperationException>(third.Dispose);
        Assert.False(gate.IsGameOperationRunning);
        third.Dispose();
        Assert.False(gate.IsGameOperationRunning);

        // The same holds for the "Remove all mods" state: it is set before anyone is told.
        gate.Changed += (_, _) => throw new InvalidOperationException("listener failed");
        Assert.Throws<InvalidOperationException>(() => gate.SetRemoveAllRunning(true));
        Assert.True(gate.IsRemoveAllRunning);
        Assert.Throws<InvalidOperationException>(() => gate.SetRemoveAllRunning(false));
        Assert.False(gate.IsRemoveAllRunning);
    }

    [AvaloniaFact]
    public async Task AFailingGateListenerNeitherStartsTheRunNorLeavesTheGateClosedOrTheActionStuck()
    {
        var gate = new GameChangeGate();
        Func<bool, bool> failsWhen = _ => true;
        gate.Changed += (_, _) =>
        {
            if (failsWhen(gate.IsRemoveAllRunning))
            {
                throw new InvalidOperationException("listener failed");
            }
        };
        var logger = new CapturingLogger();
        var service = new FakeModRemovalService { Plan = FakeModRemovalService.TwoGames() };
        var viewModel = CreateViewModel(service, logger: logger, gate: gate);
        await viewModel.RequestAsync();

        // The listener fails when the gate closes: the per-game actions may not all be disabled,
        // so nothing is removed, and the failure is reported instead of being left hanging.
        await viewModel.ConfirmAsync();

        Assert.Equal(0, service.RemoveCalls);
        Assert.False(gate.IsRemoveAllRunning);
        Assert.False(viewModel.IsRunning);
        Assert.False(viewModel.CanStop);
        Assert.True(viewModel.HasResult);
        Assert.Equal(StatusTone.Danger, viewModel.ResultTone);
        Assert.Equal(AppStrings.RemoveAllFailedGenericTitle, viewModel.ResultTitle);
        Assert.Equal(
            "The run failed unexpectedly. Removed before that: No mods and no loader. Open each game to check what is still installed.",
            viewModel.ResultMessage);
        Assert.True(viewModel.CanRequest);
        Assert.Contains(logger.Entries, entry => entry.Contains(typeof(InvalidOperationException).FullName!, StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, entry => entry.Contains("listener failed", StringComparison.Ordinal));

        // The listener fails only when the gate opens again: the run happened and is reported as it went.
        failsWhen = running => !running;
        await viewModel.RequestAsync();
        Assert.True(viewModel.ShowConfirmation);
        await viewModel.ConfirmAsync();

        Assert.Equal(1, service.RemoveCalls);
        Assert.False(gate.IsRemoveAllRunning);
        Assert.False(viewModel.IsRunning);
        Assert.Equal(AppStrings.RemoveAllCompletedTitle, viewModel.ResultTitle);
        Assert.Equal(StatusTone.Success, viewModel.ResultTone);
        Assert.True(viewModel.CanRequest);

        // With a listener that behaves, the action works as before.
        failsWhen = _ => false;
        await viewModel.RequestAsync();
        await viewModel.ConfirmAsync();
        Assert.Equal(2, service.RemoveCalls);
        Assert.Equal(AppStrings.RemoveAllCompletedTitle, viewModel.ResultTitle);
    }

    [AvaloniaFact]
    public async Task AResultThatCannotBeDescribedIsShownAsAFailedRunAndNeverLeavesTheRunHanging()
    {
        var gate = new GameChangeGate();
        var logger = new CapturingLogger();
        var titlesFail = false;
        var service = new FakeModRemovalService { Plan = FakeModRemovalService.TwoGames() };
        var viewModel = new RemoveAllModsViewModel(
            service,
            new ModStatusModel(RecordedInstalledMods.TwoGames(), new ModAssessor(new UnverifiableRequiredGameDetector()), NullLogger.Instance),
            gameId => titlesFail ? throw new InvalidOperationException("secret detail") : gameId,
            logger,
            gate);
        service.Result = _ =>
        {
            // From now on the game title, which the summary needs, cannot be looked up.
            titlesFail = true;
            return new ManagedModRemovalResult(
                ManagedModRemovalOutcome.Failed,
                ["inscryption"],
                2,
                1,
                new ManagedModRemovalFailure(
                    "skul",
                    ManagedModRemovalStepKind.Mod,
                    "skul-coop",
                    new InstallationResult(InstallationOutcome.Conflict, "A file owned by this mod was changed.")),
                new ManagedModRemovalPlan(true, [new ManagedGameContent("skul", ["skul-coop"], HasManagedLoader: false)]));
        };
        await viewModel.RequestAsync();

        await viewModel.ConfirmAsync();

        Assert.False(viewModel.IsRunning);
        Assert.False(gate.IsRemoveAllRunning);
        Assert.True(viewModel.HasResult);
        Assert.Equal(StatusTone.Danger, viewModel.ResultTone);
        Assert.Equal(AppStrings.RemoveAllFailedGenericTitle, viewModel.ResultTitle);
        // What was removed is still reported; what remains is not claimed.
        Assert.Equal(
            "The run failed unexpectedly. Removed before that: 2 mods and 1 loader. Open each game to check what is still installed.",
            viewModel.ResultMessage);
        Assert.False(viewModel.HasRemaining);
        Assert.Empty(viewModel.RemainingGames);
        Assert.True(viewModel.CanRequest);
        Assert.DoesNotContain(logger.Entries, entry => entry.Contains("secret detail", StringComparison.Ordinal));

        titlesFail = false;
        service.Result = null;
        await viewModel.RequestAsync();
        await viewModel.ConfirmAsync();
        Assert.Equal(AppStrings.RemoveAllCompletedTitle, viewModel.ResultTitle);
    }

    [AvaloniaFact]
    public async Task WhenTheRecordsCannotBeReadAfterTheRunTheSummaryDoesNotPointAtAnEmptyList()
    {
        var service = new FakeModRemovalService
        {
            Plan = FakeModRemovalService.TwoGames(),
            Result = _ => new ManagedModRemovalResult(
                ManagedModRemovalOutcome.Failed,
                ["inscryption"],
                2,
                1,
                new ManagedModRemovalFailure(
                    "skul",
                    ManagedModRemovalStepKind.Mod,
                    "skul-coop",
                    new InstallationResult(InstallationOutcome.Conflict, "A file owned by this mod was changed.")),
                ManagedModRemovalPlan.Unavailable)
        };
        var viewModel = CreateViewModel(service);
        var messages = new List<string>();

        await viewModel.RequestAsync();
        await viewModel.ConfirmAsync();

        Assert.Equal("Stopped at Skul: The Hero Slayer", viewModel.ResultTitle);
        Assert.Equal(
            "skul-coop could not be uninstalled: A file owned by this mod was changed. Removed before that: 2 mods and 1 loader. "
            + "Nothing was forced and nothing after it was changed. The installation records could not be read afterwards. "
            + "Open each game to check what is still installed.",
            viewModel.ResultMessage);
        Assert.False(viewModel.HasRemaining);
        Assert.Empty(viewModel.RemainingGames);
        messages.Add(viewModel.ResultMessage);

        // The list changed during the run, after two uninstalls.
        service.Result = _ => new ManagedModRemovalResult(
            ManagedModRemovalOutcome.PlanChanged, [], 2, 0, null, ManagedModRemovalPlan.Unavailable);
        await viewModel.RequestAsync();
        await viewModel.ConfirmAsync();

        Assert.Equal(AppStrings.RemoveAllChangedTitle, viewModel.ResultTitle);
        Assert.Equal(
            "Removed: 2 mods and no loader. Then the installed mods or a loader no longer matched the list you confirmed, "
            + "so the run stopped and removed nothing else. The installation records could not be read afterwards. "
            + "Open each game to check what is still installed.",
            viewModel.ResultMessage);
        Assert.False(viewModel.HasRemaining);
        messages.Add(viewModel.ResultMessage);

        // Stopped by the user.
        service.Result = _ => new ManagedModRemovalResult(
            ManagedModRemovalOutcome.Cancelled, [], 1, 0, null, ManagedModRemovalPlan.Unavailable);
        await viewModel.RequestAsync();
        await viewModel.ConfirmAsync();

        Assert.Equal(AppStrings.RemoveAllCancelledTitle, viewModel.ResultTitle);
        Assert.Equal(
            "Removed: 1 mod and no loader. The installation records could not be read afterwards. "
            + "Open each game to check what is still installed.",
            viewModel.ResultMessage);
        Assert.False(viewModel.HasRemaining);
        messages.Add(viewModel.ResultMessage);

        // The list changed before anything was removed: that message never pointed at a list.
        service.Result = _ => new ManagedModRemovalResult(
            ManagedModRemovalOutcome.PlanChanged, [], 0, 0, null, ManagedModRemovalPlan.Unavailable);
        await viewModel.RequestAsync();
        await viewModel.ConfirmAsync();
        Assert.Equal(AppStrings.RemoveAllChangedMessage, viewModel.ResultMessage);
        messages.Add(viewModel.ResultMessage);

        Assert.All(messages, message => Assert.DoesNotContain("listed below", message, StringComparison.OrdinalIgnoreCase));
        Assert.All(messages.Take(3), message => Assert.EndsWith("Open each game to check what is still installed.", message, StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public async Task StopCancelsTheRunAndTheSummaryShowsWhatRemains()
    {
        var gate = new TaskCompletionSource();
        var service = new FakeModRemovalService
        {
            Plan = FakeModRemovalService.TwoGames(),
            Gate = gate,
            Result = _ => new ManagedModRemovalResult(
                ManagedModRemovalOutcome.Cancelled,
                [],
                1,
                0,
                null,
                new ManagedModRemovalPlan(
                    true,
                    [
                        new ManagedGameContent("inscryption", ["inscryption-extras"], HasManagedLoader: true),
                        new ManagedGameContent("skul", ["skul-coop"], HasManagedLoader: false, NeedsRecovery: true)
                    ]))
        };
        var viewModel = CreateViewModel(service);
        await viewModel.RequestAsync();
        var run = viewModel.ConfirmAsync();
        Assert.False(service.RunToken.IsCancellationRequested);

        viewModel.StopCommand.Execute(null);

        Assert.True(service.RunToken.IsCancellationRequested);
        Assert.False(viewModel.CanStop);
        Assert.Equal(AppStrings.RemoveAllStopping, viewModel.StopButtonText);
        Assert.True(viewModel.IsRunning);

        gate.SetResult();
        await run;

        Assert.Equal(StatusTone.Warning, viewModel.ResultTone);
        Assert.Equal(AppStrings.RemoveAllCancelledTitle, viewModel.ResultTitle);
        Assert.Equal("Removed: 1 mod and no loader. Everything listed below is still installed.", viewModel.ResultMessage);
        Assert.Equal(
            [("Inscryption", "1 mod and the BepInEx loader"), ("Skul: The Hero Slayer", "1 mod; an interrupted operation is recorded, and the BepInEx loader may be removed")],
            viewModel.RemainingGames.Select(row => (row.Title, row.Detail)));
    }

    [AvaloniaFact]
    public async Task NothingInstalledAndUnreadableRecordsAreReportedWithoutAConfirmation()
    {
        var service = new FakeModRemovalService();
        var viewModel = CreateViewModel(service);

        await viewModel.RequestAsync();

        Assert.False(viewModel.ShowConfirmation);
        Assert.True(viewModel.HasResult);
        Assert.Equal(StatusTone.Neutral, viewModel.ResultTone);
        Assert.Equal(AppStrings.RemoveAllNothingTitle, viewModel.ResultTitle);
        Assert.Equal(AppStrings.RemoveAllNothingMessage, viewModel.ResultMessage);
        Assert.Equal(0, service.RemoveCalls);

        service.Plan = ManagedModRemovalPlan.Unavailable;
        await viewModel.RequestAsync();
        Assert.Equal(StatusTone.Warning, viewModel.ResultTone);
        Assert.Equal(AppStrings.RemoveAllUnavailableTitle, viewModel.ResultTitle);

        service.PlanFailure = new IOException("secret detail");
        await viewModel.RequestAsync();
        Assert.Equal(AppStrings.RemoveAllUnavailableTitle, viewModel.ResultTitle);
        Assert.DoesNotContain("secret detail", viewModel.ResultMessage, StringComparison.Ordinal);
        Assert.Equal(0, service.RemoveCalls);
    }

    [AvaloniaFact]
    public async Task TheActionIsDisabledWithItsReasonWithoutAServiceOrOwnershipRecords()
    {
        var unconfigured = CreateViewModel(null);
        Assert.False(unconfigured.CanRequest);
        Assert.Equal(AppStrings.InstallationActionsUnavailable, unconfigured.RequestHelp);
        await unconfigured.RequestAsync();
        Assert.False(unconfigured.ShowConfirmation);
        Assert.False(unconfigured.HasResult);

        var service = new FakeModRemovalService { Plan = FakeModRemovalService.TwoGames() };
        var preview = CreateViewModel(service, RecordedInstalledMods.TwoGames(developmentPreview: true));
        Assert.False(preview.CanRequest);
        Assert.Equal(AppStrings.InstallationPreviewReadOnly, preview.RequestHelp);
        await preview.RequestAsync();

        var unreadable = CreateViewModel(service, RecordedInstalledMods.TwoGames(available: false));
        Assert.False(unreadable.CanRequest);
        Assert.Equal(AppStrings.InstallationRecordsUnavailable, unreadable.RequestHelp);
        await unreadable.RequestAsync();

        Assert.Equal(0, service.PlanCalls);
        Assert.Equal(0, service.RemoveCalls);
        var none = RemoveAllModsViewModel.Unavailable();
        Assert.False(none.CanRequest);
        Assert.Equal(AppStrings.InstallationActionsUnavailable, none.RequestHelp);
    }

    [AvaloniaFact]
    public void TheButtonConfirmationAndResultAreWiredInTheInstalledModsView()
    {
        var service = new FakeModRemovalService { Plan = FakeModRemovalService.TwoGames() };
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new PreviewGameLibrarySource(),
            installedMods: RecordedInstalledMods.TwoGames(),
            modRemoval: service);
        var window = new MainWindow(viewModel) { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            viewModel.SelectedPage = viewModel.Pages[3];
            Dispatcher.UIThread.RunJobs();
            var screen = Assert.IsType<InstalledModsScreenViewModel>(viewModel.CurrentScreen);
            var view = Assert.Single(window.GetVisualDescendants().OfType<InstalledModsView>());
            var button = HeadlessInput.ByAutomationId<Button>(window, "RemoveAllModsButton");
            var confirmation = Assert.IsType<StackPanel>(view.FindControl<StackPanel>("RemoveAllConfirmation"));
            var result = Assert.IsType<StackPanel>(view.FindControl<StackPanel>("RemoveAllResult"));
            var progress = Assert.IsType<StackPanel>(view.FindControl<StackPanel>("RemoveAllProgress"));

            // Destructive styling comes from the Danger token, and the reason is on the control.
            Assert.True(button.IsEffectivelyEnabled);
            Assert.True(window.TryFindResource("Brush.Danger", out var danger));
            Assert.Same(danger, button.Foreground);
            Assert.Equal(AppStrings.RemoveAllDescription, ToolTip.GetTip(button));
            Assert.False(confirmation.IsVisible);
            Assert.False(result.IsVisible);
            Assert.False(progress.IsVisible);

            HeadlessInput.Click(window, button);

            Assert.Equal(1, service.PlanCalls);
            Assert.Equal(0, service.RemoveCalls);
            Assert.True(confirmation.IsEffectivelyVisible);
            Assert.False(button.IsEffectivelyEnabled);
            var bar = HeadlessInput.ByAutomationId<InfoBar>(window, "RemoveAllModsConfirmation");
            Assert.Equal(StatusTone.Danger, bar.Severity);
            Assert.Equal(screen.RemoveAll.ConfirmationTitle, bar.Title);
            var rows = Assert.IsType<ItemsControl>(view.FindControl<ItemsControl>("RemoveAllConfirmationGames"));
            var texts = rows.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text).ToList();
            Assert.Equal(["Inscryption", "2 mods and the BepInEx loader", "Skul: The Hero Slayer", "1 mod"], texts);

            // Cancel leaves everything installed.
            HeadlessInput.Click(window, HeadlessInput.ByAutomationId<Button>(window, "CancelRemoveAllModsButton"));
            Assert.False(confirmation.IsVisible);
            Assert.Equal(0, service.RemoveCalls);
            Assert.True(button.IsEffectivelyEnabled);

            HeadlessInput.Click(window, button);
            var confirm = HeadlessInput.ByAutomationId<Button>(window, "ConfirmRemoveAllModsButton");
            Assert.Same(danger, confirm.Foreground);
            HeadlessInput.Click(window, confirm);

            Assert.Equal(1, service.RemoveCalls);
            Assert.Same(service.Plan, service.ConfirmedPlan);
            Assert.False(confirmation.IsVisible);
            Assert.True(result.IsEffectivelyVisible);
            var summary = HeadlessInput.ByAutomationId<InfoBar>(window, "RemoveAllModsResult");
            Assert.Equal(StatusTone.Success, summary.Severity);
            Assert.Equal(AppStrings.RemoveAllCompletedTitle, summary.Title);
            Assert.StartsWith("Removed: 3 mods and 1 loader.", summary.Message, StringComparison.Ordinal);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void WithoutAnInstallationServiceTheButtonIsDisabledAndExplainsWhy()
    {
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance, new TestLoggingStatus(), new PreviewGameLibrarySource());
        var window = new MainWindow(viewModel) { Width = 760, Height = 540 };
        window.Show();
        try
        {
            viewModel.SelectedPage = viewModel.Pages[3];
            Dispatcher.UIThread.RunJobs();
            var button = HeadlessInput.ByAutomationId<Button>(window, "RemoveAllModsButton");

            Assert.False(button.IsEffectivelyEnabled);
            Assert.Equal(AppStrings.InstallationActionsUnavailable, ToolTip.GetTip(button));
            Assert.True(ToolTip.GetShowOnDisabled(button));
            Assert.Equal(AppStrings.InstallationActionsUnavailable, Avalonia.Automation.AutomationProperties.GetHelpText(button));
            // A disabled destructive button uses the muted disabled text, not the Danger color.
            Assert.True(window.TryFindResource("Brush.Danger", out var danger));
            Assert.NotSame(danger, button.Foreground);

            HeadlessInput.Click(window, button);

            var screen = Assert.IsType<InstalledModsScreenViewModel>(viewModel.CurrentScreen);
            Assert.False(screen.RemoveAll.ShowConfirmation);
            Assert.False(screen.RemoveAll.HasResult);
        }
        finally
        {
            window.Close();
        }
    }

    private static RemoveAllModsViewModel CreateViewModel(
        IManagedModRemovalService? service,
        IInstalledModsSource? records = null,
        ILogger? logger = null,
        GameChangeGate? gate = null)
    {
        var titles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["inscryption"] = "Inscryption",
            ["skul"] = "Skul: The Hero Slayer"
        };
        var status = new ModStatusModel(
            records ?? RecordedInstalledMods.TwoGames(),
            new ModAssessor(new UnverifiableRequiredGameDetector()),
            NullLogger.Instance);
        return new RemoveAllModsViewModel(
            service,
            status,
            gameId => titles.GetValueOrDefault(gameId, gameId),
            logger ?? NullLogger.Instance,
            gate);
    }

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
