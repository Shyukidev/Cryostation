using Launcher.Core;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Http;
using Launcher.Infrastructure.Installations;
using Launcher.Installers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Infrastructure.Tests.Installations;

public sealed class BepInExLoaderInstallationServiceTests
{
    [Fact]
    public async Task UnsupportedGamesNeverReachStorageOrThePackageSource()
    {
        var source = new FakePackageSource();
        var service = CreateService(source);

        var status = await service.GetStatusAsync("shadow-tower-abyss", string.Empty, TestContext.Current.CancellationToken);
        var result = await service.InstallAsync("shadow-tower-abyss", string.Empty, TestContext.Current.CancellationToken);

        Assert.Equal(BepInExLoaderState.UnsupportedGame, status.State);
        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(0, source.DownloadCalls);
    }

    [Fact]
    public async Task UnregisteredGameAndCancellationNeverDownloadThePinnedPackage()
    {
        var source = new FakePackageSource();
        var service = CreateService(source);

        var unregistered = await service.InstallAsync("inscryption", string.Empty, TestContext.Current.CancellationToken);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancelledResult = await service.InstallAsync("inscryption", string.Empty, cancelled.Token);

        Assert.Equal(InstallationOutcome.Rejected, unregistered.Outcome);
        Assert.Equal(InstallationOutcome.Cancelled, cancelledResult.Outcome);
        Assert.Equal(0, source.DownloadCalls);
    }

    [Theory]
    [InlineData("inscryption", BepInExLoaderArchitecture.X86)]
    [InlineData("skul", BepInExLoaderArchitecture.X64)]
    public async Task InstallDownloadsThePackageMatchingTheSupportedGameArchitecture(
        string gameId,
        BepInExLoaderArchitecture expectedArchitecture)
    {
        using var temporary = new TemporaryDirectory();
        var gameRoot = Directory.CreateDirectory(Path.Combine(temporary.Path, "game")).FullName;
        var workspace = Directory.CreateDirectory(Path.Combine(temporary.Path, "workspace")).FullName;
        Directory.CreateDirectory(Path.Combine(gameRoot, "MonoBleedingEdge"));
        File.WriteAllBytes(Path.Combine(gameRoot, "UnityPlayer.dll"), [0x4D, 0x5A, 0x00]);
        using var store = new SqliteInstallationStore(workspace);
        var source = new FakePackageSource();
        var game = new GameInstallation(
            gameId,
            gameRoot,
            GameInstallationOrigin.Manual,
            isAvailable: true);
        var service = new BepInExLoaderInstallationService(
            () => store,
            () => store,
            new WindowsInstallationFileSystem(),
            new FixedWorkspaceProvider(workspace),
            new SingleGameInstallationService(game),
            source,
            NullLogger<BepInExLoaderInstallationService>.Instance);

        var result = await service.InstallAsync(gameId, gameRoot, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(expectedArchitecture, Assert.Single(source.RequestedArchitectures));
        Assert.False(Directory.Exists(Path.Combine(gameRoot, "BepInEx")));
    }

    private static BepInExLoaderInstallationService CreateService(FakePackageSource source) =>
        new(
            () => throw new InvalidOperationException("Storage must not be opened by this test."),
            () => throw new InvalidOperationException("Loader storage must not be opened by this test."),
            new WindowsInstallationFileSystem(),
            new FixedWorkspaceProvider(),
            new EmptyGameInstallationService(),
            source,
            NullLogger<BepInExLoaderInstallationService>.Instance);

    private sealed class FakePackageSource : IBepInExLoaderPackageSource
    {
        public int DownloadCalls { get; private set; }
        public List<BepInExLoaderArchitecture> RequestedArchitectures { get; } = [];

        public Task<BepInExLoaderPackageDownload> DownloadAsync(
            BepInExLoaderArchitecture architecture,
            CancellationToken cancellationToken)
        {
            DownloadCalls++;
            RequestedArchitectures.Add(architecture);
            return Task.FromResult(new BepInExLoaderPackageDownload([1, 2, 3], TransferFailure.None));
        }
    }

    private sealed class FixedWorkspaceProvider(string? workspacePath = null) : IInstallationWorkspaceProvider
    {
        public VerifiedWorkspace GetWorkspaceDirectory(string gameRootPath) =>
            workspacePath is not null ? TestWorkspace.Verify(workspacePath) : throw new InvalidOperationException("The workspace must not be opened by this test.");
    }

    private sealed class SingleGameInstallationService(GameInstallation game) : IGameInstallationService
    {
        public GameInstallationSnapshot GetSnapshot() => new([game], 0);

        public GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);

        public GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);

        public GamePathOperationResult RegisterManualDiscImage(string gameId, string discImagePath) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);

        public GamePathOperationResult RemoveManualRegistration(string gameId) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);
    }

    private sealed class EmptyGameInstallationService : IGameInstallationService
    {
        public GameInstallationSnapshot GetSnapshot() => new([], 0);

        public GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);

        public GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);

        public GamePathOperationResult RegisterManualDiscImage(string gameId, string discImagePath) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);

        public GamePathOperationResult RemoveManualRegistration(string gameId) =>
            GamePathOperationResult.Failure(GamePathOperationError.UnknownGame);
    }
}
