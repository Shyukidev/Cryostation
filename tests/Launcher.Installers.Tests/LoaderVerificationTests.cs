using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Launcher.Core;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;
using Microsoft.Data.Sqlite;

namespace Launcher.Installers.Tests;

/// <summary>
/// "Verify files" for the Cryostation-managed loader: a temporary Unity Mono game with original
/// files at two loader destinations, the real loader installer, file system and SQLite store.
/// </summary>
public sealed class LoaderVerificationTests : IDisposable
{
    private const string GameId = "inscryption";

    private readonly TemporaryDirectory _temporary = new();
    private readonly string _workspace;
    private readonly string _root;
    private readonly SqliteInstallationStore _store;
    private readonly WindowsInstallationFileSystem _fileSystem = new();
    private readonly BepInExLoaderPackagePolicy _pin = BepInExLoaderRelease.PolicyFor(BepInExLoaderRelease.ArchitectureForGame(GameId));

    public LoaderVerificationTests()
    {
        _workspace = Directory.CreateDirectory(Path.Combine(_temporary.Path, "workspace")).FullName;
        _root = Path.Combine(_temporary.Path, "game");
        Directory.CreateDirectory(Path.Combine(_root, "MonoBleedingEdge"));
        File.WriteAllBytes(Path.Combine(_root, "UnityPlayer.dll"), [0x4D, 0x5A, 0x00]);
        File.WriteAllBytes(Path.Combine(_root, "winhttp.dll"), [0x11, 0x22, 0x33]);
        File.WriteAllText(Path.Combine(_root, "doorstop_config.ini"), "target_assembly=original.dll");
        _store = new SqliteInstallationStore(_workspace);
    }

    public void Dispose()
    {
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        _temporary.Dispose();
    }

    [Fact]
    public void AnIntactLoaderIsReportedIntactWithItsSavedOriginalsAndNothingChanges()
    {
        InstallLoader();
        var game = InstallerHarness.Snapshot(_root);
        var saved = InstallerHarness.Snapshot(Path.Combine(_workspace, "transactions"));
        var record = _store.LoadLoaderInstallation(TargetId);

        var report = Verify();

        Assert.Equal(VerificationStatus.Intact, report.Status);
        Assert.Equal(_pin.Version, report.Version);
        Assert.Null(report.PackageSha256);
        Assert.Equal(new VerificationCounts(_pin.InstalledFiles.Count, 0, 0, 0), report.Files);
        Assert.Equal(VerificationCounts.None, report.Folders);
        // The two original game files the loader replaced are kept outside the game until uninstall.
        Assert.Equal(new VerificationCounts(2, 0, 0, 0), report.OriginalBackups);
        Assert.Empty(report.Findings);
        Assert.Equal(game, InstallerHarness.Snapshot(_root));
        Assert.Equal(saved, InstallerHarness.Snapshot(Path.Combine(_workspace, "transactions")));
        Assert.Equivalent(record, _store.LoadLoaderInstallation(TargetId), strict: true);
        Assert.Empty(_store.LoadUnfinishedTransactions(TargetId));
    }

    [Fact]
    public void ChangedAndMissingLoaderFilesAndSavedOriginalsAreReported()
    {
        InstallLoader();
        File.WriteAllText(Path.Combine(_root, "winhttp.dll"), "replaced content");
        File.Delete(Path.Combine(_root, "BepInEx", "core", "BepInEx.dll"));
        var record = _store.LoadLoaderInstallation(TargetId)!;
        var winhttp = record.Files.Single(file => file.Path == "winhttp.dll").OriginalBackup!;
        var doorstop = record.Files.Single(file => file.Path == "doorstop_config.ini").OriginalBackup!;
        File.WriteAllText(BackupPath(winhttp), "tampered original");
        File.Delete(BackupPath(doorstop));
        var game = InstallerHarness.Snapshot(_root);

        var report = Verify();

        Assert.Equal(VerificationStatus.Damaged, report.Status);
        Assert.Equal(new VerificationCounts(_pin.InstalledFiles.Count - 2, 1, 1, 0), report.Files);
        Assert.Equal(new VerificationCounts(0, 1, 1, 0), report.OriginalBackups);
        Assert.Equal(
            [
                new VerificationFinding(VerifiedItemKind.File, "BepInEx/core/BepInEx.dll", VerifiedItemState.Missing, VerificationDetail.None),
                new VerificationFinding(VerifiedItemKind.OriginalBackup, "doorstop_config.ini", VerifiedItemState.Missing, VerificationDetail.None),
                new VerificationFinding(VerifiedItemKind.File, "winhttp.dll", VerifiedItemState.Modified, VerificationDetail.ContentChanged),
                new VerificationFinding(VerifiedItemKind.OriginalBackup, "winhttp.dll", VerifiedItemState.Modified, VerificationDetail.ContentChanged)
            ],
            report.Findings);
        Assert.Equal(game, InstallerHarness.Snapshot(_root));
        Assert.Equal("tampered original", File.ReadAllText(BackupPath(winhttp)));
    }

    [Fact]
    public void AWorkspaceThatDoesNotExistIsNotCreatedAndItsOriginalsCountAsMissing()
    {
        InstallLoader();
        var absent = Path.Combine(_temporary.Path, "no-workspace-here");

        var report = new BepInExInstallationVerifier(_fileSystem, _store, _store)
            .VerifyLoader(GameId, _root, absent, TestContext.Current.CancellationToken);

        Assert.Equal(VerificationStatus.Damaged, report.Status);
        Assert.Equal(new VerificationCounts(_pin.InstalledFiles.Count, 0, 0, 0), report.Files);
        Assert.Equal(new VerificationCounts(0, 0, 2, 0), report.OriginalBackups);
        Assert.False(Directory.Exists(absent));
    }

    [Fact]
    public async Task AnExternalLoaderHasNoRecordAndTheServiceReportsItAsNotInstalled()
    {
        // BepInEx 5 that the user installed: never adopted, so there is nothing to verify.
        InstallerHarness.CreateGame(_root);
        var game = InstallerHarness.Snapshot(_root);
        var log = new RecordingLogger<BepInExVerificationService>();
        var service = new BepInExVerificationService(
            () => _store,
            () => _store,
            _fileSystem,
            new FixedGames(new GameInstallation(GameId, _root, GameInstallationOrigin.Manual, isAvailable: true)),
            _ => _workspace,
            log);

        var report = await service.VerifyLoaderAsync(GameId, _root, TestContext.Current.CancellationToken);

        Assert.Equal(VerificationStatus.NotInstalled, report.Status);
        Assert.Equal(game, InstallerHarness.Snapshot(_root));
        var line = Assert.Single(log.Lines);
        Assert.Contains("loader", line, StringComparison.Ordinal);
        Assert.DoesNotContain(_temporary.Path, line, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LocatingAWorkspaceIsPathArithmeticOnly()
    {
        var located = WindowsInstallationWorkspaceProvider.LocateWorkspaceDirectory(Path.Combine(_root, "does", "not", "exist"));

        Assert.Equal(
            Path.Combine(Path.GetPathRoot(_root)!, WindowsInstallationWorkspaceProvider.WorkspaceDirectoryName),
            located);
        Assert.False(Directory.Exists(Path.Combine(_root, "does")));
        Assert.Throws<InstallationFileSystemException>(
            () => WindowsInstallationWorkspaceProvider.LocateWorkspaceDirectory("relative\\game"));
    }

    private string TargetId => InstallerHarness.TargetIdFor(_root);

    private InstallationVerificationReport Verify() =>
        new BepInExInstallationVerifier(_fileSystem, _store, _store)
            .VerifyLoader(GameId, _root, _workspace, TestContext.Current.CancellationToken);

    private string BackupPath(BepInExLoaderOriginalFileBackup backup) => Path.Combine(
        _workspace,
        "transactions",
        backup.TransactionId.ToString(CultureInfo.InvariantCulture),
        backup.WorkspaceName);

    /// <summary>Installs a fixture loader with the pinned layout through the real loader installer.</summary>
    private void InstallLoader()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in _pin.ArchiveEntries)
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write(name == "BepInEx/core/BepInEx.dll"
                    ? InstallerHarness.CreateAssembly("BepInEx", new Version(5, 4, 23, 0))
                    : Encoding.UTF8.GetBytes(name));
            }
        }

        var package = stream.ToArray();
        var fixturePolicy = new BepInExLoaderPackagePolicy(
            _pin.Version,
            package.Length,
            Convert.ToHexStringLower(SHA256.HashData(package)),
            _pin.ArchiveEntries,
            _pin.InstalledFiles,
            _pin.Architecture);
        var result = new BepInExLoaderInstaller(_fileSystem, _store, _store, TestWorkspace.Verify(_workspace), fixturePolicy)
            .Install(GameId, _root, package, TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.NotNull(_store.LoadLoaderInstallation(TargetId));
    }

    private sealed class FixedGames(GameInstallation installation) : IGameInstallationService
    {
        public GameInstallationSnapshot GetSnapshot() => new([installation], 0);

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
