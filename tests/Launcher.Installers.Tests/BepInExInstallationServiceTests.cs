using Launcher.Catalog;
using Launcher.Core;
using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Launcher.Infrastructure.Installations;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Installers.Tests;

public sealed class BepInExInstallationServiceTests : IDisposable
{
    private static readonly Guid DownloadId = Guid.Parse("cd073c7c-3776-4d2a-8d75-f96a7fd7e832");

    private readonly InstallerHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    [Theory]
    [InlineData(CatalogTrust.Unsigned)]
    [InlineData(CatalogTrust.DevelopmentFixture)]
    public async Task InstallRejectsAnyCatalogThatIsNotSigned(CatalogTrust trust)
    {
        var package = CreatePackage();
        var service = CreateService(package, trust);

        var result = await service.InstallAsync(InstallCommand(package), CancellationToken.None);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.False(File.Exists(_harness.PluginPath("SampleMod/Sample.dll")));
        Assert.Empty(_harness.Store.LoadTarget(_harness.TargetId).Mods);
    }

    [Fact]
    public async Task SignedCatalogAndCompletedDownloadInstallTheDeclaredFile()
    {
        var package = CreatePackage();
        var service = CreateService(package, CatalogTrust.Signed);

        var result = await service.InstallAsync(InstallCommand(package), CancellationToken.None);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.Equal(
            BepInExInstallerLifecycleTests.SampleV1,
            File.ReadAllBytes(_harness.PluginPath("SampleMod/Sample.dll")));
        Assert.Equal(package.Sha256, Assert.Single(_harness.Store.LoadTarget(_harness.TargetId).Mods).PackageSha256);
    }

    [Fact]
    public async Task InstallRejectsAQueueEntryThatDoesNotMatchTheSignedRelease()
    {
        var package = CreatePackage();
        var service = CreateService(package, CatalogTrust.Signed, queueRequestMismatch: true);

        var result = await service.InstallAsync(InstallCommand(package), CancellationToken.None);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.False(File.Exists(_harness.PluginPath("SampleMod/Sample.dll")));
    }

    [Fact]
    public async Task ManifestRequiredGameIsCheckedByTheLauncherDetector()
    {
        var package = CreatePackage(requiredGames: ["cloverpit"]);
        var service = CreateService(
            package,
            CatalogTrust.Signed,
            detector: new FixedRequiredGameDetector(RequiredGameState.Missing));

        var result = await service.InstallAsync(InstallCommand(package), CancellationToken.None);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.False(File.Exists(_harness.PluginPath("SampleMod/Sample.dll")));
        Assert.Empty(_harness.Store.LoadTarget(_harness.TargetId).Mods);
    }

    [Fact]
    public async Task CatalogRequiredGameIsCheckedByTheLauncherDetector()
    {
        var package = CreatePackage();
        var service = CreateService(
            package,
            CatalogTrust.Signed,
            catalogRequiredGames: ["cloverpit"],
            detector: new FixedRequiredGameDetector(RequiredGameState.Missing));

        var result = await service.InstallAsync(InstallCommand(package), CancellationToken.None);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.False(File.Exists(_harness.PluginPath("SampleMod/Sample.dll")));
    }

    [Fact]
    public async Task ASingleInstallationIsRefusedWhileTheInstalledRecordsCannotBeRead()
    {
        // Security review 2026-12-07 (I2, diff L2): like the batch path, a single installation is decided
        // only by readable ownership records. The service takes the SQLite records source by type, so
        // --dev-installed-state preview data cannot reach it; the reachable half of the gate is this one.
        var package = CreatePackage();
        var service = CreateService(
            package,
            CatalogTrust.Signed,
            installedRecordsStore: () => throw new InstallationStoreMissingException());
        var before = InstallerHarness.Snapshot(_harness.GameRoot);

        var check = await service.CheckInstallAsync(InstallCommand(package), CancellationToken.None);
        var result = await service.InstallAsync(InstallCommand(package), CancellationToken.None);

        Assert.Equal(InstallationOutcome.Rejected, check.Outcome);
        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Contains("Installation records are unavailable", result.Message, StringComparison.Ordinal);
        Assert.Equal(before, InstallerHarness.Snapshot(_harness.GameRoot));
        Assert.Empty(_harness.Store.LoadTarget(_harness.TargetId).Mods);
    }

    [Fact]
    public async Task TheCheckReportsTheInstalledReleaseAndAnUpdateIsBoundToIt()
    {
        var v1 = CreatePackage();
        var first = CreateService(v1, CatalogTrust.Signed);
        var absent = await first.CheckInstallAsync(InstallCommand(v1), CancellationToken.None);
        Assert.True(absent.Succeeded, absent.Message);
        Assert.Null(absent.CheckedInstalled);
        Assert.True((await first.InstallAsync(InstallCommand(v1) with { RequireNotInstalled = true }, CancellationToken.None)).Succeeded);

        var v2 = _harness.Package("1.1.0", BepInExInstallerLifecycleTests.Version2());
        var service = CreateService(v2, CatalogTrust.Signed);
        var check = await service.CheckInstallAsync(InstallCommand(v2), CancellationToken.None);
        Assert.True(check.Succeeded, check.Message);
        Assert.Equal(new InstalledMod(v1.ModId, v1.Version, v1.Sha256), check.CheckedInstalled);

        // Another window changed the mod after the confirmation: the update is refused and changes nothing.
        var before = InstallerHarness.Snapshot(_harness.GameRoot);
        var stale = await service.InstallAsync(
            InstallCommand(v2) with { ExpectedInstalled = new ExpectedInstalledRelease(v1.Version, new string('0', 64)) },
            CancellationToken.None);
        Assert.Equal(InstallationOutcome.PlanChanged, stale.Outcome);
        Assert.Equal(before, InstallerHarness.Snapshot(_harness.GameRoot));
        Assert.Equal(v1.Sha256, Assert.Single(_harness.Store.LoadTarget(_harness.TargetId).Mods).PackageSha256);

        var confirmed = await service.InstallAsync(
            InstallCommand(v2) with { ExpectedInstalled = ExpectedInstalledRelease.Of(check.CheckedInstalled!) },
            CancellationToken.None);
        Assert.True(confirmed.Succeeded, confirmed.Message);
        Assert.Equal(v2.Sha256, Assert.Single(_harness.Store.LoadTarget(_harness.TargetId).Mods).PackageSha256);
    }

    [Fact]
    public async Task AnInstallationConfirmedWhileTheModWasAbsentIsRefusedOnceItIsInstalled()
    {
        var package = CreatePackage();
        var service = CreateService(package, CatalogTrust.Signed);
        Assert.True((await service.InstallAsync(InstallCommand(package), CancellationToken.None)).Succeeded);

        var again = await service.InstallAsync(InstallCommand(package) with { RequireNotInstalled = true }, CancellationToken.None);

        Assert.Equal(InstallationOutcome.Rejected, again.Outcome);
        Assert.Single(_harness.Store.LoadTarget(_harness.TargetId).Mods);
    }

    [Theory]
    [InlineData("2.0.0", false)]
    [InlineData("1.0.0", true)]
    public async Task AnUninstallIsBoundToTheReleaseThatWasChosen(string expectedVersion, bool removes)
    {
        var package = CreatePackage();
        var service = CreateService(package, CatalogTrust.Signed);
        Assert.True((await service.InstallAsync(InstallCommand(package), CancellationToken.None)).Succeeded);
        var before = InstallerHarness.Snapshot(_harness.GameRoot);

        var result = await service.UninstallAsync(
            new ModUninstallCommand(InstallerHarness.GameId, _harness.GameRoot, package.ModId)
            {
                ExpectedInstalled = new ExpectedInstalledRelease(expectedVersion)
            },
            CancellationToken.None);

        if (removes)
        {
            Assert.True(result.Succeeded, result.Message);
            Assert.Empty(_harness.Store.LoadTarget(_harness.TargetId).Mods);
        }
        else
        {
            Assert.Equal(InstallationOutcome.PlanChanged, result.Outcome);
            Assert.Equal(before, InstallerHarness.Snapshot(_harness.GameRoot));
            Assert.Single(_harness.Store.LoadTarget(_harness.TargetId).Mods);
        }
    }

    [Fact]
    public async Task SafeOwnedUninstallDoesNotRequireACurrentSignedCatalog()
    {
        var package = CreatePackage();
        var trustedService = CreateService(package, CatalogTrust.Signed);
        Assert.Equal(
            InstallationOutcome.Succeeded,
            (await trustedService.InstallAsync(InstallCommand(package), CancellationToken.None)).Outcome);

        var offlineService = CreateService(package, CatalogTrust.Unsigned);
        var result = await offlineService.UninstallAsync(
            new ModUninstallCommand(InstallerHarness.GameId, _harness.GameRoot, package.ModId),
            CancellationToken.None);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.False(File.Exists(_harness.PluginPath("SampleMod/Sample.dll")));
        Assert.Empty(_harness.Store.LoadTarget(_harness.TargetId).Mods);
    }

    // Batch transactions and "Recover now" through the service (ADR 0013, phase 2) .........

    [Fact]
    public async Task ABatchThatOnlyRemovesNeedsNoSignedCatalog()
    {
        var package = CreatePackage();
        Assert.True((await CreateService(package, CatalogTrust.Signed).InstallAsync(InstallCommand(package), CancellationToken.None)).Succeeded);

        var offline = CreateService(package, CatalogTrust.Unsigned);
        var result = await offline.ApplyBatchAsync(
            new ModBatchCommand(InstallerHarness.GameId, _harness.GameRoot, [ModBatchCommandEntry.Remove(package.ModId, package.Version, package.Sha256)]),
            CancellationToken.None);

        Assert.Equal(InstallationOutcome.Succeeded, result.Outcome);
        Assert.False(File.Exists(_harness.PluginPath("SampleMod/Sample.dll")));
        Assert.Empty(_harness.Store.LoadTarget(_harness.TargetId).Mods);
    }

    [Theory]
    [InlineData("no-entries")]
    [InlineData("unsigned")]
    [InlineData("fixture")]
    [InlineData("download-mismatch")]
    [InlineData("not-listed")]
    public async Task AnInstallingBatchNeedsTheSignedCatalogAndTheMatchingDownloadAndChangesNothingOtherwise(string scenario)
    {
        var package = CreatePackage();
        var service = CreateService(
            package,
            scenario switch
            {
                "unsigned" => CatalogTrust.Unsigned,
                "fixture" => CatalogTrust.DevelopmentFixture,
                _ => CatalogTrust.Signed
            },
            queueRequestMismatch: scenario == "download-mismatch");
        var before = _harness.SnapshotGame();
        IReadOnlyList<ModBatchCommandEntry> entries = scenario switch
        {
            "no-entries" => [],
            "not-listed" => [ModBatchCommandEntry.Install(package.ModId, "9.9.9", DownloadId)],
            _ => [ModBatchCommandEntry.Install(package.ModId, package.Version, DownloadId)]
        };
        var command = new ModBatchCommand(InstallerHarness.GameId, _harness.GameRoot, entries);

        var check = await service.CheckBatchAsync(command, CancellationToken.None);
        var apply = await service.ApplyBatchAsync(command, CancellationToken.None);

        Assert.Equal(InstallationOutcome.Rejected, check.Outcome);
        Assert.Equal(InstallationOutcome.Rejected, apply.Outcome);
        Assert.Equal(before, _harness.SnapshotGame());
        Assert.Empty(_harness.Store.LoadTarget(_harness.TargetId).Mods);
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
    }

    [Fact]
    public async Task ARepairEntryIsCheckedWithoutChangesAndThenRepairsTheConfirmedReleaseOnly()
    {
        var package = CreatePackage();
        var service = CreateService(package, CatalogTrust.Signed);
        Assert.True((await service.InstallAsync(InstallCommand(package), CancellationToken.None)).Succeeded);
        File.Delete(_harness.PluginPath("SampleMod/Sample.dll"));
        var damaged = _harness.SnapshotGame();

        // A repair of other bytes than the catalog lists for the version is refused by the service.
        var otherBytes = new ModBatchCommand(
            InstallerHarness.GameId,
            _harness.GameRoot,
            [ModBatchCommandEntry.ForRepair(package.ModId, package.Version, new string('2', 64), DownloadId)]);
        Assert.Equal(InstallationOutcome.Rejected, (await service.CheckBatchAsync(otherBytes, CancellationToken.None)).Outcome);
        Assert.Equal(InstallationOutcome.Rejected, (await service.ApplyBatchAsync(otherBytes, CancellationToken.None)).Outcome);
        Assert.Equal(damaged, _harness.SnapshotGame());

        var repair = new ModBatchCommand(
            InstallerHarness.GameId,
            _harness.GameRoot,
            [ModBatchCommandEntry.ForRepair(package.ModId, package.Version, package.Sha256, DownloadId)]);
        var check = await service.CheckBatchAsync(repair, CancellationToken.None);
        Assert.Equal(InstallationOutcome.Succeeded, check.Outcome);
        Assert.Equal(damaged, _harness.SnapshotGame());
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));

        var applied = await service.ApplyBatchAsync(repair, CancellationToken.None);

        Assert.Equal(InstallationOutcome.Succeeded, applied.Outcome);
        Assert.Equal(BepInExInstallerLifecycleTests.SampleV1, File.ReadAllBytes(_harness.PluginPath("SampleMod/Sample.dll")));
        Assert.Equal(
            [new InstalledMod(package.ModId, package.Version, package.Sha256)],
            _harness.Store.LoadTarget(_harness.TargetId).Mods);
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
    }

    [Fact]
    public async Task TheRecoveryStateIsReadWithoutRecoveringAndRecoverNowFinishesOnlyTheRegisteredFolder()
    {
        var package = CreatePackage();
        var service = CreateService(package, CatalogTrust.Signed);
        Assert.True((await service.InstallAsync(InstallCommand(package), CancellationToken.None)).Succeeded);
        var game = _harness.SnapshotGame();

        Assert.Equal(
            InstallationRecoveryState.NothingRecorded,
            await service.CheckRecoveryAsync(InstallerHarness.GameId, _harness.GameRoot, CancellationToken.None));

        // An operation that ended before it changed anything is recorded as unfinished.
        _harness.Store.CreateTransaction(
            _harness.TargetId, package.ModId, InstallationTransactionKind.Uninstall, package.Version, null, []);
        var unfinished = _harness.Store.LoadUnfinishedTransactions(_harness.TargetId);

        Assert.Equal(
            InstallationRecoveryState.InterruptedChangeRecorded,
            await service.CheckRecoveryAsync(InstallerHarness.GameId, _harness.GameRoot, CancellationToken.None));
        // Reading recovers nothing.
        Assert.Equivalent(unfinished, _harness.Store.LoadUnfinishedTransactions(_harness.TargetId), strict: true);

        InstallationRecoveryState busy;
        using (_harness.Store.AcquireTargetLock(_harness.TargetId))
        {
            busy = await service.CheckRecoveryAsync(InstallerHarness.GameId, _harness.GameRoot, CancellationToken.None);
        }

        Assert.Equal(InstallationRecoveryState.Busy, busy);

        // A folder that is not the registered one is neither read nor recovered.
        var elsewhere = Directory.CreateDirectory(Path.Combine(_harness.Root, "elsewhere")).FullName;
        Assert.Equal(
            InstallationRecoveryState.Unavailable,
            await service.CheckRecoveryAsync(InstallerHarness.GameId, elsewhere, CancellationToken.None));
        Assert.Equal(
            InstallationOutcome.Rejected,
            (await service.RecoverAsync(InstallerHarness.GameId, elsewhere, CancellationToken.None)).Outcome);
        Assert.Equal(
            InstallationRecoveryState.Unavailable,
            await service.CheckRecoveryAsync("skul", _harness.GameRoot, CancellationToken.None));
        Assert.Single(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));

        var recovered = await service.RecoverAsync(InstallerHarness.GameId, _harness.GameRoot, CancellationToken.None);

        Assert.Equal(InstallationOutcome.Succeeded, recovered.Outcome);
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
        Assert.Equal(
            InstallationRecoveryState.NothingRecorded,
            await service.CheckRecoveryAsync(InstallerHarness.GameId, _harness.GameRoot, CancellationToken.None));
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equal(package.Version, Assert.Single(_harness.Store.LoadTarget(_harness.TargetId).Mods).Version);
    }

    // q78, info item a: the installation is bound to what the confirmation described.
    private const string NotConfirmedPackage =
        "The package is not the one that was checked and confirmed, so nothing was changed. Check the installation again.";

    private const string UnconfirmedPatcher =
        "This package includes a preloader patcher that was not confirmed, so nothing was changed. Check the installation again.";

    [Fact]
    public async Task TheCheckNamesThePackageItReadAndTheConfirmedInstallationOfAPatcherPackageSucceeds()
    {
        var package = PatcherPackagePhase2Tests.Package(_harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());
        var service = CreateService(package, CatalogTrust.Signed);

        var check = await service.CheckInstallAsync(InstallCommand(package) with { AcknowledgedPackageSha256 = null }, CancellationToken.None);
        Assert.True(check.Succeeded, check.Message);
        Assert.Equal(package.Sha256, check.CheckedPackageSha256);
        Assert.Equal(1, check.PreloaderPatcherFiles);

        var result = await service.InstallAsync(
            InstallCommand(package) with
            {
                AcknowledgedPackageSha256 = check.CheckedPackageSha256,
                AcknowledgedPreloaderPatchers = check.PreloaderPatcherFiles > 0
            },
            CancellationToken.None);

        Assert.True(result.Succeeded, result.Message);
        Assert.True(File.Exists(Path.Combine(_harness.GameRoot, "BepInEx", "patchers", package.ModId, "Sample.Preloader.dll")));
        Assert.Equal(package.Sha256, Assert.Single(_harness.Store.LoadTarget(_harness.TargetId).Mods).PackageSha256);
    }

    [Fact]
    public async Task ACheckThatDidNotPassNamesNoPackage()
    {
        var package = CreatePackage();
        Directory.CreateDirectory(Path.GetDirectoryName(_harness.PluginPath("SampleMod/Sample.dll"))!);
        File.WriteAllText(_harness.PluginPath("SampleMod/Sample.dll"), "not Cryostation's");

        var check = await CreateService(package, CatalogTrust.Signed).CheckInstallAsync(InstallCommand(package), CancellationToken.None);

        Assert.Equal(InstallationOutcome.Conflict, check.Outcome);
        Assert.Null(check.CheckedPackageSha256);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("other")]
    [InlineData("uppercase")]
    public async Task AnInstallationNotBoundToThisPackageIsRefusedAndChangesNothing(string acknowledgement)
    {
        var package = CreatePackage();
        var service = CreateService(package, CatalogTrust.Signed);
        var game = _harness.SnapshotGame();
        var acknowledged = acknowledgement switch
        {
            "missing" => null,
            "other" => new string('a', 64),
            _ => package.Sha256.ToUpperInvariant()
        };

        var result = await service.InstallAsync(InstallCommand(package) with { AcknowledgedPackageSha256 = acknowledged }, CancellationToken.None);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(NotConfirmedPackage, result.Message);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Empty(_harness.Store.LoadTarget(_harness.TargetId).Mods);
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
    }

    [Fact]
    public async Task APatcherPackageWhosePatcherWasNotAcknowledgedIsRefusedAndChangesNothing()
    {
        var package = PatcherPackagePhase2Tests.Package(_harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());
        var service = CreateService(package, CatalogTrust.Signed);
        var game = _harness.SnapshotGame();

        var result = await service.InstallAsync(InstallCommand(package, acknowledgePatchers: false), CancellationToken.None);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(UnconfirmedPatcher, result.Message);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Empty(_harness.Store.LoadTarget(_harness.TargetId).Mods);
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
    }

    /// <summary>
    /// q78, info item b: between Check and Confirm the signed catalog lists other bytes for the same
    /// release (and the download follows them). The confirmation still carries the hash of what
    /// was checked, so the installation is refused; nothing is written.
    /// </summary>
    [Fact]
    public async Task APackageThatChangedBetweenCheckAndConfirmIsRefused()
    {
        var checkedPackage = CreatePackage();
        var check = await CreateService(checkedPackage, CatalogTrust.Signed).CheckInstallAsync(InstallCommand(checkedPackage), CancellationToken.None);
        Assert.True(check.Succeeded, check.Message);
        Assert.Equal(0, check.PreloaderPatcherFiles);

        // The same version, now with a preloader patcher: what the confirmation said is no longer true.
        var changed = PatcherPackagePhase2Tests.Package(_harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());
        Assert.NotEqual(checkedPackage.Sha256, changed.Sha256);
        var game = _harness.SnapshotGame();

        var result = await CreateService(changed, CatalogTrust.Signed).InstallAsync(
            InstallCommand(changed) with
            {
                AcknowledgedPackageSha256 = check.CheckedPackageSha256,
                AcknowledgedPreloaderPatchers = check.PreloaderPatcherFiles > 0
            },
            CancellationToken.None);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(NotConfirmedPackage, result.Message);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Empty(_harness.Store.LoadTarget(_harness.TargetId).Mods);
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
    }

    [Fact]
    public async Task ADownloadWhoseBytesChangedOnDiskIsRefusedBeforeItsManifestIsTrusted()
    {
        var package = CreatePackage();
        var service = CreateService(package, CatalogTrust.Signed);
        var other = PatcherPackagePhase2Tests.Package(_harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());
        File.Copy(other.Path, package.Path, overwrite: true);
        var game = _harness.SnapshotGame();

        var check = await service.CheckInstallAsync(InstallCommand(package), CancellationToken.None);
        var result = await service.InstallAsync(InstallCommand(package, acknowledgePatchers: true), CancellationToken.None);

        Assert.Equal(InstallationOutcome.Rejected, check.Outcome);
        Assert.Equal(NotTheSignedRelease, check.Message);
        Assert.Null(check.CheckedPackageSha256);
        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(NotTheSignedRelease, result.Message);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Empty(_harness.Store.LoadTarget(_harness.TargetId).Mods);
    }

    /// <summary>
    /// q78, info item c, backend half: v1 has no preloader patcher, v2 adds one. The check of the
    /// update reports it (the App shows the notice from this count), and the update is applied
    /// only with the patcher acknowledged.
    /// </summary>
    [Fact]
    public async Task AnUpdateThatAddsAPreloaderPatcherIsReportedAndNeedsItsAcknowledgement()
    {
        var v1 = CreatePackage();
        Assert.True((await CreateService(v1, CatalogTrust.Signed).InstallAsync(InstallCommand(v1), CancellationToken.None)).Succeeded);
        var v2 = PatcherPackagePhase2Tests.Package(_harness, "1.1.0", BepInExInstallerLifecycleTests.Version2());
        var service = CreateService(v2, CatalogTrust.Signed);

        var check = await service.CheckInstallAsync(InstallCommand(v2), CancellationToken.None);
        var unacknowledged = await service.InstallAsync(InstallCommand(v2, acknowledgePatchers: false), CancellationToken.None);
        var acknowledged = await service.InstallAsync(InstallCommand(v2, acknowledgePatchers: true), CancellationToken.None);

        Assert.True(check.Succeeded, check.Message);
        Assert.Equal(1, check.PreloaderPatcherFiles);
        Assert.Equal(v2.Sha256, check.CheckedPackageSha256);
        Assert.Equal(UnconfirmedPatcher, unacknowledged.Message);
        Assert.True(acknowledged.Succeeded, acknowledged.Message);
        Assert.Equal(InstallationTransactionKind.Update, acknowledged.Kind);
        Assert.Equal(v2.Sha256, Assert.Single(_harness.Store.LoadTarget(_harness.TargetId).Mods).PackageSha256);
    }

    private const string NotTheSignedRelease =
        "The downloaded package does not match the signed release; no game files were changed.";

    // q84: a batch's Install and Change entries are bound to what the confirmation described, as
    // a single installation is.
    [Theory]
    [InlineData("install")]
    [InlineData("change")]
    public async Task TheBatchCheckNamesEachPackageAndTheAcknowledgedBatchInstallsThePatcher(string role)
    {
        var (service, package, entry) = await BatchScenarioAsync(role);

        var check = await service.CheckBatchAsync(Batch(entry(null, false)), CancellationToken.None);
        Assert.True(check.Succeeded, check.Message);
        Assert.Equal([new InstallationCheckedPackage(package.ModId, package.Sha256, 1)], check.CheckedPackages);
        Assert.Equal(1, check.PreloaderPatcherFiles);

        var checkedPackage = Assert.Single(check.CheckedPackages);
        var applied = await service.ApplyBatchAsync(
            Batch(entry(checkedPackage.PackageSha256, checkedPackage.PreloaderPatcherFiles > 0)),
            CancellationToken.None);

        Assert.True(applied.Succeeded, applied.Message);
        Assert.True(File.Exists(Path.Combine(_harness.GameRoot, "BepInEx", "patchers", package.ModId, "Sample.Preloader.dll")));
        Assert.Equal(package.Sha256, Assert.Single(_harness.Store.LoadTarget(_harness.TargetId).Mods).PackageSha256);
    }

    [Fact]
    public async Task ABatchCheckThatDidNotPassNamesNoPackage()
    {
        var package = CreatePackage();
        Directory.CreateDirectory(Path.GetDirectoryName(_harness.PluginPath("SampleMod/Sample.dll"))!);
        File.WriteAllText(_harness.PluginPath("SampleMod/Sample.dll"), "not Cryostation's");

        var check = await CreateService(package, CatalogTrust.Signed).CheckBatchAsync(
            Batch(ModBatchCommandEntry.Install(package.ModId, package.Version, DownloadId)),
            CancellationToken.None);

        Assert.Equal(InstallationOutcome.Conflict, check.Outcome);
        Assert.Empty(check.CheckedPackages);
    }

    [Theory]
    [InlineData("install", "missing")]
    [InlineData("install", "other")]
    [InlineData("install", "uppercase")]
    [InlineData("change", "missing")]
    [InlineData("change", "other")]
    [InlineData("change", "uppercase")]
    public async Task ABatchEntryNotBoundToThisPackageIsRefusedAndChangesNothing(string role, string acknowledgement)
    {
        var (service, package, entry) = await BatchScenarioAsync(role);
        var acknowledged = acknowledgement switch
        {
            "missing" => null,
            "other" => new string('a', 64),
            _ => package.Sha256.ToUpperInvariant()
        };
        var game = _harness.SnapshotGame();
        var records = _harness.Store.LoadTarget(_harness.TargetId).Mods;

        // The patcher is acknowledged: only the hash is wrong.
        var result = await service.ApplyBatchAsync(Batch(entry(acknowledged, true)), CancellationToken.None);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(NotConfirmedPackage, result.Message);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equal(records, _harness.Store.LoadTarget(_harness.TargetId).Mods);
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
    }

    [Theory]
    [InlineData("install")]
    [InlineData("change")]
    public async Task ABatchEntryWhosePatcherWasNotAcknowledgedIsRefusedAndChangesNothing(string role)
    {
        var (service, package, entry) = await BatchScenarioAsync(role);
        var game = _harness.SnapshotGame();
        var records = _harness.Store.LoadTarget(_harness.TargetId).Mods;

        var result = await service.ApplyBatchAsync(Batch(entry(package.Sha256, false)), CancellationToken.None);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(UnconfirmedPatcher, result.Message);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equal(records, _harness.Store.LoadTarget(_harness.TargetId).Mods);
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
    }

    /// <summary>
    /// q84: between the batch check and the confirmation the signed catalog lists other bytes (with
    /// a preloader patcher) for the same release, and the download follows. The entry still carries
    /// the hash that was checked, so the batch is refused; nothing is written.
    /// </summary>
    [Fact]
    public async Task ABatchWhosePackageChangedBetweenCheckAndConfirmIsRefused()
    {
        var checkedPackage = CreatePackage();
        var check = await CreateService(checkedPackage, CatalogTrust.Signed).CheckBatchAsync(
            Batch(ModBatchCommandEntry.Install(checkedPackage.ModId, checkedPackage.Version, DownloadId)),
            CancellationToken.None);
        Assert.True(check.Succeeded, check.Message);
        var read = Assert.Single(check.CheckedPackages);
        Assert.Equal(0, read.PreloaderPatcherFiles);

        var changed = PatcherPackagePhase2Tests.Package(_harness, "1.0.0", BepInExInstallerLifecycleTests.Version1());
        Assert.NotEqual(checkedPackage.Sha256, changed.Sha256);
        var game = _harness.SnapshotGame();

        var result = await CreateService(changed, CatalogTrust.Signed).ApplyBatchAsync(
            Batch(ModBatchCommandEntry.Install(changed.ModId, changed.Version, DownloadId, read.PackageSha256, read.PreloaderPatcherFiles > 0)),
            CancellationToken.None);

        Assert.Equal(InstallationOutcome.Rejected, result.Outcome);
        Assert.Equal(NotConfirmedPackage, result.Message);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Empty(_harness.Store.LoadTarget(_harness.TargetId).Mods);
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
    }

    /// <summary>
    /// q84, L-a: the completed download's bytes on disk are replaced after the check (here: by a
    /// package with a preloader patcher). The batch hashes first and reads the manifest through the
    /// same handle, so both check and apply refuse before the manifest is trusted.
    /// </summary>
    [Theory]
    [InlineData("install")]
    [InlineData("change")]
    public async Task ABatchWhoseDownloadBytesChangedOnDiskIsRefusedBeforeItsManifestIsTrusted(string role)
    {
        var (service, package, entry) = await BatchScenarioAsync(role, patcher: false);
        var check = await service.CheckBatchAsync(Batch(entry(null, false)), CancellationToken.None);
        Assert.True(check.Succeeded, check.Message);
        var read = Assert.Single(check.CheckedPackages);
        Assert.Equal(package.Sha256, read.PackageSha256);

        var other = PatcherPackagePhase2Tests.Package(_harness, "2.0.0", BepInExInstallerLifecycleTests.Version2());
        File.Copy(other.Path, package.Path, overwrite: true);
        var game = _harness.SnapshotGame();
        var records = _harness.Store.LoadTarget(_harness.TargetId).Mods;

        var again = await service.CheckBatchAsync(Batch(entry(null, false)), CancellationToken.None);
        var applied = await service.ApplyBatchAsync(Batch(entry(read.PackageSha256, true)), CancellationToken.None);

        Assert.Equal(InstallationOutcome.Rejected, again.Outcome);
        Assert.Equal(NotTheSignedRelease, again.Message);
        Assert.Empty(again.CheckedPackages);
        Assert.Equal(InstallationOutcome.Rejected, applied.Outcome);
        Assert.Equal(NotTheSignedRelease, applied.Message);
        Assert.Equal(game, _harness.SnapshotGame());
        Assert.Equal(records, _harness.Store.LoadTarget(_harness.TargetId).Mods);
        Assert.Empty(_harness.Store.LoadUnfinishedTransactions(_harness.TargetId));
    }

    /// <summary>
    /// A service for one batch entry of <paramref name="role"/>: "install" adds the package, "change"
    /// first installs a plugins-only 1.0.0 and then changes it to the package (1.1.0). The package
    /// has one preloader patcher file unless <paramref name="patcher"/> is false. The entry factory
    /// takes the acknowledged hash and whether the patcher is acknowledged.
    /// </summary>
    private async Task<(BepInExInstallationService Service, TestPackage Package, Func<string?, bool, ModBatchCommandEntry> Entry)> BatchScenarioAsync(
        string role,
        bool patcher = true)
    {
        if (role == "install")
        {
            var added = patcher
                ? PatcherPackagePhase2Tests.Package(_harness, "1.0.0", BepInExInstallerLifecycleTests.Version1())
                : CreatePackage();
            return (CreateService(added, CatalogTrust.Signed), added,
                (hash, patchers) => ModBatchCommandEntry.Install(added.ModId, added.Version, DownloadId, hash, patchers));
        }

        var v1 = CreatePackage();
        Assert.True((await CreateService(v1, CatalogTrust.Signed).InstallAsync(InstallCommand(v1), CancellationToken.None)).Succeeded);
        var v2 = patcher
            ? PatcherPackagePhase2Tests.Package(_harness, "1.1.0", BepInExInstallerLifecycleTests.Version2())
            : _harness.Package("1.1.0", BepInExInstallerLifecycleTests.Version2());
        return (CreateService(v2, CatalogTrust.Signed), v2,
            (hash, patchers) => ModBatchCommandEntry.Change(v2.ModId, v1.Version, v1.Sha256, v2.Version, DownloadId, hash, patchers));
    }

    private ModBatchCommand Batch(ModBatchCommandEntry entry) =>
        new(InstallerHarness.GameId, _harness.GameRoot, [entry]);

    private BepInExInstallationService CreateService(
        TestPackage package,
        CatalogTrust trust,
        string[]? catalogRequiredGames = null,
        IRequiredGameDetector? detector = null,
        bool queueRequestMismatch = false,
        Func<IInstallationStore>? installedRecordsStore = null)
    {
        var now = DateTimeOffset.UtcNow;
        var release = new ModRelease(
            SemanticVersion.Parse(package.Version),
            now,
            new Uri("https://catalog.example.test/packages/sample.umod"),
            package.Sha256,
            package.Size,
            string.Empty,
            [new GameCompatibility(InstallerHarness.GameId, CompatibilityStatus.Verified, VersionConstraint.Any)],
            [],
            catalogRequiredGames);
        var mod = new CatalogMod(
            package.ModId,
            "Sample Mod",
            "A harmless test package.",
            "Test Publisher",
            [InstallerHarness.GameId],
            release.Version,
            [release]);
        var catalog = new CatalogSnapshot(1, 1, now, [], [mod]);
        var request = PackageDownloadRequest.FromRelease(mod.Id, release);
        var queuedRequest = queueRequestMismatch
            ? request with { PackageSha256 = new string('0', 64) }
            : request;
        var download = new DownloadSnapshot(
            DownloadId,
            queuedRequest,
            mod.DisplayName,
            DownloadState.Completed,
            package.Size,
            package.Size,
            DownloadFailureKind.None,
            FromCache: true,
            package.Path);
        var gameInstallationService = new FixedGameInstallationService(
            new GameInstallation(
                InstallerHarness.GameId,
                _harness.GameRoot,
                GameInstallationOrigin.Steam,
                isAvailable: true));
        var requiredGameDetector = detector ?? new FixedRequiredGameDetector(RequiredGameState.Present);
        var fileSystem = new WindowsInstallationFileSystem();
        var installedMods = new SqliteInstalledModsSource(
            installedRecordsStore ?? (() => _harness.Store),
            gameInstallationService,
            fileSystem,
            NullLogger<SqliteInstalledModsSource>.Instance);

        return new BepInExInstallationService(
            () => _harness.Store,
            fileSystem,
            new FixedWorkspaceProvider(_harness.Workspace),
            gameInstallationService,
            requiredGameDetector,
            new FixedCatalogService(catalog, trust),
            new FixedDownloadQueue(download),
            new UmodPackageInspector(),
            new ModEligibilityEvaluator(requiredGameDetector),
            installedMods,
            NullLogger<BepInExInstallationService>.Instance);
    }

    private TestPackage CreatePackage(string[]? requiredGames = null) =>
        _harness.Package(
            "1.0.0",
            BepInExInstallerLifecycleTests.Version1(),
            editManifest: requiredGames is null
                ? null
                : manifest => manifest["requiredGameIds"] = new System.Text.Json.Nodes.JsonArray(
                    requiredGames.Select(game => (System.Text.Json.Nodes.JsonNode?)System.Text.Json.Nodes.JsonValue.Create(game)).ToArray()));

    /// <summary>The command a confirmation sends: bound to the package's hash; patchers acknowledged only when asked.</summary>
    private ModInstallCommand InstallCommand(TestPackage package, bool acknowledgePatchers = false) =>
        new(InstallerHarness.GameId, _harness.GameRoot, package.ModId, package.Version, DownloadId)
        {
            AcknowledgedPackageSha256 = package.Sha256,
            AcknowledgedPreloaderPatchers = acknowledgePatchers
        };

    private sealed class FixedCatalogService(CatalogSnapshot catalog, CatalogTrust trust) : Launcher.Core.Catalog.ICatalogService
    {
        public CatalogSourceInfo Source { get; } = new(
            trust == CatalogTrust.DevelopmentFixture ? CatalogSourceKind.DevelopmentFixture : CatalogSourceKind.Remote,
            "catalog.example.test");

        public Task<CatalogLoadResult> LoadAsync(bool refresh, CancellationToken cancellationToken) =>
            Task.FromResult(CatalogLoadResult.Loaded(catalog, DateTimeOffset.UtcNow, trust));
    }

    private sealed class FixedDownloadQueue(DownloadSnapshot item) : IDownloadQueue
    {
        public event EventHandler<DownloadQueueChangedEventArgs>? Changed
        {
            add { }
            remove { }
        }

        public IReadOnlyList<DownloadSnapshot> GetItems() => [item];

        public DownloadSnapshot Enqueue(PackageDownloadRequest request, string displayName) => throw new NotSupportedException();
        public bool Cancel(Guid id) => false;
        public bool Retry(Guid id) => false;
        public bool Remove(Guid id) => false;
    }

    private sealed class FixedWorkspaceProvider(string workspace) : IInstallationWorkspaceProvider
    {
        public VerifiedWorkspace GetWorkspaceDirectory(string gameRootPath) => TestWorkspace.Verify(workspace);
    }

    private sealed class FixedGameInstallationService(GameInstallation installation) : IGameInstallationService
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

    private sealed class FixedRequiredGameDetector(RequiredGameState cloverPit) : IRequiredGameDetector
    {
        public RequiredGameStatus Check(string gameId) => new(
            gameId,
            gameId,
            gameId == "cloverpit" ? cloverPit : RequiredGameState.Present);
    }
}
