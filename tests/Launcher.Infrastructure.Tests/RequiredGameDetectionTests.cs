using System.Security.Cryptography;
using Launcher.Core;
using Launcher.Core.Mods;
using Launcher.Infrastructure.GameLibrary;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Infrastructure.Tests;

/// <summary>
/// A mod can require a game that is not in the library, such as CloverPit. It counts as present
/// only when Steam reports it installed, it is never a library installation, and every check that
/// cannot be answered fails closed. Nothing here touches a real Steam library.
/// </summary>
public sealed class RequiredGameDetectionTests : IDisposable
{
    private const string CloverPitAppId = "3314790";
    private const string InscryptionAppId = "1092790";

    private static readonly IReadOnlyDictionary<string, string> LibraryNames =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["inscryption"] = "Inscryption",
            ["skul"] = "Skul: The Hero Slayer",
            ["shadow-tower-abyss"] = "Shadow Tower Abyss"
        };

    private readonly TemporaryDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void CloverPitIsPresentWhenSteamHasItsManifestAndInstallFolder()
    {
        var library = SteamLibrary();
        InstallSteamApp(library, CloverPitAppId, "CloverPit");

        var status = Detector(Discovery(library)).Check("cloverpit");

        Assert.Equal(RequiredGameState.Present, status.State);
        Assert.Equal("CloverPit", status.DisplayName);
        Assert.True(status.IsSatisfied);
    }

    [Fact]
    public void CloverPitIsMissingWhenSteamHasNoManifestForIt()
    {
        var library = SteamLibrary();
        InstallSteamApp(library, InscryptionAppId, "Inscryption");

        var status = Detector(Discovery(library)).Check("cloverpit");

        Assert.Equal(RequiredGameState.Missing, status.State);
        Assert.False(status.IsSatisfied);
    }

    [Fact]
    public void CloverPitIsMissingWhenSteamIsNotInstalled()
    {
        var status = Detector(new EmptySteamInstallationDiscovery()).Check("cloverpit");

        Assert.Equal(RequiredGameState.Missing, status.State);
        Assert.Equal("CloverPit", status.DisplayName);
    }

    [Fact]
    public void CloverPitIsMissingWhenItsInstallFolderIsGone()
    {
        var library = SteamLibrary();
        WriteManifest(library, CloverPitAppId, "CloverPit");
        var discovery = Discovery(library);

        Assert.Equal(RequiredGameState.Missing, Detector(discovery).Check("cloverpit").State);
        var result = discovery.Discover();
        Assert.Empty(result.PrerequisiteGameIds);
        Assert.Equal(1, result.WarningCount);
    }

    [Theory]
    [InlineData("..\\\\Outside")]
    [InlineData("C:\\\\Windows")]
    [InlineData("Nested\\\\CloverPit")]
    [InlineData("..")]
    public void CloverPitIsMissingWhenItsManifestPointsOutsideTheLibrary(string installDirectory)
    {
        var library = SteamLibrary();
        Directory.CreateDirectory(Path.Combine(_directory.Path, "Outside"));
        WriteManifest(library, CloverPitAppId, installDirectory);

        var status = Detector(Discovery(library)).Check("cloverpit");

        Assert.Equal(RequiredGameState.Missing, status.State);
    }

    [Fact]
    public void AManifestWhoseAppIdDiffersFromItsFileNameIsNotCloverPit()
    {
        var library = SteamLibrary();
        Directory.CreateDirectory(Path.Combine(library, "steamapps", "common", "Impostor"));
        File.WriteAllText(
            Path.Combine(library, "steamapps", $"appmanifest_{CloverPitAppId}.acf"),
            "\"AppState\" { \"appid\" \"1091500\" \"installdir\" \"Impostor\" }");
        var discovery = Discovery(library);

        Assert.Equal(RequiredGameState.Missing, Detector(discovery).Check("cloverpit").State);
        Assert.Empty(discovery.Discover().Installations);
    }

    [Fact]
    public void CloverPitInASecondaryLibraryIsFound()
    {
        var primary = SteamLibrary("Primary");
        var secondary = SteamLibrary("Secondary");
        File.WriteAllText(
            Path.Combine(primary, "steamapps", "libraryfolders.vdf"),
            "\"libraryfolders\" { \"0\" { \"path\" \"" + Escape(primary) + "\" } "
            + "\"1\" { \"path\" \"" + Escape(secondary) + "\" } }");
        InstallSteamApp(secondary, CloverPitAppId, "CloverPit");

        var status = Detector(Discovery(primary)).Check("cloverpit");

        Assert.Equal(RequiredGameState.Present, status.State);
    }

    [Fact]
    public void CloverPitIsNeverReportedAsAGameInstallation()
    {
        var library = SteamLibrary();
        InstallSteamApp(library, CloverPitAppId, "CloverPit");
        InstallSteamApp(library, InscryptionAppId, "Inscryption");

        var result = Discovery(library).Discover();

        var installation = Assert.Single(result.Installations);
        Assert.Equal("inscryption", installation.GameId);
        Assert.Equal(["cloverpit"], result.PrerequisiteGameIds);
        Assert.Equal(0, result.WarningCount);
    }

    [Fact]
    public void ThePrerequisiteInTwoLibrariesIsReportedOnceWithoutAWarning()
    {
        var primary = SteamLibrary("Primary");
        var secondary = SteamLibrary("Secondary");
        File.WriteAllText(
            Path.Combine(primary, "steamapps", "libraryfolders.vdf"),
            "\"libraryfolders\" { \"0\" { \"path\" \"" + Escape(primary) + "\" } "
            + "\"1\" { \"path\" \"" + Escape(secondary) + "\" } }");
        InstallSteamApp(primary, CloverPitAppId, "CloverPit");
        InstallSteamApp(secondary, CloverPitAppId, "CloverPit");

        var result = Discovery(primary).Discover();

        Assert.Equal(["cloverpit"], result.PrerequisiteGameIds);
        Assert.Equal(0, result.WarningCount);
    }

    [Fact]
    public void DetectionDoesNotChangeTheSteamLibrary()
    {
        var library = SteamLibrary();
        InstallSteamApp(library, CloverPitAppId, "CloverPit");
        InstallSteamApp(library, InscryptionAppId, "Inscryption");
        var before = SnapshotFileSystem(_directory.Path);

        _ = Detector(Discovery(library)).Check("cloverpit");
        _ = Detector(Discovery(library)).Check("inscryption");

        Assert.Equal(before, SnapshotFileSystem(_directory.Path));
    }

    [Fact]
    public void ALibraryGameIsPresentOnlyWithAnAvailableInstallation()
    {
        var installations = new FixedInstallationService(
            Installation("inscryption", available: true),
            Installation("skul", available: false));
        var detector = Detector(new EmptySteamInstallationDiscovery(), installations);

        var inscryption = detector.Check("inscryption");
        Assert.Equal(RequiredGameState.Present, inscryption.State);
        Assert.Equal("Inscryption", inscryption.DisplayName);
        Assert.Equal(RequiredGameState.Missing, detector.Check("skul").State);
        Assert.Equal("Skul: The Hero Slayer", detector.Check("skul").DisplayName);
        Assert.Equal(RequiredGameState.Missing, detector.Check("shadow-tower-abyss").State);
    }

    [Fact]
    public void ALibraryInstallationDoesNotSatisfyAnotherGame()
    {
        var installations = new FixedInstallationService(Installation("inscryption", available: true));

        var status = Detector(new EmptySteamInstallationDiscovery(), installations).Check("cloverpit");

        Assert.Equal(RequiredGameState.Missing, status.State);
    }

    [Theory]
    [InlineData("some-other-game")]
    [InlineData("CLOVERPIT")]
    [InlineData("3314790")]
    public void AnUnknownGameCannotBeVerified(string gameId)
    {
        var library = SteamLibrary();
        InstallSteamApp(library, CloverPitAppId, "CloverPit");

        var status = Detector(Discovery(library)).Check(gameId);

        Assert.Equal(RequiredGameState.Unverifiable, status.State);
        Assert.Equal(gameId, status.DisplayName);
        Assert.False(status.IsSatisfied);
    }

    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(InvalidDataException))]
    [InlineData(typeof(SqliteException))]
    public void AFailedCheckIsUnverifiableAndLogsNoPath(Type failure)
    {
        var logger = new RecordingLogger<RequiredGameDetector>();
        const string secret = "C:\\Users\\Private Person\\Steam\\secret-library";
        var exception = (Exception)(failure == typeof(SqliteException)
            ? new SqliteException(secret, 5)
            : Activator.CreateInstance(failure, secret)!);
        var detector = new RequiredGameDetector(
            new FixedInstallationService(),
            new ThrowingDiscovery(exception),
            LibraryNames,
            logger);

        var status = detector.Check("cloverpit");

        Assert.Equal(RequiredGameState.Unverifiable, status.State);
        Assert.NotEmpty(logger.Entries);
        logger.AssertNoEntryContains("Private Person", "secret-library", "C:\\");
    }

    [Fact]
    public void AFailedInstallationLookupIsUnverifiable()
    {
        var detector = new RequiredGameDetector(
            new ThrowingInstallationService(new IOException("C:\\Users\\Private Person\\launcher.db")),
            new EmptySteamInstallationDiscovery(),
            LibraryNames,
            NullLogger<RequiredGameDetector>.Instance);

        Assert.Equal(RequiredGameState.Unverifiable, detector.Check("inscryption").State);
    }

    [Fact]
    public void AnUnexpectedFailureIsNotHidden()
    {
        var detector = new RequiredGameDetector(
            new FixedInstallationService(),
            new ThrowingDiscovery(new InvalidOperationException("bug")),
            LibraryNames,
            NullLogger<RequiredGameDetector>.Instance);

        Assert.Throws<InvalidOperationException>(() => detector.Check("cloverpit"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void AnEmptyGameIdIsRejected(string? gameId)
    {
        var detector = Detector(new EmptySteamInstallationDiscovery());

        Assert.ThrowsAny<ArgumentException>(() => detector.Check(gameId!));
    }

    [Fact]
    public void TheEvaluatorBlocksTheFixtureThatNeedsCloverPitUntilSteamReportsIt()
    {
        var library = SteamLibrary();
        var installations = new FixedInstallationService(Installation("inscryption", available: true));
        var evaluator = new ModEligibilityEvaluator(Detector(Discovery(library), installations));
        var catalog = TestFixtures.Catalog;
        var mod = catalog.Mods.Single(candidate => candidate.Id == "fixture-requires-cloverpit");
        var release = Assert.Single(mod.Releases);

        var blocked = evaluator.Evaluate(catalog, mod, release, "inscryption", []);

        Assert.True(blocked.IsBlocked);
        var issue = Assert.Single(blocked.BlockingIssues);
        Assert.Equal(ModIssueKind.RequiredGameMissing, issue.Kind);
        Assert.Equal("cloverpit", issue.SubjectId);

        InstallSteamApp(library, CloverPitAppId, "CloverPit");
        var allowed = evaluator.Evaluate(catalog, mod, release, "inscryption", []);

        Assert.False(allowed.IsBlocked);
        Assert.All(allowed.RequiredGames, game => Assert.True(game.IsSatisfied));
    }

    [Fact]
    public void TheEvaluatorBlocksTheFixtureWhenTheCheckFails()
    {
        var evaluator = new ModEligibilityEvaluator(new RequiredGameDetector(
            new FixedInstallationService(Installation("inscryption", available: true)),
            new ThrowingDiscovery(new IOException("unreadable")),
            LibraryNames,
            NullLogger<RequiredGameDetector>.Instance));
        var catalog = TestFixtures.Catalog;
        var mod = catalog.Mods.Single(candidate => candidate.Id == "fixture-requires-cloverpit");

        var result = evaluator.Evaluate(catalog, mod, Assert.Single(mod.Releases), "inscryption", []);

        Assert.True(result.IsBlocked);
        Assert.Equal(ModIssueKind.RequiredGameUnverifiable, Assert.Single(result.BlockingIssues).Kind);
    }

    private string SteamLibrary(string name = "SteamRoot")
    {
        var library = Path.Combine(_directory.Path, name);
        Directory.CreateDirectory(Path.Combine(library, "steamapps", "common"));
        return library;
    }

    private static void InstallSteamApp(string library, string appId, string installDirectory)
    {
        Directory.CreateDirectory(Path.Combine(library, "steamapps", "common", installDirectory));
        WriteManifest(library, appId, installDirectory);
    }

    private static void WriteManifest(string library, string appId, string installDirectory) =>
        File.WriteAllText(
            Path.Combine(library, "steamapps", $"appmanifest_{appId}.acf"),
            "\"AppState\" { \"appid\" \"" + appId + "\" \"installdir\" \"" + installDirectory + "\" }");

    private static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal);

    private SteamInstallationDiscovery Discovery(string library) => new(new FixedSteamRootLocator([library]));

    private GameInstallation Installation(string gameId, bool available) =>
        new(gameId, Path.Combine(_directory.Path, gameId), GameInstallationOrigin.Manual, available);

    private static RequiredGameDetector Detector(
        ISteamInstallationDiscovery steam,
        IGameInstallationService? installations = null) =>
        new(installations ?? new FixedInstallationService(), steam, LibraryNames, NullLogger<RequiredGameDetector>.Instance);

    private static IReadOnlyDictionary<string, string> SnapshotFileSystem(string root)
    {
        var entries = Directory.GetDirectories(root, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(root, path), _ => "directory", StringComparer.Ordinal);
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

    private sealed class ThrowingDiscovery(Exception exception) : ISteamInstallationDiscovery
    {
        public SteamInstallationDiscoveryResult Discover() => throw exception;
    }

    private class FixedInstallationService(params GameInstallation[] installations) : IGameInstallationService
    {
        public virtual GameInstallationSnapshot GetSnapshot() => new(installations, 0);

        public GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath) =>
            throw new NotSupportedException();

        public GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath) =>
            throw new NotSupportedException();

        public GamePathOperationResult RegisterManualDiscImage(string gameId, string discImagePath) =>
            throw new NotSupportedException();

        public GamePathOperationResult RemoveManualRegistration(string gameId) => throw new NotSupportedException();
    }

    private sealed class ThrowingInstallationService(Exception exception) : FixedInstallationService
    {
        public override GameInstallationSnapshot GetSnapshot() => throw exception;
    }
}
