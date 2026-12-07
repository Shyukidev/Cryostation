using Launcher.Core;
using Launcher.Core.Installations;
using Launcher.Infrastructure.Installations;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Installers.Tests;

/// <summary>
/// ADR 0015 phase 3, what the app reads from the backend: the number of preloader patcher files of
/// the checked or installed package (the confirmation notice of section 9), and the per-mod
/// "has preloader patcher" flag of the installed-mod list (the diagnostics boolean).
/// </summary>
public sealed class PatcherPackagePhase3Tests
{
    [Fact]
    public void TheCheckAndTheInstallationNameThePatcherFilesOfAPatcherPackage()
    {
        using var harness = new InstallerHarness();
        var package = PatcherPackagePhase2Tests.Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());

        var check = harness.Installer().CheckInstall(harness.Request(package), TestContext.Current.CancellationToken);
        var result = harness.Install(package);

        Assert.True(check.Succeeded, check.Message);
        Assert.Equal(1, check.PreloaderPatcherFiles);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(1, result.PreloaderPatcherFiles);
    }

    [Fact]
    public void APackageWithoutPatchersFilesNamesNone()
    {
        using var harness = new InstallerHarness();
        var package = harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1());

        var check = harness.Installer().CheckInstall(harness.Request(package), TestContext.Current.CancellationToken);
        var result = harness.Install(package);

        Assert.True(check.Succeeded, check.Message);
        Assert.Equal(0, check.PreloaderPatcherFiles);
        Assert.Equal(0, check.UnmanagedPatcherEntries);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(0, result.PreloaderPatcherFiles);
    }

    [Fact]
    public void ACheckThatFindsAConflictStillNamesThePatcherFiles()
    {
        using var harness = new InstallerHarness();
        Directory.CreateDirectory(Path.Combine(harness.GameRoot, "BepInEx", "patchers", "Elsewhere"));
        File.WriteAllText(Path.Combine(harness.GameRoot, "BepInEx", "patchers", "Elsewhere", "Sample.Preloader.dll"), "other copy");
        var package = PatcherPackagePhase2Tests.Package(harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());

        var check = harness.Installer().CheckInstall(harness.Request(package), TestContext.Current.CancellationToken);

        Assert.Equal(InstallationOutcome.Conflict, check.Outcome);
        var conflict = Assert.Single(check.Conflicts);
        Assert.Equal(InstallationConflictKind.DuplicatePatcherElsewhere, conflict.Kind);
        Assert.Equal(InstallationPathBase.BepInEx, conflict.Base);
        Assert.Equal(1, check.PreloaderPatcherFiles);
    }

    [Fact]
    public void TheInstalledModListSaysWhichModHasAPreloaderPatcher()
    {
        using var harness = new InstallerHarness();
        Assert.True(harness.Install(PatcherPackagePhase2Tests.Package(harness, "1.0.0", [], "alpha", "Alpha.Preloader.dll")).Succeeded);
        Assert.True(harness.Install(harness.Package("1.0.0", BepInExInstallerLifecycleTests.Version1())).Succeeded);
        var source = new SqliteInstalledModsSource(
            () => harness.Store,
            new FixedGames(new GameInstallation(InstallerHarness.GameId, harness.GameRoot, GameInstallationOrigin.Steam, isAvailable: true)),
            new WindowsInstallationFileSystem(),
            NullLogger<SqliteInstalledModsSource>.Instance);

        var snapshot = source.GetSnapshot();

        Assert.True(snapshot.IsAvailable);
        Assert.Equal(
            [("alpha", true), (InstallerHarness.ModId, false)],
            snapshot.Mods.OrderBy(mod => mod.ModId, StringComparer.Ordinal).Select(mod => (mod.ModId, mod.HasPreloaderPatcher)));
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
