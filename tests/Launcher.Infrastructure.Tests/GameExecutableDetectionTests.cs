using Launcher.Core;
using Launcher.Core.Launching;
using Launcher.Infrastructure.GameLibrary;
using Launcher.Infrastructure.Launching;
using Launcher.Infrastructure.Tests.Launching;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Infrastructure.Tests;

/// <summary>
/// A Steam-detected or folder-registered game uses its usual executable when the user selected
/// none. The names belong to the launcher, nothing is persisted, and the launch planner still
/// validates the file again before every launch.
/// </summary>
public sealed class GameExecutableDetectionTests : IDisposable
{
    private readonly TemporaryDirectory _directory = new();
    private readonly List<IDisposable> _disposables = [];
    private SqliteManualGamePathRepository? _repository;

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        _directory.Dispose();
    }

    [Theory]
    [InlineData("inscryption", "Inscryption.exe")]
    [InlineData("skul", "Skul.exe")]
    public void ASteamInstallationUsesTheGamesUsualExecutable(string gameId, string fileName)
    {
        var root = GameFolder(fileName);
        var service = CreateService(Steam(gameId, root));

        var installation = Assert.Single(service.GetSnapshot().Installations);

        Assert.Equal(GameInstallationOrigin.Steam, installation.Origin);
        Assert.Equal(Path.Combine(root, fileName), installation.ExecutablePath);
        Assert.Equal(GameExecutableSource.Detected, installation.ExecutableSource);
    }

    [Fact]
    public void ASteamInstallationWithoutTheUsualFileHasNoExecutableAndNothingIsGuessed()
    {
        var empty = GameFolder();
        var renamed = GameFolder("Game.exe", "Inscryption Launcher.exe", "Skul.exe");
        var service = CreateService(Steam("inscryption", renamed), Steam("skul", empty));

        var installations = service.GetSnapshot().Installations.ToDictionary(installation => installation.GameId);

        Assert.Null(installations["inscryption"].ExecutablePath);
        Assert.Equal(GameExecutableSource.None, installations["inscryption"].ExecutableSource);
        Assert.Null(installations["skul"].ExecutablePath);
        Assert.Equal(GameExecutableSource.None, installations["skul"].ExecutableSource);
    }

    [Fact]
    public void AMissingGameFolderIsNotProbedAndDoesNotFail()
    {
        var service = CreateService(Steam("inscryption", Path.Combine(_directory.Path, "Missing Folder")));

        var installation = Assert.Single(service.GetSnapshot().Installations);

        Assert.Null(installation.ExecutablePath);
    }

    [Fact]
    public void AGameWithoutAKnownExecutableNameIsNeverDetected()
    {
        var root = GameFolder("Shadow Tower Abyss.exe", "ShadowTowerAbyss.exe", "Game.exe");
        var service = CreateService(Steam("shadow-tower-abyss", root));

        var installation = Assert.Single(service.GetSnapshot().Installations);

        Assert.Null(installation.ExecutablePath);
        Assert.Equal(GameExecutableSource.None, installation.ExecutableSource);
    }

    [Fact]
    public void AFolderNamedLikeTheExecutableIsNotUsed()
    {
        var root = GameFolder();
        Directory.CreateDirectory(Path.Combine(root, "Inscryption.exe"));
        var service = CreateService(Steam("inscryption", root));

        Assert.Null(Assert.Single(service.GetSnapshot().Installations).ExecutablePath);
    }

    [Fact]
    public void AnExecutableThatIsALinkIsNotUsed()
    {
        var root = GameFolder();
        var outside = Path.Combine(_directory.Path, "Outside.exe");
        File.WriteAllText(outside, "synthetic executable fixture");
        if (!FileSystemLinks.TryCreateFileLink(Path.Combine(root, "Inscryption.exe"), outside))
        {
            Assert.Skip("Creating file symbolic links requires Developer Mode or the symbolic-link privilege.");
        }

        var service = CreateService(Steam("inscryption", root));

        Assert.Null(Assert.Single(service.GetSnapshot().Installations).ExecutablePath);
    }

    [Fact]
    public void ASelectedExecutableIsNeverReplacedByTheUsualOne()
    {
        var root = GameFolder("Inscryption.exe", "Custom.exe");
        var service = CreateService(Steam("inscryption", root));

        var registered = service.RegisterManualExecutable("inscryption", Path.Combine(root, "Custom.exe"));

        Assert.True(registered.Succeeded);
        Assert.Equal(GameExecutableSource.UserSelected, registered.Installation?.ExecutableSource);
        var installation = Assert.Single(service.GetSnapshot().Installations);
        Assert.Equal(GameInstallationOrigin.Manual, installation.Origin);
        Assert.Equal(Path.Combine(root, "Custom.exe"), installation.ExecutablePath);
        Assert.Equal(GameExecutableSource.UserSelected, installation.ExecutableSource);
    }

    [Fact]
    public void RegisteringAFolderUsesTheUsualExecutableWithoutSavingIt()
    {
        var root = GameFolder("Inscryption.exe");
        var service = CreateService();

        var registered = service.RegisterManualDirectory("inscryption", root);

        Assert.True(registered.Succeeded);
        Assert.Equal(Path.Combine(root, "Inscryption.exe"), registered.Installation?.ExecutablePath);
        Assert.Equal(GameExecutableSource.Detected, registered.Installation?.ExecutableSource);
        var saved = Assert.Single(_repository!.GetAll());
        Assert.Null(saved.ExecutablePath);

        var installation = Assert.Single(service.GetSnapshot().Installations);
        Assert.Equal(GameInstallationOrigin.Manual, installation.Origin);
        Assert.Equal(GameExecutableSource.Detected, installation.ExecutableSource);
    }

    [Fact]
    public void RemovingARegistrationFallsBackToTheSteamInstallationAndItsUsualExecutable()
    {
        var steamRoot = GameFolder("Skul.exe");
        var manualRoot = GameFolder();
        var service = CreateService(Steam("skul", steamRoot));
        Assert.True(service.RegisterManualDirectory("skul", manualRoot).Succeeded);
        Assert.Null(Assert.Single(service.GetSnapshot().Installations).ExecutablePath);

        var removal = service.RemoveManualRegistration("skul");

        Assert.True(removal.Succeeded);
        Assert.Equal(GameInstallationOrigin.Steam, removal.Installation?.Origin);
        Assert.Equal(Path.Combine(steamRoot, "Skul.exe"), removal.Installation?.ExecutablePath);
        Assert.Equal(GameExecutableSource.Detected, removal.Installation?.ExecutableSource);
    }

    [Fact]
    public void DetectionIsRepeatedForEverySnapshot()
    {
        var root = GameFolder("Skul.exe");
        var executable = Path.Combine(root, "Skul.exe");
        var service = CreateService(Steam("skul", root));
        Assert.Equal(executable, Assert.Single(service.GetSnapshot().Installations).ExecutablePath);

        File.Delete(executable);
        Assert.Null(Assert.Single(service.GetSnapshot().Installations).ExecutablePath);

        Directory.CreateDirectory(executable);
        Assert.Null(Assert.Single(service.GetSnapshot().Installations).ExecutablePath);

        Directory.Delete(executable);
        File.WriteAllText(executable, "synthetic executable fixture");
        Assert.Equal(executable, Assert.Single(service.GetSnapshot().Installations).ExecutablePath);
    }

    [Fact]
    public void AReplacedExecutableIsRejectedByTheLaunchPlannerEvenAfterItWasDetected()
    {
        var root = GameFolder("Skul.exe");
        var executable = Path.Combine(root, "Skul.exe");
        var service = CreateService(Steam("skul", root));
        var detected = Assert.Single(service.GetSnapshot().Installations);
        Assert.Equal(GameExecutableSource.Detected, detected.ExecutableSource);

        var outside = Path.Combine(_directory.Path, "Outside.exe");
        File.WriteAllText(outside, "synthetic executable fixture");
        File.Delete(executable);
        if (!FileSystemLinks.TryCreateFileLink(executable, outside))
        {
            Assert.Skip("Creating file symbolic links requires Developer Mode or the symbolic-link privilege.");
        }

        var exception = Assert.Throws<GameLaunchException>(
            () => new WindowsGameLaunchPlanner().Plan(detected, new GameLaunchProfile("skul")).Dispose());
        Assert.Equal(GameLaunchError.ExecutableNotAllowed, exception.Error);
    }

    [Fact]
    public async Task ASteamInstallationLaunchesItsUsualExecutableWithoutManualSelection()
    {
        NonElevated.Require("the launcher refuses to start games while elevated.");

        using var game = new ProbeGame();
        game.CopyProbe(game.Root, "Skul.exe");
        game.Configure(exitCode: 5, directory: game.Root);
        var installations = CreateService(Steam("skul", game.Root));
        var profiles = new SqliteLaunchProfileRepository(Path.Combine(_directory.Path, "launches.db"));
        _disposables.Add(profiles);
        using var launcher = new GameLaunchService(installations, profiles, NullLogger<GameLaunchService>.Instance);
        var statuses = new StatusRecorder(launcher, "skul");

        var result = await launcher.LaunchAsync("skul", TestToken);

        Assert.True(result.Started);
        var started = Assert.Single(game.WaitForResults(1, game.Root));
        Assert.Equal(Path.Combine(game.Root, "Skul.exe"), started.ProcessPath, ignoreCase: true);
        Assert.Equal(game.Root, started.WorkingDirectory, ignoreCase: true);
        Assert.Equal(5, statuses.WaitFor(status => status.State == GameRunState.Exited).ExitCode);
    }

    private GameInstallationService CreateService(params GameInstallation[] steamInstallations)
    {
        _repository = new SqliteManualGamePathRepository(Path.Combine(_directory.Path, $"paths-{Guid.NewGuid():N}.db"));
        _disposables.Add(_repository);
        return new GameInstallationService(
            _repository,
            new FixedSteamInstallationDiscovery(steamInstallations),
            new GamePathValidator(),
            NullLogger<GameInstallationService>.Instance);
    }

    private string GameFolder(params string[] files)
    {
        var root = Path.Combine(_directory.Path, $"Game {Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        foreach (var file in files)
        {
            File.WriteAllText(Path.Combine(root, file), "synthetic executable fixture");
        }

        return root;
    }

    private static GameInstallation Steam(string gameId, string root) =>
        new(gameId, root, GameInstallationOrigin.Steam, isAvailable: true);

    private sealed class FixedSteamInstallationDiscovery(IReadOnlyList<GameInstallation> installations) : ISteamInstallationDiscovery
    {
        public SteamInstallationDiscoveryResult Discover() => new(installations, 0);
    }
}
