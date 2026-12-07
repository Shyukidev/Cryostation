using Launcher.App.Library;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.Core;
using Launcher.Infrastructure.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

public sealed class GameLibrarySourceTests
{
    [Fact]
    public void MapsSteamAndManualInstallationsWithoutTreatingManualPathsAsDetected()
    {
        var fakeService = new FakeGameInstallationService(
        [
            new GameInstallation("inscryption", @"C:\Games\Inscryption", GameInstallationOrigin.Steam, isAvailable: true),
            new GameInstallation("skul", @"D:\Games\Skul", GameInstallationOrigin.Manual, isAvailable: true,
                @"D:\Games\Skul\Skul.exe"),
            new GameInstallation("shadow-tower-abyss", @"E:\Mods\STA", GameInstallationOrigin.Manual, isAvailable: false)
        ],
        warningCount: 2);
        var source = new GameLibrarySource(fakeService);
        var games = source.GetGames();

        Assert.Equal(2, source.DiscoveryWarningCount);
        Assert.Equal(GameInstallationState.SteamDetected, games[0].Installation);
        Assert.Equal(GameInstallationState.ManualPathRegistered, games[1].Installation);
        Assert.Equal(@"D:\Games\Skul\Skul.exe", games[1].ExecutablePath);
        Assert.Equal(GameInstallationState.ManualPathUnavailable, games[2].Installation);
        Assert.False(games[2].AllowsExecutableSelection);
    }

    [Fact]
    public void ManualRegistrationAndRemovalUpdateTheViewModelWithoutEnablingLaunch()
    {
        var steamInstall = new GameInstallation(
            "inscryption", @"C:\Steam\steamapps\common\Inscryption", GameInstallationOrigin.Steam, isAvailable: true);
        var fakeService = new FakeGameInstallationService([steamInstall]);
        var source = new GameLibrarySource(fakeService);
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            source);
        var game = viewModel.Games[0];
        var library = Assert.IsType<LibraryScreenViewModel>(viewModel.CurrentScreen);
        Assert.True(game.IsInstallationDetected);
        Assert.Equal(1, library.DetectedCount);

        game.RegisterManualDirectory(@"D:\Selected\Inscryption");

        Assert.False(game.IsInstallationDetected);
        Assert.Equal(AppStrings.InstallationManualPath, game.InstallationStatus);
        Assert.Equal(@"D:\Selected\Inscryption", game.InstallLocation);
        Assert.True(game.CanRemoveManualPath);
        Assert.False(game.CanLaunch);
        Assert.Equal(0, library.DetectedCount);

        game.RemoveManualRegistration();

        Assert.True(game.IsInstallationDetected);
        Assert.Equal(@"C:\Steam\steamapps\common\Inscryption", game.InstallLocation);
        Assert.False(game.CanRemoveManualPath);
        Assert.Equal(1, library.DetectedCount);
    }

    [Fact]
    public async Task ASavedDiscImageIsShownWithoutAnErrorWhenReloadingTheLibraryFails()
    {
        // q71 Low 2: the image is saved; only the following snapshot reload throws.
        const string image = @"D:\PS2 Images\Shadow Tower Abyss.chd";
        var fakeService = new FakeGameInstallationService([]);
        var log = new LogCapture();
        var source = new GameLibrarySource(fakeService, new TypedLogger<GameLibrarySource>(log));
        var game = new GameViewModel(source.GetGames().Single(candidate => candidate.Id == "shadow-tower-abyss"), _ => { }, source);
        fakeService.FailSnapshots = true;

        await game.RegisterManualDiscImageAsync(image);

        Assert.False(game.HasPathError);
        Assert.True(game.HasDiscImage);
        Assert.Equal("Shadow Tower Abyss.chd", game.DiscImageFileName);
        Assert.Equal(@"D:\PS2 Images", game.InstallLocation);
        Assert.Equal(1, fakeService.FailedSnapshots);

        // Only the exception type is logged: no message, no path.
        var entry = Assert.Single(log.Entries);
        Assert.Contains(typeof(InvalidOperationException).FullName!, entry, StringComparison.Ordinal);
        Assert.DoesNotContain(SnapshotFailureMessage, entry, StringComparison.Ordinal);
        Assert.DoesNotContain("PS2 Images", entry, StringComparison.Ordinal);

        // The next successful change reloads the library again.
        fakeService.FailSnapshots = false;
        Assert.True(source.RegisterManualDirectory("skul", @"D:\Games\Skul").Succeeded);
        Assert.Contains(source.GetGames(), candidate => candidate.Id == "shadow-tower-abyss" && candidate.DiscImagePath == image);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("executable")]
    [InlineData("remove")]
    public void EverySavedRegistrationChangeStaysSuccessfulWhenReloadingTheLibraryFails(string change)
    {
        var fakeService = new FakeGameInstallationService([]);
        var source = new GameLibrarySource(fakeService);
        fakeService.FailSnapshots = true;

        var result = change switch
        {
            "directory" => source.RegisterManualDirectory("skul", @"D:\Games\Skul"),
            "executable" => source.RegisterManualExecutable("skul", @"D:\Games\Skul\Skul.exe"),
            _ => source.RemoveManualRegistration("skul")
        };

        Assert.True(result.Succeeded);
        Assert.Equal(1, fakeService.FailedSnapshots);
    }

    [Theory]
    [InlineData(false, LogLevel.Error)]
    [InlineData(true, LogLevel.Critical)]
    public void UnreadableSavedRegistrationsAreLoggedAsCriticalOtherReloadFailuresAsErrors(bool invalidData, LogLevel expected)
    {
        // q75: InvalidDataException means the saved registrations cannot be read back.
        var fakeService = new FakeGameInstallationService([]);
        var levels = new LevelCapture<GameLibrarySource>();
        var source = new GameLibrarySource(fakeService, levels);
        fakeService.FailSnapshots = true;
        fakeService.FailWithInvalidData = invalidData;

        Assert.True(source.RegisterManualDirectory("skul", @"D:\Games\Skul").Succeeded);

        var (level, message) = Assert.Single(levels.Entries);
        Assert.Equal(expected, level);
        var type = invalidData ? typeof(InvalidDataException) : typeof(InvalidOperationException);
        Assert.Contains(type.FullName!, message, StringComparison.Ordinal);
        Assert.DoesNotContain(SnapshotFailureMessage, message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecutableSelectionIsNotOfferedForShadowTowerAbyss()
    {
        var source = new PreviewGameLibrarySource();
        var shadowTower = source.GetGames()[2];
        var viewModel = new GameViewModel(shadowTower, _ => { }, source);

        Assert.False(viewModel.CanSelectExecutable);
    }

    [Fact]
    public void ADetectedExecutableIsFlaggedAndASelectedOneIsNot()
    {
        var fakeService = new FakeGameInstallationService(
        [
            new GameInstallation(
                "inscryption", @"C:\Games\Inscryption", GameInstallationOrigin.Steam, isAvailable: true,
                @"C:\Games\Inscryption\Inscryption.exe", GameExecutableSource.Detected),
            new GameInstallation(
                "skul", @"D:\Games\Skul", GameInstallationOrigin.Manual, isAvailable: true, @"D:\Games\Skul\Skul.exe")
        ]);

        var games = new GameLibrarySource(fakeService).GetGames();

        Assert.True(games[0].ExecutableDetected);
        Assert.Equal(@"C:\Games\Inscryption\Inscryption.exe", games[0].ExecutablePath);
        Assert.False(games[1].ExecutableDetected);
        Assert.False(games[2].ExecutableDetected);
    }

    [Fact]
    public void ADetectedExecutableIsReplacedBySelectionAndReturnsWhenTheRegistrationIsRemoved()
    {
        var steamInstall = new GameInstallation(
            "inscryption", @"C:\Steam\steamapps\common\Inscryption", GameInstallationOrigin.Steam, isAvailable: true,
            @"C:\Steam\steamapps\common\Inscryption\Inscryption.exe", GameExecutableSource.Detected);
        var source = new GameLibrarySource(new FakeGameInstallationService([steamInstall]));
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            source);
        var game = viewModel.Games[0];
        Assert.True(game.HasExecutablePath);
        Assert.True(game.IsExecutableDetected);
        Assert.Equal(@"C:\Steam\steamapps\common\Inscryption\Inscryption.exe", game.InstallExecutablePath);

        game.RegisterManualExecutable(@"D:\Selected\Inscryption\Custom.exe");

        Assert.True(game.HasExecutablePath);
        Assert.False(game.IsExecutableDetected);
        Assert.Equal(@"D:\Selected\Inscryption\Custom.exe", game.InstallExecutablePath);

        game.RemoveManualRegistration();

        Assert.True(game.IsExecutableDetected);
        Assert.Equal(@"C:\Steam\steamapps\common\Inscryption\Inscryption.exe", game.InstallExecutablePath);
    }

    [Fact]
    public void ASteamGameWithoutAnExecutableOffersNoDetectedExecutable()
    {
        var steamInstall = new GameInstallation(
            "inscryption", @"C:\Steam\steamapps\common\Inscryption", GameInstallationOrigin.Steam, isAvailable: true);
        var source = new GameLibrarySource(new FakeGameInstallationService([steamInstall]));
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            source);
        var game = viewModel.Games[0];

        Assert.False(game.HasExecutablePath);
        Assert.False(game.IsExecutableDetected);
    }

    private const string SnapshotFailureMessage = "snapshot store unavailable";

    /// <summary>Gives a plain <see cref="ILogger"/> the typed shape a constructor asks for.</summary>
    private sealed class TypedLogger<T>(ILogger inner) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            inner.Log(logLevel, eventId, state, exception, formatter);
    }

    /// <summary>Records the level and formatted message of each entry.</summary>
    private sealed class LevelCapture<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class FakeGameInstallationService(
        IEnumerable<GameInstallation> installations,
        int warningCount = 0) : IGameInstallationService
    {
        private readonly Dictionary<string, GameInstallation> _installations =
            installations.ToDictionary(installation => installation.GameId, StringComparer.Ordinal);

        private readonly Dictionary<string, GameInstallation> _steam = installations
            .Where(installation => installation.Origin == GameInstallationOrigin.Steam)
            .ToDictionary(installation => installation.GameId, StringComparer.Ordinal);

        public IEnumerable<GameInstallation> Installations => _installations.Values;

        /// <summary>When set, <see cref="GetSnapshot"/> throws, as a failing store would.</summary>
        public bool FailSnapshots { get; set; }

        /// <summary>When set, a failing snapshot throws <see cref="InvalidDataException"/>, as unreadable saved data would.</summary>
        public bool FailWithInvalidData { get; set; }

        public int FailedSnapshots { get; private set; }

        public GameInstallationSnapshot GetSnapshot()
        {
            if (FailSnapshots)
            {
                FailedSnapshots++;
                throw FailWithInvalidData
                    ? new InvalidDataException(SnapshotFailureMessage)
                    : new InvalidOperationException(SnapshotFailureMessage);
            }

            return new(_installations.Values.ToArray(), warningCount);
        }

        public GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath)
        {
            var installation = new GameInstallation(
                gameId, directoryPath, GameInstallationOrigin.Manual, isAvailable: true);
            _installations[gameId] = installation;
            return GamePathOperationResult.Success(installation);
        }

        public GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath)
        {
            var root = Path.GetDirectoryName(executablePath)
                ?? throw new ArgumentException("The test executable must have a parent directory.", nameof(executablePath));
            var installation = new GameInstallation(
                gameId, root, GameInstallationOrigin.Manual, isAvailable: true, executablePath);
            _installations[gameId] = installation;
            return GamePathOperationResult.Success(installation);
        }

        public GamePathOperationResult RegisterManualDiscImage(string gameId, string discImagePath)
        {
            var root = Path.GetDirectoryName(discImagePath)
                ?? throw new ArgumentException("The test image must have a parent directory.", nameof(discImagePath));
            var installation = new GameInstallation(
                gameId, root, GameInstallationOrigin.Manual, isAvailable: true, discImagePath: discImagePath);
            _installations[gameId] = installation;
            return GamePathOperationResult.Success(installation);
        }

        public GamePathOperationResult RemoveManualRegistration(string gameId)
        {
            _installations.Remove(gameId);
            var fallback = _steam.GetValueOrDefault(gameId);
            if (fallback is not null)
            {
                _installations[gameId] = fallback;
            }

            return GamePathOperationResult.Success(fallback);
        }
    }
}
