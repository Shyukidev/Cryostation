using Launcher.App.Artwork;
using Launcher.App.Library;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.Core;
using Launcher.Core.Installations;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

public sealed class BepInExLoaderViewModelTests
{
    [Fact]
    public async Task NotInstalledLoaderRequiresExplicitConfirmation()
    {
        var service = new FakeLoaderService(BepInExLoaderState.NotInstalled);
        var viewModel = CreateViewModel("inscryption", service);
        await viewModel.RefreshAsync();

        Assert.True(viewModel.IsVisible);
        Assert.True(viewModel.CanRequestInstall);
        Assert.False(viewModel.CanRequestUninstall);
        Assert.False(viewModel.ShowInstallConfirmation);

        viewModel.RequestInstallCommand.Execute(null);

        Assert.True(viewModel.ShowInstallConfirmation);
        Assert.Equal(0, service.InstallCalls);
        viewModel.CancelInstallCommand.Execute(null);
        Assert.False(viewModel.ShowInstallConfirmation);
    }

    [Fact]
    public async Task ExternalLoaderIsUsedAsIsAndCannotBeUninstalled()
    {
        var viewModel = CreateViewModel(
            "inscryption",
            new FakeLoaderService(BepInExLoaderState.InstalledExternally, "5.4.21"));
        await viewModel.RefreshAsync();

        Assert.Equal(AppStrings.LoaderStatusExternal, viewModel.StatusText);
        Assert.False(viewModel.CanRequestInstall);
        Assert.False(viewModel.CanRequestUninstall);
    }

    [Fact]
    public async Task OnlyAnUnchangedCryostationManagedLoaderCanRequestUninstall()
    {
        var viewModel = CreateViewModel(
            "skul",
            new FakeLoaderService(BepInExLoaderState.InstalledByCryostation, "5.4.23.6"));
        await viewModel.RefreshAsync();

        Assert.False(viewModel.CanRequestInstall);
        Assert.True(viewModel.CanRequestUninstall);
        viewModel.RequestUninstallCommand.Execute(null);
        Assert.True(viewModel.ShowUninstallConfirmation);
    }

    [Fact]
    public async Task ManagedLoaderForDifferentArchitectureCanOnlyRequestUninstall()
    {
        var viewModel = CreateViewModel(
            "inscryption",
            new FakeLoaderService(BepInExLoaderState.InstalledByCryostationIncompatible, "5.4.23.6"));
        await viewModel.RefreshAsync();

        Assert.Equal(AppStrings.LoaderStatusManagedIncompatible, viewModel.StatusText);
        Assert.Equal(AppStrings.LoaderManagedIncompatibleDescription, viewModel.Description);
        Assert.False(viewModel.CanRequestInstall);
        Assert.True(viewModel.CanRequestUninstall);

        viewModel.RequestUninstallCommand.Execute(null);

        Assert.True(viewModel.ShowUninstallConfirmation);
    }

    [Theory]
    [InlineData(BepInExLoaderState.NotInstalled)]
    [InlineData(BepInExLoaderState.InstalledByCryostation)]
    public async Task WhileRemoveAllRunsTheLoaderActionsAreDisabledWithTheReasonAndAnOpenConfirmationIsWithdrawn(
        BepInExLoaderState state)
    {
        var gate = new GameChangeGate();
        var service = new ScriptedLoaderService(state);
        var viewModel = CreateViewModel("inscryption", service, gate);
        await viewModel.RefreshAsync();
        var installs = state == BepInExLoaderState.NotInstalled;
        Assert.Equal(installs, viewModel.CanRequestInstall);
        Assert.Equal(!installs, viewModel.CanRequestUninstall);
        (installs ? viewModel.RequestInstallCommand : viewModel.RequestUninstallCommand).Execute(null);
        Assert.True(installs ? viewModel.ShowInstallConfirmation : viewModel.ShowUninstallConfirmation);
        var statusCalls = service.StatusCalls;

        gate.SetRemoveAllRunning(true);
        viewModel.OnGameChangeGateChanged();

        Assert.False(viewModel.CanRequestInstall);
        Assert.False(viewModel.CanRequestUninstall);
        Assert.False(viewModel.ShowInstallConfirmation);
        Assert.False(viewModel.ShowUninstallConfirmation);
        Assert.Equal(AppStrings.RemoveAllBlocksActions, viewModel.Description);
        // Neither a new request nor the withdrawn confirmation reaches the service.
        viewModel.RequestInstallCommand.Execute(null);
        viewModel.RequestUninstallCommand.Execute(null);
        viewModel.ConfirmInstallCommand.Execute(null);
        viewModel.ConfirmUninstallCommand.Execute(null);
        Assert.False(viewModel.ShowInstallConfirmation);
        Assert.False(viewModel.ShowUninstallConfirmation);
        Assert.Equal(0, service.InstallCalls);
        Assert.Equal(0, service.UninstallCalls);

        gate.SetRemoveAllRunning(false);
        viewModel.OnGameChangeGateChanged();

        // Afterwards the loader state is read again and the action is back.
        Assert.Equal(statusCalls + 1, service.StatusCalls);
        Assert.Equal(installs, viewModel.CanRequestInstall);
        Assert.Equal(!installs, viewModel.CanRequestUninstall);
        Assert.NotEqual(AppStrings.RemoveAllBlocksActions, viewModel.Description);
    }

    [Fact]
    public void UnsupportedGameAndUnconfiguredServiceExposeNoLoaderControls()
    {
        var unsupported = CreateViewModel("shadow-tower-abyss", new FakeLoaderService(BepInExLoaderState.NotInstalled));
        var unconfigured = CreateViewModel("inscryption", null);

        Assert.False(unsupported.IsVisible);
        Assert.False(unconfigured.IsVisible);
        Assert.False(unsupported.CanRequestInstall);
        Assert.False(unconfigured.CanRequestUninstall);
    }

    private static BepInExLoaderViewModel CreateViewModel(
        string gameId,
        IBepInExLoaderService? service,
        GameChangeGate? gate = null)
    {
        var game = new LibraryGame(
            gameId,
            gameId,
            "Test",
            2026,
            ArtworkDescriptor.Neutral,
            GameInstallationState.ManualPathRegistered,
            Path.Combine(Path.GetTempPath(), "cryostation-loader-view-model"));
        var gameViewModel = new GameViewModel(game, _ => { }, new EmptyGameLibrarySource());
        return new BepInExLoaderViewModel(gameViewModel, service, NullLogger.Instance, gate);
    }

    private sealed class FakeLoaderService(BepInExLoaderState state, string? version = null) : IBepInExLoaderService
    {
        public event EventHandler? StateChanged
        {
            add { }
            remove { }
        }

        public int InstallCalls { get; private set; }

        public bool SupportsGame(string gameId) => gameId is "inscryption" or "skul";

        public Task<BepInExLoaderStatus> GetStatusAsync(string gameId, string gameRootPath, CancellationToken cancellationToken) =>
            Task.FromResult(new BepInExLoaderStatus(state, version));

        public Task<InstallationResult> InstallAsync(string gameId, string gameRootPath, CancellationToken cancellationToken)
        {
            InstallCalls++;
            return Task.FromResult(new InstallationResult(InstallationOutcome.Succeeded, "Installed."));
        }

        public Task<InstallationResult> UninstallAsync(string gameId, string gameRootPath, CancellationToken cancellationToken) =>
            Task.FromResult(new InstallationResult(InstallationOutcome.Succeeded, "Removed."));
    }

    private sealed class EmptyGameLibrarySource : IGameLibrarySource
    {
        public int DiscoveryWarningCount => 0;
        public IReadOnlyList<LibraryGame> GetGames() => [];
        public GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);
        public GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);
        public GamePathOperationResult RemoveManualRegistration(string gameId) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);
    }
}
