using System.Security.Cryptography;
using Launcher.Core;
using Launcher.Infrastructure.GameLibrary;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Infrastructure.Tests;

public sealed class GameLibraryTests
{
    [Fact]
    public void ParsesCurrentAndLegacySteamLibraryFolderEntries()
    {
        using var directory = new TemporaryDirectory();
        var primary = Path.Combine(directory.Path, "Primary Library");
        var secondary = Path.Combine(directory.Path, "Secondary Library");
        var content =
            "\"libraryfolders\"\n{\n"
            + "\"0\" { \"path\" \"" + Escape(primary) + "\" \"apps\" {} }\n"
            + "\"1\" \"" + Escape(secondary) + "\" // legacy layout\n"
            + "}\n";

        var result = SteamLibraryFoldersParser.Parse(content);

        Assert.True(result.Succeeded);
        Assert.Equal([primary, secondary], result.LibraryPaths);
    }

    [Theory]
    [InlineData("\"libraryfolders\" { \"0\" { \"path\" \"C:\\\\Games\" }")]
    [InlineData("\"libraryfolders\" { \"0\" { \"path\" \"bad\\")]
    [InlineData("\"libraryfolders\" { \"0\" \"first\" \"0\" \"second\" }")]
    public void RejectsMalformedSteamLibraryMetadata(string content)
    {
        var result = SteamLibraryFoldersParser.Parse(content);

        Assert.False(result.Succeeded);
        Assert.Empty(result.LibraryPaths);
    }

    [Fact]
    public void DiscoversSupportedGamesAcrossSteamLibrariesWithoutWritingFiles()
    {
        using var directory = new TemporaryDirectory();
        var steamRoot = Path.Combine(directory.Path, "SteamRoot");
        var secondaryLibrary = Path.Combine(directory.Path, "OtherLibrary");
        var inscryptionPath = Path.Combine(steamRoot, "steamapps", "common", "Inscryption");
        var skulPath = Path.Combine(secondaryLibrary, "steamapps", "common", "Skul");
        Directory.CreateDirectory(inscryptionPath);
        Directory.CreateDirectory(skulPath);

        var libraryFoldersPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
        File.WriteAllText(libraryFoldersPath,
            "\"libraryfolders\" { \"0\" { \"path\" \"" + Escape(steamRoot) + "\" } "
            + "\"1\" { \"path\" \"" + Escape(secondaryLibrary) + "\" } }");
        WriteManifest(steamRoot, "1092790", "Inscryption");
        WriteManifest(secondaryLibrary, "1147560", "Skul");

        var before = SnapshotFileSystem(directory.Path);
        var discovery = new SteamInstallationDiscovery(new FixedSteamRootLocator([steamRoot]));

        var result = discovery.Discover();

        Assert.Equal(0, result.WarningCount);
        Assert.Collection(
            result.Installations.OrderBy(installation => installation.GameId),
            installation =>
            {
                Assert.Equal("inscryption", installation.GameId);
                Assert.Equal(Path.GetFullPath(inscryptionPath), installation.RootPath);
                Assert.Equal(GameInstallationOrigin.Steam, installation.Origin);
                Assert.True(installation.IsAvailable);
            },
            installation =>
            {
                Assert.Equal("skul", installation.GameId);
                Assert.Equal(Path.GetFullPath(skulPath), installation.RootPath);
                Assert.Equal(GameInstallationOrigin.Steam, installation.Origin);
                Assert.True(installation.IsAvailable);
            });
        Assert.Equal(before, SnapshotFileSystem(directory.Path));
    }

    [Fact]
    public void IgnoresTraversalManifestAndReportsUnreadableSteamEntry()
    {
        using var directory = new TemporaryDirectory();
        var steamRoot = Path.Combine(directory.Path, "SteamRoot");
        Directory.CreateDirectory(Path.Combine(steamRoot, "steamapps", "common"));
        File.WriteAllText(
            Path.Combine(steamRoot, "steamapps", "appmanifest_1092790.acf"),
            "\"AppState\" { \"appid\" \"1092790\" \"installdir\" \"..\\\\Outside\" }");

        var result = new SteamInstallationDiscovery(new FixedSteamRootLocator([steamRoot])).Discover();

        Assert.Empty(result.Installations);
        Assert.Equal(1, result.WarningCount);
    }

    [Fact]
    public void DoesNotMisidentifyAnUnrelatedSteamAppAsInscryption()
    {
        using var directory = new TemporaryDirectory();
        var steamRoot = Path.Combine(directory.Path, "SteamRoot");
        Directory.CreateDirectory(Path.Combine(steamRoot, "steamapps", "common", "OtherGame"));
        WriteManifest(steamRoot, "1091500", "OtherGame");

        var result = new SteamInstallationDiscovery(new FixedSteamRootLocator([steamRoot])).Discover();

        Assert.Empty(result.Installations);
        Assert.Equal(0, result.WarningCount);
    }

    [Fact]
    public void ValidatesOnlyExistingAbsoluteDirectoriesForKnownGames()
    {
        using var directory = new TemporaryDirectory();
        var validator = new GamePathValidator();
        var selected = Path.Combine(directory.Path, "selected");
        Directory.CreateDirectory(selected);
        var file = Path.Combine(directory.Path, "not-a-directory");
        File.WriteAllText(file, "fixture");
        var executable = Path.Combine(selected, "Game.exe");
        File.WriteAllText(executable, "synthetic executable path fixture");
        var wrongExtension = Path.Combine(selected, "Game.txt");
        File.WriteAllText(wrongExtension, "synthetic non-executable fixture");

        Assert.Equal(
            GamePathOperationError.EmptyPath,
            validator.ValidateDirectory(" ", "inscryption").Error);
        Assert.Equal(
            GamePathOperationError.InvalidPath,
            validator.ValidateDirectory("relative-folder", "inscryption").Error);
        Assert.Equal(
            GamePathOperationError.DirectoryNotFound,
            validator.ValidateDirectory(file, "inscryption").Error);
        Assert.Equal(
            GamePathOperationError.DirectoryNotFound,
            validator.ValidateDirectory(Path.Combine(directory.Path, "missing"), "inscryption").Error);
        Assert.Equal(
            GamePathOperationError.UnknownGame,
            validator.ValidateDirectory(selected, "unknown-game").Error);
        Assert.Equal(
            GamePathOperationError.InvalidExecutable,
            validator.ValidateExecutable(wrongExtension, "inscryption").Error);
        Assert.Equal(
            GamePathOperationError.ExecutableNotFound,
            validator.ValidateExecutable(Path.Combine(selected, "missing.exe"), "inscryption").Error);
        Assert.Equal(
            GamePathOperationError.ExecutableNotSupported,
            validator.ValidateExecutable(executable, "shadow-tower-abyss").Error);

        var valid = validator.ValidateDirectory(selected, "shadow-tower-abyss");
        Assert.True(valid.Succeeded);
        Assert.Equal(Path.GetFullPath(selected), valid.Installation?.RootPath);
        Assert.Equal(GameInstallationOrigin.Manual, valid.Installation?.Origin);

        var validExecutable = validator.ValidateExecutable(executable, "inscryption");
        Assert.True(validExecutable.Succeeded);
        Assert.Equal(Path.GetFullPath(selected), validExecutable.Installation?.RootPath);
        Assert.Equal(Path.GetFullPath(executable), validExecutable.Installation?.ExecutablePath);
    }

    [Fact]
    public void ManualPathPersistsAndCanBeRemovedWithoutChangingGameFiles()
    {
        using var directory = new TemporaryDirectory();
        var databasePath = Path.Combine(directory.Path, "launcher.db");
        var gameDirectory = Path.Combine(directory.Path, "user-selected");
        Directory.CreateDirectory(gameDirectory);
        var markerPath = Path.Combine(gameDirectory, "owner-data.fixture");
        var marker = "synthetic path-validation fixture";
        File.WriteAllText(markerPath, marker);
        var markerHash = SHA256.HashData(File.ReadAllBytes(markerPath));

        using (var repository = new SqliteManualGamePathRepository(databasePath))
        {
            var service = CreateService(repository);
            var saved = service.RegisterManualDirectory("shadow-tower-abyss", gameDirectory);

            Assert.True(saved.Succeeded);
            Assert.Equal(GameInstallationOrigin.Manual, saved.Installation?.Origin);
            Assert.Equal(Path.GetFullPath(gameDirectory), saved.Installation?.RootPath);
        }

        using (var repository = new SqliteManualGamePathRepository(databasePath))
        {
            var service = CreateService(repository);
            var saved = Assert.Single(service.GetSnapshot().Installations);
            Assert.Equal("shadow-tower-abyss", saved.GameId);
            Assert.True(saved.IsAvailable);

            var removal = service.RemoveManualRegistration("shadow-tower-abyss");

            Assert.True(removal.Succeeded);
            Assert.Null(removal.Installation);
            Assert.Empty(service.GetSnapshot().Installations);
        }

        Assert.True(Directory.Exists(gameDirectory));
        Assert.Equal(marker, File.ReadAllText(markerPath));
        Assert.Equal(markerHash, SHA256.HashData(File.ReadAllBytes(markerPath)));
    }

    [Fact]
    public void MissingManualDirectoryRemainsRegisteredAsUnavailable()
    {
        using var directory = new TemporaryDirectory();
        var databasePath = Path.Combine(directory.Path, "launcher.db");
        var gameDirectory = Path.Combine(directory.Path, "user-selected");
        Directory.CreateDirectory(gameDirectory);

        using (var repository = new SqliteManualGamePathRepository(databasePath))
        {
            Assert.True(CreateService(repository)
                .RegisterManualDirectory("shadow-tower-abyss", gameDirectory).Succeeded);
        }

        Directory.Delete(gameDirectory);
        using var reopenedRepository = new SqliteManualGamePathRepository(databasePath);
        var unavailable = Assert.Single(CreateService(reopenedRepository).GetSnapshot().Installations);

        Assert.False(unavailable.IsAvailable);
        Assert.Equal(Path.GetFullPath(gameDirectory), unavailable.RootPath);
    }

    [Fact]
    public void ManualExecutablePersistsAndRemovalLeavesItUntouched()
    {
        using var directory = new TemporaryDirectory();
        var databasePath = Path.Combine(directory.Path, "launcher.db");
        var gameDirectory = Path.Combine(directory.Path, "user-selected");
        Directory.CreateDirectory(gameDirectory);
        var executable = Path.Combine(gameDirectory, "Game.exe");
        var contents = "synthetic executable fixture";
        File.WriteAllText(executable, contents);
        var hash = SHA256.HashData(File.ReadAllBytes(executable));

        using (var repository = new SqliteManualGamePathRepository(databasePath))
        {
            var registered = CreateService(repository).RegisterManualExecutable("inscryption", executable);

            Assert.True(registered.Succeeded);
            Assert.Equal(Path.GetFullPath(executable), registered.Installation?.ExecutablePath);
        }

        using (var repository = new SqliteManualGamePathRepository(databasePath))
        {
            var service = CreateService(repository);
            var saved = Assert.Single(service.GetSnapshot().Installations);
            Assert.Equal(Path.GetFullPath(gameDirectory), saved.RootPath);
            Assert.Equal(Path.GetFullPath(executable), saved.ExecutablePath);

            Assert.True(service.RemoveManualRegistration("inscryption").Succeeded);
            Assert.Empty(service.GetSnapshot().Installations);
        }

        Assert.Equal(contents, File.ReadAllText(executable));
        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(executable)));
    }

    [Fact]
    public void AFailedRegistrationWriteIsReportedAndLoggedWithoutThePathOrTheMessage()
    {
        using var directory = new TemporaryDirectory();
        var gameDirectory = Directory.CreateDirectory(Path.Combine(directory.Path, "Private Person", "secret-library")).FullName;
        var executable = Path.Combine(gameDirectory, "Inscryption.exe");
        File.WriteAllText(executable, "not a real executable");
        var logger = new RecordingLogger<GameInstallationService>();
        var service = new GameInstallationService(
            new FailingManualGamePathRepository(new SqliteException($"unable to open database file '{gameDirectory}'", 14)),
            new EmptySteamInstallationDiscovery(),
            new GamePathValidator(),
            logger);

        var savedDirectory = service.RegisterManualDirectory("shadow-tower-abyss", gameDirectory);
        var savedExecutable = service.RegisterManualExecutable("inscryption", executable);
        var removed = service.RemoveManualRegistration("inscryption");

        Assert.Equal(GamePathOperationError.PersistenceUnavailable, savedDirectory.Error);
        Assert.Equal(GamePathOperationError.PersistenceUnavailable, savedExecutable.Error);
        Assert.Equal(GamePathOperationError.PersistenceUnavailable, removed.Error);
        Assert.Equal(3, logger.Entries.Count);
        Assert.All(logger.Entries, entry =>
        {
            Assert.StartsWith("Error: Could not ", entry, StringComparison.Ordinal);
            // The exception type and HRESULT, as everywhere else; never its message or the exception itself.
            Assert.Contains("Error=SqliteException (0x", entry, StringComparison.Ordinal);
        });
        Assert.Contains(logger.Entries, entry => entry.Contains("GameId=shadow-tower-abyss", StringComparison.Ordinal));
        Assert.Equal(2, logger.Entries.Count(entry => entry.Contains("GameId=inscryption", StringComparison.Ordinal)));
        logger.AssertNoEntryContains("Private Person", "secret-library", directory.Path, "unable to open", ":\\");
    }

    private sealed class FailingManualGamePathRepository(Exception failure) : IManualGamePathRepository
    {
        public IReadOnlyList<ManualGamePath> GetAll() => [];

        public void Save(string gameId, string rootPath, string? executablePath, string? discImagePath = null) => throw failure;

        public bool Remove(string gameId) => throw failure;
    }

    private static GameInstallationService CreateService(IManualGamePathRepository repository) =>
        new(repository, new EmptySteamInstallationDiscovery(), new GamePathValidator(),
            NullLogger<GameInstallationService>.Instance);

    private static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal);

    private static void WriteManifest(string library, string appId, string installDirectory)
    {
        var manifest = Path.Combine(library, "steamapps", $"appmanifest_{appId}.acf");
        File.WriteAllText(manifest,
            "\"AppState\" { \"appid\" \"" + appId + "\" \"installdir\" \"" + installDirectory + "\" }");
    }

    private static IReadOnlyDictionary<string, string> SnapshotFileSystem(string root)
    {
        var entries = Directory.GetDirectories(root, "*", SearchOption.AllDirectories)
            .ToDictionary(
                path => Path.GetRelativePath(root, path),
                _ => "directory",
                StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
        {
            entries.Add(
                Path.GetRelativePath(root, file),
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));
        }

        return entries;
    }

    private sealed class FixedSteamRootLocator(IReadOnlyList<string> roots) : ISteamRootLocator
    {
        public SteamRootSearchResult FindRoots() => new(roots, 0);
    }
}
