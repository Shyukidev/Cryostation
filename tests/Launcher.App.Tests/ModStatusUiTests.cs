using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Artwork;
using Launcher.App.Controls;
using Launcher.App.Library;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Catalog;
using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Launcher.Infrastructure.Catalog;
using Launcher.Infrastructure.Mods;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// Download gating, update status, mod details and the mod sections of the game pages. The
/// required-game gate must hold at the Browse and details entry points, and nothing may be
/// claimed before the catalog has been checked.
/// </summary>
public sealed partial class ModStatusUiTests
{
    private const string CloverPitModId = "fixture-requires-cloverpit";
    private const string InscryptionModId = "fixture-inscryption-sample";
    private const string SkulLibraryModId = "fixture-skul-library";
    private const string SkulSampleModId = "fixture-skul-sample";
    private const string SecretDetail = "secret-detector-detail";

    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    private static readonly string FixtureDirectory =
        Path.Combine(AppContext.BaseDirectory, "fixtures", "development");

    private static readonly string[] LibraryGameIds = ["inscryption", "skul", "shadow-tower-abyss"];

    private static readonly Lazy<CatalogSnapshot> FixtureCatalog = new(
        () => CatalogDocumentReader.Read(File.ReadAllBytes(Path.Combine(FixtureDirectory, "catalog.json"))));

    private static readonly InstalledModInfo[] PreviewInstalled =
    [
        new("inscryption", InscryptionModId, SemanticVersion.Parse("1.0.0")),
        new("skul", SkulLibraryModId, SemanticVersion.Parse("1.0.0"))
    ];

    // ---- The required-game and dependency gate ----

    [AvaloniaFact]
    public void ARequiredGameThatCannotBeVerifiedBlocksTheDownload()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        var downloader = new ControlledDownloader();
        using var queue = new DownloadQueue(downloader);
        using var viewModel = CreateViewModel(catalog, queue);
        var downloads = ShowDownloads(viewModel);
        var browse = LoadBrowse(viewModel, catalog);

        var blocked = Row(browse, CloverPitModId);
        Assert.True(blocked.IsBlocked);
        Assert.False(blocked.CanDownload);
        Assert.Contains(AppStrings.Format(AppStrings.ModBlockedRequiredUnverifiable, "cloverpit"), blocked.BlockedReasons);
        Assert.Equal(blocked.BlockedReason, blocked.DownloadHelp);

        blocked.DownloadCommand.Execute(null);

        Assert.Empty(downloads.Items);
        Assert.Empty(downloader.Calls);
        Assert.True(Row(browse, InscryptionModId).CanDownload);

        var unreleased = Row(browse, "fixture-unreleased");
        Assert.False(unreleased.IsBlocked);
        Assert.False(unreleased.CanDownload);
    }

    [AvaloniaFact]
    public void DevelopmentInstalledStateNeverEnablesGameChangingActions()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        var installation = new RecordingInstallationService();
        using var viewModel = CreateViewModel(
            catalog,
            installedMods: PreviewSource(),
            installation: installation);
        var browse = LoadBrowse(viewModel, catalog);

        var modRow = Row(browse, InscryptionModId);
        modRow.OpenDetailsCommand.Execute(null);
        var details = Assert.IsType<ModDetailsViewModel>(viewModel.SelectedMod);
        Assert.False(details.CanRequestInstall);
        Assert.Equal(AppStrings.InstallationPreviewReadOnly, details.InstallHelp);

        var installedRow = Game(viewModel, "inscryption").Mods.InstalledMods.Single(row => row.ModId == InscryptionModId);
        Assert.False(installedRow.CanUninstall);
        Assert.Equal(AppStrings.InstallationPreviewReadOnly, installedRow.UninstallHelp);

        installedRow.RequestUninstallCommand.Execute(null);
        installedRow.ConfirmUninstallCommand.Execute(null);

        Assert.Equal(0, installation.UninstallCount);
    }

    [AvaloniaFact]
    public void SignedReleaseInstallRequiresACompletedDownloadAndSecondConfirmation()
    {
        var mod = FixtureMod(InscryptionModId);
        var release = mod.LatestRelease!;
        var request = PackageDownloadRequest.FromRelease(mod.Id, release);
        var download = new DownloadSnapshot(
            Guid.NewGuid(),
            request,
            mod.DisplayName,
            DownloadState.Completed,
            release.PackageSizeBytes,
            release.PackageSizeBytes,
            DownloadFailureKind.None,
            FromCache: true,
            Path.Combine(Path.GetTempPath(), "uml-test-package.umod"));
        var queue = new CompletedDownloadQueue(download);
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        var installation = new RecordingInstallationService();
        var rootPath = Path.Combine(Path.GetTempPath(), "uml-test-game-" + Guid.NewGuid().ToString("N"));
        using var viewModel = CreateViewModel(
            catalog,
            queue,
            installedMods: new FixedInstalledModsSource(new InstalledModsSnapshot([], IsDevelopmentPreview: false)),
            installation: installation,
            librarySource: new FixedGameLibrarySource(rootPath));

        viewModel.SelectedPage = viewModel.Pages[1];
        var browse = Assert.IsType<BrowseModsScreenViewModel>(viewModel.CurrentScreen);
        catalog.Calls[0].Complete(Loaded(CatalogTrust.Signed));
        WaitUntil(() => browse.HasCatalog && !browse.IsLoading, "the signed catalog is loaded");
        var row = Row(browse, InscryptionModId);
        row.OpenDetailsCommand.Execute(null);

        var details = Assert.IsType<ModDetailsViewModel>(viewModel.SelectedMod);
        Assert.True(details.CanRequestInstall);
        Assert.Equal(AppStrings.ModInstall, details.InstallText);

        details.RequestInstallCommand.Execute(null);
        Assert.True(details.IsConfirmingInstall);
        Assert.Equal(0, installation.InstallCount);

        details.ConfirmInstallCommand.Execute(null);

        Assert.Equal(1, installation.InstallCount);
        Assert.Equal(InscryptionModId, installation.LastInstallCommand?.ModId);
        Assert.Equal(rootPath, installation.LastInstallCommand?.GameRootPath);
        Assert.Equal(download.Id, installation.LastInstallCommand?.DownloadId);
        Assert.False(details.IsConfirmingInstall);
        Assert.True(details.HasInstallationResult);
        Assert.Equal("Installed.", details.InstallationResultText);
    }

    // Security re-review q62 (Info): the Install action reads the catalog's trust when it is evaluated,
    // not the trust of the load, so a signature that expires while the details are open disables it
    // with the reason, and neither the confirmation nor the install goes ahead.
    [AvaloniaFact]
    public void AnExpiredCatalogSignatureDisablesInstallWithoutAReload()
    {
        var mod = FixtureMod(InscryptionModId);
        var release = mod.LatestRelease!;
        var request = PackageDownloadRequest.FromRelease(mod.Id, release);
        var download = new DownloadSnapshot(
            Guid.NewGuid(),
            request,
            mod.DisplayName,
            DownloadState.Completed,
            release.PackageSizeBytes,
            release.PackageSizeBytes,
            DownloadFailureKind.None,
            FromCache: true,
            Path.Combine(Path.GetTempPath(), "uml-test-package.umod"));
        var queue = new CompletedDownloadQueue(download);
        var catalog = new ScriptedCatalogService(CatalogSourceKind.Remote);
        var installation = new RecordingInstallationService();
        var rootPath = Path.Combine(Path.GetTempPath(), "uml-test-game-" + Guid.NewGuid().ToString("N"));
        using var viewModel = CreateViewModel(
            catalog,
            queue,
            installedMods: new FixedInstalledModsSource(new InstalledModsSnapshot([], IsDevelopmentPreview: false)),
            installation: installation,
            librarySource: new FixedGameLibrarySource(rootPath));

        viewModel.SelectedPage = viewModel.Pages[1];
        var browse = Assert.IsType<BrowseModsScreenViewModel>(viewModel.CurrentScreen);
        var signed = Loaded(CatalogTrust.Signed);
        catalog.Live = signed;
        catalog.Calls[0].Complete(signed);
        WaitUntil(() => browse.HasCatalog && !browse.IsLoading, "the signed catalog is loaded");
        var row = Row(browse, InscryptionModId);
        row.OpenDetailsCommand.Execute(null);
        var details = Assert.IsType<ModDetailsViewModel>(viewModel.SelectedMod);
        Assert.True(details.CanRequestInstall);
        Assert.False(browse.IsUnsigned);
        details.RequestInstallCommand.Execute(null);
        Assert.True(details.IsConfirmingInstall);
        var changed = new List<string?>();
        details.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        // The signature expires: the service now reports the same document as unsigned.
        catalog.Live = CatalogLoadResult.Loaded(signed.Snapshot!, signed.RetrievedAt!.Value, CatalogTrust.Unsigned);

        Assert.Equal(CatalogTrust.Unsigned, row.CatalogTrust);
        Assert.False(details.CanRequestInstall);
        Assert.Equal(AppStrings.InstallationSignedCatalogRequired, details.InstallHelp);
        Assert.True(browse.IsUnsigned);
        details.ConfirmInstallCommand.Execute(null);
        Assert.Equal(0, installation.InstallCount);
        Assert.False(details.IsConfirmingInstall);
        Assert.Contains(nameof(ModDetailsViewModel.CanRequestInstall), changed);
        details.RequestInstallCommand.Execute(null);
        Assert.False(details.IsConfirmingInstall);

        // A row whose document is no longer the loaded one is never treated as signed.
        catalog.Live = CatalogLoadResult.Loaded(
            FixtureCatalog.Value with { Revision = FixtureCatalog.Value.Revision + 1 },
            signed.RetrievedAt!.Value,
            CatalogTrust.Signed);
        Assert.Equal(CatalogTrust.Unsigned, row.CatalogTrust);
        Assert.False(details.CanRequestInstall);

        // Re-signed (a refresh accepted a new signature for the same document): Install is offered again.
        catalog.Live = signed;
        changed.Clear();
        browse.Activate();
        Assert.Contains(nameof(ModDetailsViewModel.CanRequestInstall), changed);
        Assert.False(browse.IsUnsigned);
        Assert.True(details.CanRequestInstall);
        Assert.Equal(0, installation.InstallCount);
    }

    [AvaloniaFact]
    public void SignedSharedModInstallUsesTheGameSelectedBeforeBrowsing()
    {
        var mod = FixtureMod(InscryptionModId);
        var sharedMod = mod with
        {
            SupportedGameIds = ["inscryption", "skul"],
            Releases = mod.Releases
                .Select(release => release with
                {
                    Compatibility = release.Compatibility
                        .Concat(release.Compatibility
                            .Where(entry => entry.GameId == "inscryption")
                            .Select(entry => entry with { GameId = "skul" }))
                        .ToArray()
                })
                .ToArray()
        };
        var catalogSnapshot = FixtureCatalog.Value with
        {
            Mods = FixtureCatalog.Value.Mods
                .Select(candidate => candidate.Id == InscryptionModId ? sharedMod : candidate)
                .ToArray()
        };
        var release = sharedMod.LatestRelease!;
        var request = PackageDownloadRequest.FromRelease(sharedMod.Id, release);
        var download = new DownloadSnapshot(
            Guid.NewGuid(),
            request,
            sharedMod.DisplayName,
            DownloadState.Completed,
            release.PackageSizeBytes,
            release.PackageSizeBytes,
            DownloadFailureKind.None,
            FromCache: true,
            Path.Combine(Path.GetTempPath(), "uml-test-package.umod"));
        var queue = new CompletedDownloadQueue(download);
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        var installation = new RecordingInstallationService();
        var inscryptionRoot = Path.Combine(Path.GetTempPath(), "uml-test-inscryption-" + Guid.NewGuid().ToString("N"));
        var skulRoot = Path.Combine(Path.GetTempPath(), "uml-test-skul-" + Guid.NewGuid().ToString("N"));
        using var viewModel = CreateViewModel(
            catalog,
            queue,
            installedMods: new FixedInstalledModsSource(new InstalledModsSnapshot([], IsDevelopmentPreview: false)),
            installation: installation,
            librarySource: new FixedGameLibrarySource(inscryptionRoot, skulRoot));

        Game(viewModel, "skul").OpenCommand.Execute(null);
        var overview = Assert.IsType<GameOverviewViewModel>(viewModel.CurrentScreen);
        overview.BrowseModsCommand.Execute(null);
        var browse = Assert.IsType<BrowseModsScreenViewModel>(viewModel.CurrentScreen);
        catalog.Calls[0].Complete(CatalogLoadResult.Loaded(catalogSnapshot, DateTimeOffset.UtcNow, CatalogTrust.Signed));
        WaitUntil(() => browse.HasCatalog && !browse.IsLoading, "the signed shared-game catalog is loaded");
        var row = Row(browse, InscryptionModId);

        Assert.Equal("skul", row.GameId);
        row.OpenDetailsCommand.Execute(null);

        var details = Assert.IsType<ModDetailsViewModel>(viewModel.SelectedMod);
        Assert.Equal("skul", details.TargetGame?.Id);
        Assert.True(details.CanRequestInstall);
        details.RequestInstallCommand.Execute(null);
        details.ConfirmInstallCommand.Execute(null);

        Assert.Equal("skul", installation.LastInstallCommand?.GameId);
        Assert.Equal(skulRoot, installation.LastInstallCommand?.GameRootPath);
    }

    [AvaloniaFact]
    public async Task WhileRemoveAllRunsInstallUninstallAndLoaderActionsAreDisabledWithTheReason()
    {
        var mod = FixtureMod(InscryptionModId);
        var release = mod.LatestRelease!;
        var download = new DownloadSnapshot(
            Guid.NewGuid(),
            PackageDownloadRequest.FromRelease(mod.Id, release),
            mod.DisplayName,
            DownloadState.Completed,
            release.PackageSizeBytes,
            release.PackageSizeBytes,
            DownloadFailureKind.None,
            FromCache: true,
            Path.Combine(Path.GetTempPath(), "uml-test-package.umod"));
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        var installation = new RecordingInstallationService();
        var loader = new ScriptedLoaderService(BepInExLoaderState.InstalledByCryostation);
        var wait = new TaskCompletionSource();
        var removal = new FakeModRemovalService
        {
            Plan = new ManagedModRemovalPlan(true, [new ManagedGameContent("inscryption", ["an-installed-mod"], HasManagedLoader: true)]),
            Gate = wait
        };
        var rootPath = Path.Combine(Path.GetTempPath(), "uml-test-game-" + Guid.NewGuid().ToString("N"));
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new FixedGameLibrarySource(rootPath),
            catalog,
            new CompletedDownloadQueue(download),
            installedMods: new FixedInstalledModsSource(new InstalledModsSnapshot(
                [new InstalledModInfo("inscryption", "an-installed-mod", SemanticVersion.Parse("1.0.0"))],
                IsDevelopmentPreview: false)),
            installation: installation,
            loaderService: loader,
            modRemoval: removal);
        viewModel.SelectedPage = viewModel.Pages[3];
        var removeAll = Assert.IsType<InstalledModsScreenViewModel>(viewModel.CurrentScreen).RemoveAll;

        // Before the run: Install, Uninstall and the loader action are available and confirming.
        viewModel.SelectedPage = viewModel.Pages[1];
        var browse = Assert.IsType<BrowseModsScreenViewModel>(viewModel.CurrentScreen);
        catalog.Calls[0].Complete(Loaded(CatalogTrust.Signed));
        WaitUntil(() => browse.HasCatalog && !browse.IsLoading, "the signed catalog is loaded");
        Row(browse, InscryptionModId).OpenDetailsCommand.Execute(null);
        var details = Assert.IsType<ModDetailsViewModel>(viewModel.SelectedMod);
        Assert.True(details.CanRequestInstall);
        details.RequestInstallCommand.Execute(null);
        Assert.True(details.ShowInstallConfirmation);
        var mods = Game(viewModel, "inscryption").Mods;
        var installedRow = mods.InstalledMods.Single();
        Assert.True(installedRow.CanUninstall);
        installedRow.RequestUninstallCommand.Execute(null);
        Assert.True(installedRow.ShowUninstallConfirmation);
        Assert.False(mods.ShowInstallationActionsHelp);

        await removeAll.RequestAsync();
        var run = removeAll.ConfirmAsync();
        Assert.True(removeAll.IsRunning);

        // During the run: every per-game action is disabled with the reason, and the open
        // confirmations are withdrawn, so nothing can reach an installation service.
        Assert.False(details.CanRequestInstall);
        Assert.Equal(AppStrings.RemoveAllBlocksActions, details.InstallHelp);
        Assert.False(details.ShowInstallConfirmation);
        details.RequestInstallCommand.Execute(null);
        details.ConfirmInstallCommand.Execute(null);
        installedRow = mods.InstalledMods.Single();
        Assert.False(installedRow.CanUninstall);
        Assert.Equal(AppStrings.RemoveAllBlocksActions, installedRow.UninstallHelp);
        Assert.False(installedRow.ShowUninstallConfirmation);
        installedRow.RequestUninstallCommand.Execute(null);
        installedRow.ConfirmUninstallCommand.Execute(null);
        Assert.True(mods.ShowInstallationActionsHelp);
        Assert.Equal(AppStrings.RemoveAllBlocksActions, mods.InstallationActionsHelp);
        Assert.Equal(0, installation.InstallCount);
        Assert.Equal(0, installation.UninstallCount);

        // A game overview opened during the run shows its loader action disabled as well.
        Game(viewModel, "inscryption").OpenCommand.Execute(null);
        var overview = Assert.IsType<GameOverviewViewModel>(viewModel.CurrentScreen);
        await overview.BepInExLoader.RefreshAsync();
        Assert.False(overview.BepInExLoader.CanRequestUninstall);
        Assert.Equal(AppStrings.RemoveAllBlocksActions, overview.BepInExLoader.Description);
        overview.BepInExLoader.RequestUninstallCommand.Execute(null);
        overview.BepInExLoader.ConfirmUninstallCommand.Execute(null);
        Assert.False(overview.BepInExLoader.ShowUninstallConfirmation);
        Assert.Equal(0, loader.UninstallCalls);

        wait.SetResult();
        await run;

        // After the run the actions come back.
        Assert.False(removeAll.IsRunning);
        Assert.True(overview.BepInExLoader.CanRequestUninstall);
        Assert.NotEqual(AppStrings.RemoveAllBlocksActions, overview.BepInExLoader.Description);
        installedRow = mods.InstalledMods.Single();
        Assert.True(installedRow.CanUninstall);
        Assert.False(mods.ShowInstallationActionsHelp);
        installedRow.RequestUninstallCommand.Execute(null);
        installedRow.ConfirmUninstallCommand.Execute(null);
        Assert.Equal(1, installation.UninstallCount);
    }

    [AvaloniaFact]
    public async Task WhileAPerGameOperationIsInFlightRemoveAllIsDisabledWithTheReasonAndComesBackHoweverItEnds()
    {
        var mod = FixtureMod(InscryptionModId);
        var release = mod.LatestRelease!;
        var download = new DownloadSnapshot(
            Guid.NewGuid(),
            PackageDownloadRequest.FromRelease(mod.Id, release),
            mod.DisplayName,
            DownloadState.Completed,
            release.PackageSizeBytes,
            release.PackageSizeBytes,
            DownloadFailureKind.None,
            FromCache: true,
            Path.Combine(Path.GetTempPath(), "uml-test-package.umod"));
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        var installation = new HeldInstallationService();
        var loader = new ScriptedLoaderService(BepInExLoaderState.InstalledByCryostation);
        var removal = new FakeModRemovalService
        {
            Plan = new ManagedModRemovalPlan(true, [new ManagedGameContent("inscryption", ["an-installed-mod"], HasManagedLoader: true)])
        };
        var rootPath = Path.Combine(Path.GetTempPath(), "uml-test-game-" + Guid.NewGuid().ToString("N"));
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new FixedGameLibrarySource(rootPath),
            catalog,
            new CompletedDownloadQueue(download),
            installedMods: new FixedInstalledModsSource(new InstalledModsSnapshot(
                [new InstalledModInfo("inscryption", "an-installed-mod", SemanticVersion.Parse("1.0.0"))],
                IsDevelopmentPreview: false)),
            installation: installation,
            loaderService: loader,
            modRemoval: removal);
        viewModel.SelectedPage = viewModel.Pages[3];
        var removeAll = Assert.IsType<InstalledModsScreenViewModel>(viewModel.CurrentScreen).RemoveAll;
        viewModel.SelectedPage = viewModel.Pages[1];
        var browse = Assert.IsType<BrowseModsScreenViewModel>(viewModel.CurrentScreen);
        catalog.Calls[0].Complete(Loaded(CatalogTrust.Signed));
        WaitUntil(() => browse.HasCatalog && !browse.IsLoading, "the signed catalog is loaded");
        Row(browse, InscryptionModId).OpenDetailsCommand.Execute(null);
        var details = Assert.IsType<ModDetailsViewModel>(viewModel.SelectedMod);
        var mods = Game(viewModel, "inscryption").Mods;

        void AssertRemoveAllIsBlocked()
        {
            Assert.False(removeAll.CanRequest);
            Assert.Equal(AppStrings.RemoveAllBlockedByGameOperation, removeAll.RequestHelp);
        }

        void AssertRemoveAllIsAvailable()
        {
            Assert.True(removeAll.CanRequest);
            Assert.Equal(AppStrings.RemoveAllDescription, removeAll.RequestHelp);
        }

        // However the operation ends: done, cancelled, rolled back, refused, or with an exception.
        Action[] endings =
        [
            () => installation.Finish(InstallationOutcome.Succeeded),
            () => installation.Finish(InstallationOutcome.Cancelled),
            () => installation.Finish(InstallationOutcome.RolledBack),
            () => installation.Finish(InstallationOutcome.Conflict),
            installation.Fail
        ];
        AssertRemoveAllIsAvailable();

        // A mod installation from the details page.
        foreach (var end in endings)
        {
            Assert.True(details.CanRequestInstall);
            details.RequestInstallCommand.Execute(null);
            details.ConfirmInstallCommand.Execute(null);
            Assert.True(details.IsInstallationBusy);

            AssertRemoveAllIsBlocked();
            await removeAll.RequestAsync();
            removeAll.RequestCommand.Execute(null);
            Assert.Equal(0, removal.PlanCalls);
            Assert.False(removeAll.ShowConfirmation);

            end();
            WaitUntil(() => !details.IsInstallationBusy, "the installation has ended");
            AssertRemoveAllIsAvailable();
        }

        Assert.Equal(endings.Length, installation.InstallCalls);

        // A mod uninstall from the installed list.
        foreach (var end in endings)
        {
            var row = mods.InstalledMods.Single();
            Assert.True(row.CanUninstall);
            row.RequestUninstallCommand.Execute(null);
            row.ConfirmUninstallCommand.Execute(null);
            Assert.True(row.IsUninstallBusy);

            AssertRemoveAllIsBlocked();

            end();
            WaitUntil(() => !row.IsUninstallBusy, "the uninstall has ended");
            AssertRemoveAllIsAvailable();
        }

        Assert.Equal(endings.Length, installation.UninstallCalls);

        // A loader removal from the game page; the failing one comes last, because it leaves the loader state unknown.
        Game(viewModel, "inscryption").OpenCommand.Execute(null);
        var loaderPanel = Assert.IsType<GameOverviewViewModel>(viewModel.CurrentScreen).BepInExLoader;
        await loaderPanel.RefreshAsync();
        foreach (var fails in new[] { false, true })
        {
            var held = new TaskCompletionSource<InstallationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            loader.Held = held;
            Assert.True(loaderPanel.CanRequestUninstall);
            loaderPanel.RequestUninstallCommand.Execute(null);
            loaderPanel.ConfirmUninstallCommand.Execute(null);
            Assert.True(loaderPanel.IsUninstalling);

            AssertRemoveAllIsBlocked();

            loader.Held = null;
            if (fails)
            {
                held.SetException(new IOException("secret detail"));
            }
            else
            {
                held.SetResult(new InstallationResult(InstallationOutcome.Succeeded, "Removed."));
            }

            WaitUntil(() => !loaderPanel.IsBusy, "the loader removal has ended");
            AssertRemoveAllIsAvailable();
        }

        Assert.Equal(2, loader.UninstallCalls);

        // An operation that starts while the confirmation is open: confirming has to wait for it.
        await removeAll.RequestAsync();
        Assert.True(removeAll.ShowConfirmation);
        Assert.True(removeAll.CanConfirm);
        var pending = mods.InstalledMods.Single();
        pending.RequestUninstallCommand.Execute(null);
        pending.ConfirmUninstallCommand.Execute(null);
        Assert.True(pending.IsUninstallBusy);

        Assert.False(removeAll.CanConfirm);
        Assert.Equal(AppStrings.RemoveAllBlockedByGameOperation, removeAll.ConfirmBlockedReason);
        await removeAll.ConfirmAsync();
        removeAll.ConfirmCommand.Execute(null);
        Assert.Equal(0, removal.RemoveCalls);
        Assert.False(removeAll.IsRunning);
        Assert.True(removeAll.ShowConfirmation);

        installation.Finish(InstallationOutcome.Succeeded);
        WaitUntil(() => !pending.IsUninstallBusy, "the uninstall has ended");

        Assert.True(removeAll.CanConfirm);
        Assert.Null(removeAll.ConfirmBlockedReason);
        await removeAll.ConfirmAsync();
        Assert.Equal(1, removal.RemoveCalls);
    }

    [AvaloniaFact]
    public void TheRemoveAllButtonsAreDisabledWithTheReasonInTheViewWhileAPerGameOperationRuns()
    {
        var installation = new HeldInstallationService();
        var removal = new FakeModRemovalService
        {
            Plan = new ManagedModRemovalPlan(true, [new ManagedGameContent("inscryption", ["an-installed-mod"], HasManagedLoader: false)])
        };
        var rootPath = Path.Combine(Path.GetTempPath(), "uml-test-game-" + Guid.NewGuid().ToString("N"));
        using var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new FixedGameLibrarySource(rootPath),
            installedMods: new FixedInstalledModsSource(new InstalledModsSnapshot(
                [new InstalledModInfo("inscryption", "an-installed-mod", SemanticVersion.Parse("1.0.0"))],
                IsDevelopmentPreview: false)),
            installation: installation,
            modRemoval: removal);
        var window = new MainWindow(viewModel) { Width = 1280, Height = 800 };
        window.Show();
        try
        {
            viewModel.SelectedPage = viewModel.Pages[3];
            Dispatcher.UIThread.RunJobs();
            var mods = Game(viewModel, "inscryption").Mods;
            var button = HeadlessInput.ByAutomationId<Button>(window, "RemoveAllModsButton");
            Assert.True(button.IsEffectivelyEnabled);
            Assert.Equal(AppStrings.RemoveAllDescription, ToolTip.GetTip(button));

            void StartUninstall()
            {
                var row = mods.InstalledMods.Single();
                row.RequestUninstallCommand.Execute(null);
                row.ConfirmUninstallCommand.Execute(null);
                Assert.True(row.IsUninstallBusy);
                Dispatcher.UIThread.RunJobs();
            }

            void EndUninstall()
            {
                installation.Finish(InstallationOutcome.Succeeded);
                WaitUntil(() => !mods.InstalledMods.Single().IsUninstallBusy, "the uninstall has ended");
            }

            // While a mod is being uninstalled, the action is disabled and says why.
            StartUninstall();
            Assert.False(button.IsEffectivelyEnabled);
            Assert.Equal(AppStrings.RemoveAllBlockedByGameOperation, ToolTip.GetTip(button));
            Assert.True(ToolTip.GetShowOnDisabled(button));
            Assert.Equal(AppStrings.RemoveAllBlockedByGameOperation, AutomationProperties.GetHelpText(button));
            HeadlessInput.Click(window, button);
            Assert.Equal(0, removal.PlanCalls);

            EndUninstall();
            Assert.True(button.IsEffectivelyEnabled);
            Assert.Equal(AppStrings.RemoveAllDescription, ToolTip.GetTip(button));

            // With the confirmation open, the same holds for the confirming button.
            HeadlessInput.Click(window, button);
            Assert.Equal(1, removal.PlanCalls);
            var confirm = HeadlessInput.ByAutomationId<Button>(window, "ConfirmRemoveAllModsButton");
            Assert.True(confirm.IsEffectivelyEnabled);
            Assert.Null(ToolTip.GetTip(confirm));
            Assert.Equal(AppStrings.RemoveAllConfirmMessage, AutomationProperties.GetHelpText(confirm));

            StartUninstall();
            Assert.False(confirm.IsEffectivelyEnabled);
            Assert.Equal(AppStrings.RemoveAllBlockedByGameOperation, ToolTip.GetTip(confirm));
            Assert.True(ToolTip.GetShowOnDisabled(confirm));
            Assert.Equal(AppStrings.RemoveAllBlockedByGameOperation, AutomationProperties.GetHelpText(confirm));
            HeadlessInput.Click(window, confirm);
            Assert.Equal(0, removal.RemoveCalls);

            EndUninstall();
            Assert.True(confirm.IsEffectivelyEnabled);
            Assert.Null(ToolTip.GetTip(confirm));
            HeadlessInput.Click(window, confirm);
            Assert.Equal(1, removal.RemoveCalls);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void LauncherOwnedModCanBeUninstalledWithConfirmationWhenCatalogIsUnavailable()
    {
        var rootPath = Path.Combine(Path.GetTempPath(), "uml-test-game-" + Guid.NewGuid().ToString("N"));
        var installed = new InstalledModInfo("inscryption", InscryptionModId, SemanticVersion.Parse("1.0.0"));
        var installation = new RecordingInstallationService();
        using var viewModel = CreateViewModel(
            new ScriptedCatalogService(CatalogSourceKind.NotConfigured),
            installedMods: new FixedInstalledModsSource(new InstalledModsSnapshot([installed], IsDevelopmentPreview: false)),
            installation: installation,
            librarySource: new FixedGameLibrarySource(rootPath));
        var row = Game(viewModel, "inscryption").Mods.InstalledMods.Single();

        Assert.True(row.CanUninstall);
        row.RequestUninstallCommand.Execute(null);
        Assert.True(row.ShowUninstallConfirmation);
        Assert.Equal(0, installation.UninstallCount);

        row.ConfirmUninstallCommand.Execute(null);

        Assert.Equal(1, installation.UninstallCount);
        Assert.False(row.ShowUninstallConfirmation);
        Assert.True(row.HasUninstallResult);
        Assert.Equal("Uninstalled.", row.UninstallResult);
    }

    [AvaloniaFact]
    public void AMissingRequiredGameBlocksTheDownloadAndNamesTheGame()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        var downloader = new ControlledDownloader();
        using var queue = new DownloadQueue(downloader);
        using var viewModel = CreateViewModel(catalog, queue, CloverPit(RequiredGameState.Missing));
        var downloads = ShowDownloads(viewModel);
        var browse = LoadBrowse(viewModel, catalog);

        var row = Row(browse, CloverPitModId);
        var reason = Assert.Single(row.BlockedReasons);
        Assert.Equal(AppStrings.Format(AppStrings.ModBlockedRequiredMissing, "CloverPit"), reason);
        Assert.Equal(reason, row.BlockedReason);
        Assert.False(row.CanDownload);

        row.DownloadCommand.Execute(null);

        Assert.Empty(downloads.Items);
        Assert.Empty(downloader.Calls);
    }

    [AvaloniaFact]
    public void EveryRequiredGamePresentAllowsTheDownload()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        var downloader = new ControlledDownloader();
        using var queue = new DownloadQueue(downloader);
        using var viewModel = CreateViewModel(catalog, queue, CloverPit(RequiredGameState.Present));
        var downloads = ShowDownloads(viewModel);
        var browse = LoadBrowse(viewModel, catalog);

        var row = Row(browse, CloverPitModId);
        Assert.False(row.IsBlocked);
        Assert.Empty(row.BlockedReasons);
        Assert.True(row.CanDownload);

        row.DownloadCommand.Execute(null);

        Assert.Equal(CloverPitModId, NextCall(downloader).Request.ModId);
        Assert.Single(downloads.Items);
    }

    [AvaloniaFact]
    public void AFailingAssessmentBlocksEveryReleaseAndLogsOnlyTheExceptionType()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        var logger = new CapturingLogger<MainWindowViewModel>();
        using var viewModel = CreateViewModel(
            catalog,
            detector: new ThrowingDetector(),
            installedMods: PreviewSource(),
            logger: logger);
        var browse = LoadBrowse(viewModel, catalog);

        var releases = browse.Mods.Where(row => row.HasRelease).ToList();
        Assert.NotEmpty(releases);
        foreach (var row in releases)
        {
            Assert.True(row.IsBlocked, row.Mod.Id);
            Assert.False(row.CanDownload, row.Mod.Id);
            Assert.Equal(AppStrings.ModBlockedUnchecked, Assert.Single(row.BlockedReasons));
            Assert.False(row.HasUpdateStatus, row.Mod.Id);
        }

        var game = Game(viewModel, "inscryption");
        Assert.Equal(AppStrings.UpdatesUnknown, game.UpdatesText);
        var installed = Assert.Single(game.Mods.InstalledMods);
        Assert.False(installed.HasStatus);
        Assert.False(installed.CanOpenDetails);
        Assert.Empty(game.Mods.Warnings);

        var log = string.Join("\n", logger.Entries);
        Assert.Contains(typeof(InvalidOperationException).FullName!, log, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretDetail, log, StringComparison.Ordinal);
    }

    // ---- Mod details navigation ----

    [AvaloniaFact]
    public void DetailsOpenedFromBrowseReturnToBrowse()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(catalog);
        var browse = LoadBrowse(viewModel, catalog);
        var row = Row(browse, InscryptionModId);

        row.OpenDetailsCommand.Execute(null);

        var details = Assert.IsType<ModDetailsViewModel>(viewModel.CurrentScreen);
        Assert.Same(details, viewModel.SelectedMod);
        Assert.Same(row, details.Row);
        Assert.Equal(AppStrings.Browse, details.BackText);
        Assert.True(viewModel.IsBackAvailable);
        Assert.False(viewModel.IsPageHeaderVisible);

        viewModel.BackCommand.Execute(null);

        Assert.Null(viewModel.SelectedMod);
        Assert.Same(browse, viewModel.CurrentScreen);
        Assert.False(viewModel.IsBackAvailable);
        Assert.True(viewModel.IsPageHeaderVisible);
    }

    [AvaloniaTheory]
    [InlineData(1)]
    [InlineData(2)]
    public void LeavingOrReselectingThePageClosesTheDetails(int pageIndex)
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(catalog);
        var browse = LoadBrowse(viewModel, catalog);
        Row(browse, InscryptionModId).OpenDetailsCommand.Execute(null);
        Assert.NotNull(viewModel.SelectedMod);

        viewModel.SelectedPage = viewModel.Pages[pageIndex];

        Assert.Null(viewModel.SelectedMod);
        Assert.False(viewModel.IsBackAvailable);
    }

    [AvaloniaFact]
    public void DetailsOpenedFromAnInstalledModReturnToTheGame()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(catalog, installedMods: PreviewSource());
        var game = Game(viewModel, "inscryption");
        viewModel.SelectedGame = game;

        var beforeCheck = Assert.Single(game.Mods.InstalledMods);
        Assert.False(beforeCheck.CanOpenDetails);
        beforeCheck.DetailsCommand.Execute(null);
        Assert.Null(viewModel.SelectedMod);

        LoadBrowse(viewModel, catalog);
        viewModel.SelectedGame = game;
        var installed = Assert.Single(game.Mods.InstalledMods);
        Assert.True(installed.CanOpenDetails);

        installed.DetailsCommand.Execute(null);

        var details = Assert.IsType<ModDetailsViewModel>(viewModel.CurrentScreen);
        Assert.Equal(InscryptionModId, details.Row.Mod.Id);
        Assert.Equal(game.Title, details.BackText);

        viewModel.BackCommand.Execute(null);

        Assert.Null(viewModel.SelectedMod);
        Assert.IsType<GameOverviewViewModel>(viewModel.CurrentScreen);

        viewModel.BackCommand.Execute(null);

        Assert.False(viewModel.IsGameOverviewOpen);
        Assert.IsType<LibraryScreenViewModel>(viewModel.CurrentScreen);
    }

    [AvaloniaFact]
    public void OpenDetailsFollowTheReloadedRowAndCloseWhenTheModIsGone()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(catalog);
        var browse = LoadBrowse(viewModel, catalog);
        var oldRow = Row(browse, InscryptionModId);
        oldRow.OpenDetailsCommand.Execute(null);

        browse.RefreshCommand.Execute(null);
        catalog.Calls[1].Complete(Loaded(CatalogTrust.DevelopmentFixture));
        WaitUntil(() => !browse.IsLoading, "the refresh finished");

        var details = viewModel.SelectedMod;
        Assert.NotNull(details);
        Assert.NotSame(oldRow, details.Row);
        Assert.Same(Row(browse, InscryptionModId), details.Row);

        browse.RefreshCommand.Execute(null);
        var withoutTheMod = FixtureCatalog.Value with
        {
            Mods = FixtureCatalog.Value.Mods.Where(mod => mod.Id != InscryptionModId).ToList()
        };
        catalog.Calls[2].Complete(CatalogLoadResult.Loaded(withoutTheMod, DateTimeOffset.UtcNow, CatalogTrust.DevelopmentFixture));
        WaitUntil(() => !browse.IsLoading, "the second refresh finished");

        Assert.Null(viewModel.SelectedMod);
        Assert.Same(browse, viewModel.CurrentScreen);
    }

    [AvaloniaFact]
    public void TheDetailsListRequiredGamesAndDependenciesWithTheirState()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(
            catalog,
            detector: CloverPit(RequiredGameState.Missing),
            installedMods: PreviewSource());
        var browse = LoadBrowse(viewModel, catalog);

        Row(browse, CloverPitModId).OpenDetailsCommand.Execute(null);
        var details = Assert.IsType<ModDetailsViewModel>(viewModel.CurrentScreen);

        Assert.True(details.HasRequiredGames);
        Assert.Equal(2, details.RequiredGames.Count);
        var cloverPit = Assert.Single(details.RequiredGames, row => row.Title == "CloverPit");
        Assert.Equal(AppStrings.RequiredGameNotFound, cloverPit.BadgeText);
        Assert.Equal(StatusTone.Warning, cloverPit.BadgeTone);
        var inscryption = Assert.Single(details.RequiredGames, row => row.Title == "Inscryption");
        Assert.Equal(AppStrings.RequiredGameFound, inscryption.BadgeText);
        Assert.Equal(StatusTone.Success, inscryption.BadgeTone);

        viewModel.BackCommand.Execute(null);
        Row(browse, SkulSampleModId).OpenDetailsCommand.Execute(null);
        details = Assert.IsType<ModDetailsViewModel>(viewModel.CurrentScreen);

        Assert.False(details.HasRequiredGames);
        var dependency = Assert.Single(details.Dependencies);
        Assert.Equal(FixtureMod(SkulLibraryModId).DisplayName, dependency.Title);
        Assert.Equal(AppStrings.DependencyInstalled, dependency.BadgeText);
        Assert.Equal(StatusTone.Success, dependency.BadgeTone);
    }

    // ---- Game pages ----

    [AvaloniaFact]
    public void GamePagesClaimNothingUntilTheCatalogIsChecked()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(catalog, installedMods: PreviewSource());
        var library = Assert.IsType<LibraryScreenViewModel>(viewModel.CurrentScreen);
        var inscryption = Game(viewModel, "inscryption");
        var skul = Game(viewModel, "skul");
        var sta = Game(viewModel, "shadow-tower-abyss");

        // Installed mods start the check at startup, before Browse is ever shown.
        Assert.Single(catalog.Calls);
        Assert.False(catalog.Calls[0].Refresh);
        Assert.Equal(AppStrings.UpdatesChecking, inscryption.UpdatesText);
        Assert.False(inscryption.Mods.CanCheckForUpdates);
        Assert.False(library.IsUpdateCountKnown);
        Assert.Equal(AppStrings.LibraryUpdatesChecking, library.UpdatesLabel);

        LoadBrowse(viewModel, catalog);

        Assert.Equal(1, inscryption.InstalledModCount);
        Assert.Equal(AppStrings.Format(AppStrings.ModCountOne, 1), inscryption.InstalledModsText);
        Assert.Equal(1, inscryption.UpdateCount);
        Assert.Equal(AppStrings.Format(AppStrings.UpdateCountOne, 1), inscryption.UpdatesText);
        var update = Assert.Single(inscryption.Mods.Updates);
        Assert.True(update.IsUpdateAvailable);
        Assert.Equal(
            AppStrings.Format(AppStrings.ModVersionChange, "1.0.0", LatestVersion(InscryptionModId)),
            update.VersionChangeText);
        Assert.Equal(AppStrings.ModUpdateAvailable, update.StatusText);
        Assert.Equal(StatusTone.Accent, update.StatusTone);
        Assert.False(inscryption.Mods.ShowUpdatesStatus);
        Assert.True(inscryption.Mods.IsDevelopmentPreview);

        Assert.Equal(1, skul.InstalledModCount);
        Assert.Equal(0, skul.UpdateCount);
        Assert.Equal(AppStrings.UpdateCountZero, skul.UpdatesText);
        Assert.True(skul.Mods.ShowUpdatesStatus);
        Assert.Equal(AppStrings.GameUpdatesNone, skul.Mods.UpdatesStatusText);
        var skulRow = Assert.Single(skul.Mods.InstalledMods);
        Assert.Equal(AppStrings.ModUpToDate, skulRow.StatusText);
        Assert.Equal(StatusTone.Success, skulRow.StatusTone);

        Assert.Equal(0, sta.InstalledModCount);
        Assert.False(sta.Mods.IsDevelopmentPreview);
        Assert.False(sta.Mods.CanCheckForUpdates);
        Assert.Equal(AppStrings.CheckForUpdatesUnavailable, sta.Mods.CheckForUpdatesHelp);

        Assert.Equal(2, library.InstalledModCount);
        Assert.Equal(1, library.UpdateCount);
        Assert.True(library.IsUpdateCountKnown);
        Assert.Equal(AppStrings.LibraryInstalledModsLabel, library.InstalledModsLabel);
        Assert.Equal(AppStrings.LibraryUpdatesLabelOne, library.UpdatesLabel);
        Assert.Equal(0, library.DetectedCount);
        Assert.Equal(AppStrings.LibraryDetectedLabel, library.DetectedLabel);
    }

    [AvaloniaFact]
    public void TheLibrarySummaryUsesTheSingularAndFollowsTheUpdateCheck()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(
            catalog,
            installedMods: new DevelopmentInstalledModsSource(CloverPitInstalled()));
        var library = Assert.IsType<LibraryScreenViewModel>(viewModel.CurrentScreen);
        var changed = new List<string?>();
        library.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        Assert.Equal(1, library.InstalledModCount);
        Assert.Equal(AppStrings.LibraryInstalledModsLabelOne, library.InstalledModsLabel);
        Assert.False(library.IsUpdateCountKnown);

        LoadBrowse(viewModel, catalog);

        Assert.True(library.IsUpdateCountKnown);
        Assert.Equal(0, library.UpdateCount);
        Assert.Equal(AppStrings.LibraryUpdatesLabel, library.UpdatesLabel);
        Assert.Contains(nameof(LibraryScreenViewModel.IsUpdateCountKnown), changed);
        Assert.Contains(nameof(LibraryScreenViewModel.UpdatesLabel), changed);
    }

    [AvaloniaFact]
    public void AFailedCatalogCheckLeavesTheUpdateStatusUnknown()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.Remote);
        using var viewModel = CreateViewModel(catalog, installedMods: PreviewSource());
        var library = Assert.IsType<LibraryScreenViewModel>(viewModel.CurrentScreen);
        var game = Game(viewModel, "inscryption");
        viewModel.SelectedPage = viewModel.Pages[1];
        var browse = Assert.IsType<BrowseModsScreenViewModel>(viewModel.CurrentScreen);

        catalog.Calls[0].Complete(CatalogLoadResult.Failed(CatalogFailureKind.Network, CatalogTrust.Unsigned));
        WaitUntil(() => !browse.IsLoading, "the failed check finished");

        Assert.Equal(AppStrings.UpdatesUnknown, game.UpdatesText);
        Assert.False(library.IsUpdateCountKnown);
        Assert.Equal(AppStrings.LibraryUpdatesUnknown, library.UpdatesLabel);
        Assert.Equal(AppStrings.GameUpdatesUnavailable, game.Mods.UpdatesStatusText);
        Assert.True(game.Mods.CanCheckForUpdates);
        Assert.All(game.Mods.InstalledMods, row => Assert.False(row.HasStatus));
    }

    [AvaloniaFact]
    public void CheckForUpdatesContactsTheCatalogAgainOnlyWhenModsAreInstalled()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(catalog, installedMods: PreviewSource());
        var game = Game(viewModel, "inscryption");
        var browse = LoadBrowse(viewModel, catalog);
        Assert.True(game.Mods.CanCheckForUpdates);
        Assert.Equal(AppStrings.Format(AppStrings.CheckForUpdatesHelp, game.Title), game.Mods.CheckForUpdatesHelp);

        game.Mods.CheckForUpdatesCommand.Execute(null);

        Assert.Equal(2, catalog.Calls.Count);
        Assert.True(catalog.Calls[1].Refresh);
        Assert.False(game.Mods.CanCheckForUpdates);

        catalog.Calls[1].Complete(Loaded(CatalogTrust.DevelopmentFixture));
        WaitUntil(() => !browse.IsLoading, "the update check finished");
        Assert.True(game.Mods.CanCheckForUpdates);
    }

    [AvaloniaFact]
    public void WithoutInstalledModsNothingIsCheckedUntilBrowseIsOpened()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(catalog);
        var game = Game(viewModel, "inscryption");

        Assert.Empty(catalog.Calls);
        Assert.False(game.Mods.CanCheckForUpdates);
        Assert.Equal(AppStrings.CheckForUpdatesUnavailable, game.Mods.CheckForUpdatesHelp);
        game.Mods.CheckForUpdatesCommand.Execute(null);
        Assert.Empty(catalog.Calls);

        viewModel.SelectedPage = viewModel.Pages[1];

        Assert.Single(catalog.Calls);
    }

    [AvaloniaFact]
    public void WithoutACatalogSourceTheUpdateStatusStaysUnknown()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.NotConfigured);
        using var viewModel = CreateViewModel(catalog, installedMods: PreviewSource());
        var game = Game(viewModel, "inscryption");

        viewModel.SelectedPage = viewModel.Pages[1];

        Assert.Empty(catalog.Calls);
        Assert.Equal(AppStrings.UpdatesUnknown, game.UpdatesText);
        Assert.False(game.Mods.CanCheckForUpdates);
        Assert.Equal(AppStrings.CheckForUpdatesNeedsCatalog, game.Mods.CheckForUpdatesHelp);
    }

    [AvaloniaTheory]
    [InlineData(RequiredGameState.Missing)]
    [InlineData(RequiredGameState.Unverifiable)]
    public void AnInstalledModWhoseRequiredGameIsNotConfirmedWarnsOnTheGamePage(RequiredGameState state)
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(
            catalog,
            detector: CloverPit(state),
            installedMods: new DevelopmentInstalledModsSource(CloverPitInstalled()));
        var game = Game(viewModel, "inscryption");
        LoadBrowse(viewModel, catalog);

        var warning = Assert.Single(game.Mods.Warnings);
        var format = state == RequiredGameState.Missing
            ? AppStrings.InstalledPrerequisiteMissing
            : AppStrings.InstalledPrerequisiteUnverifiable;
        Assert.Equal(AppStrings.Format(format, FixtureMod(CloverPitModId).DisplayName, "CloverPit"), warning);
    }

    [AvaloniaFact]
    public void AnInstalledModWithItsRequiredGamesPresentDoesNotWarn()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(
            catalog,
            detector: CloverPit(RequiredGameState.Present),
            installedMods: new DevelopmentInstalledModsSource(CloverPitInstalled()));
        var game = Game(viewModel, "inscryption");
        LoadBrowse(viewModel, catalog);

        Assert.Single(game.Mods.InstalledMods);
        Assert.False(game.Mods.HasWarnings);
        Assert.Empty(game.Mods.Warnings);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyDevelopmentPreviewDataIsLabelledAsAPreview(bool preview)
    {
        IInstalledModsSource source = preview
            ? PreviewSource()
            : new FixedInstalledMods(new InstalledModsSnapshot(PreviewInstalled, false));
        using var viewModel = CreateViewModel(
            new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture),
            installedMods: source);
        viewModel.SelectedPage = viewModel.Pages[3];
        var installed = Assert.IsType<InstalledModsScreenViewModel>(viewModel.CurrentScreen);
        var raised = new List<string?>();
        viewModel.PropertyChanged += (_, args) => raised.Add(args.PropertyName);

        viewModel.SelectedPage = viewModel.Pages[3];

        Assert.Empty(raised);
        Assert.True(installed.HasInstalledMods);
        Assert.Equal(2, installed.InstalledModCount);
        Assert.Equal(preview, installed.IsDevelopmentPreview);
    }

    // ---- Views ----

    [AvaloniaFact]
    public void BrowseRowsExplainWhyADownloadIsBlocked()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(catalog, detector: CloverPit(RequiredGameState.Missing));
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            var browse = LoadBrowse(viewModel, catalog);
            WaitUntil(
                () => FindItems(window, "ModRows") is { IsEffectivelyVisible: true } items && items.ItemCount == browse.Mods.Count,
                "the rows are shown");
            var rows = FindItems(window, "ModRows")!;

            var reason = AppStrings.Format(AppStrings.ModBlockedRequiredMissing, "CloverPit");
            Assert.Contains(rows.GetVisualDescendants().OfType<TextBlock>(), text => text.IsEffectivelyVisible && text.Text == reason);
            Assert.False(DownloadButton(rows, Row(browse, CloverPitModId)).IsEnabled);
            Assert.True(DownloadButton(rows, Row(browse, InscryptionModId)).IsEnabled);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void TheDetailsShowWhyADownloadIsBlockedAndOtherwiseOfferIt()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(catalog, detector: CloverPit(RequiredGameState.Missing));
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            var browse = LoadBrowse(viewModel, catalog);

            var blocked = ShowDetails(window, viewModel, Row(browse, CloverPitModId));
            var bar = FindByAutomationId<InfoBar>(blocked, "ModBlockedBar");
            Assert.True(bar.IsEffectivelyVisible);
            Assert.Equal(AppStrings.Format(AppStrings.ModBlockedRequiredMissing, "CloverPit"), bar.Message);
            Assert.False(FindByAutomationId<Button>(blocked, "ModDetailsDownloadButton").IsEnabled);

            viewModel.BackCommand.Execute(null);
            var allowed = ShowDetails(window, viewModel, Row(browse, InscryptionModId));
            Assert.False(FindByAutomationId<InfoBar>(allowed, "ModBlockedBar").IsEffectivelyVisible);
            Assert.True(FindByAutomationId<Button>(allowed, "ModDetailsDownloadButton").IsEnabled);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void TheGameOverviewListsInstalledModsAndUpdatesFromThePreviewData()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(catalog, installedMods: PreviewSource());
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            LoadBrowse(viewModel, catalog);

            var inscryption = ShowOverview(window, viewModel, Game(viewModel, "inscryption"));
            Assert.True(FindByAutomationId<Control>(inscryption, "InstalledModRows").IsEffectivelyVisible);
            Assert.True(FindByAutomationId<Control>(inscryption, "UpdateRows").IsEffectivelyVisible);
            Assert.True(FindByAutomationId<Control>(inscryption, "DevelopmentPreviewBar").IsEffectivelyVisible);
            Assert.True(FindByAutomationId<Control>(inscryption, "SingleProfileNote").IsEffectivelyVisible);
            Assert.False(FindByAutomationId<Control>(inscryption, "UpdatesStatus").IsEffectivelyVisible);
            Assert.False(FindByAutomationId<Control>(inscryption, "PrerequisiteWarnings").IsEffectivelyVisible);

            var skul = ShowOverview(window, viewModel, Game(viewModel, "skul"));
            Assert.True(FindByAutomationId<Control>(skul, "InstalledModRows").IsEffectivelyVisible);
            Assert.False(FindByAutomationId<Control>(skul, "UpdateRows").IsEffectivelyVisible);
            Assert.True(FindByAutomationId<Control>(skul, "UpdatesStatus").IsEffectivelyVisible);

            var sta = ShowOverview(window, viewModel, Game(viewModel, "shadow-tower-abyss"));
            Assert.False(FindByAutomationId<Control>(sta, "InstalledModRows").IsEffectivelyVisible);
            Assert.False(FindByAutomationId<Control>(sta, "DevelopmentPreviewBar").IsEffectivelyVisible);
            Assert.False(FindByAutomationId<Control>(sta, "SingleProfileNote").IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void TheGameOverviewShowsThePrerequisiteWarning()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(
            catalog,
            detector: CloverPit(RequiredGameState.Missing),
            installedMods: new DevelopmentInstalledModsSource(CloverPitInstalled()));
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            LoadBrowse(viewModel, catalog);

            var overview = ShowOverview(window, viewModel, Game(viewModel, "inscryption"));

            var warnings = FindByAutomationId<Control>(overview, "PrerequisiteWarnings");
            Assert.True(warnings.IsEffectivelyVisible);
            var expected = AppStrings.Format(
                AppStrings.InstalledPrerequisiteMissing,
                FixtureMod(CloverPitModId).DisplayName,
                "CloverPit");
            Assert.Contains(warnings.GetVisualDescendants().OfType<InfoBar>(), bar => bar.Message == expected);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheInstalledModsPageShowsThePreviewBannerOnlyForPreviewData(bool preview)
    {
        IInstalledModsSource source = preview
            ? PreviewSource()
            : new FixedInstalledMods(new InstalledModsSnapshot(PreviewInstalled, false));
        using var viewModel = CreateViewModel(
            new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture),
            installedMods: source);
        var window = new MainWindow(viewModel);
        window.Show();
        try
        {
            viewModel.SelectedPage = viewModel.Pages[3];
            InstalledModsView? view = null;
            WaitUntil(
                () => (view = window.GetVisualDescendants().OfType<InstalledModsView>()
                    .SingleOrDefault(candidate => ReferenceEquals(candidate.DataContext, viewModel.CurrentScreen))) is not null,
                "the installed mods page is shown");

            Assert.Equal(preview, FindByAutomationId<Control>(view!, "DevelopmentPreviewBar").IsEffectivelyVisible);
            Assert.True(FindByAutomationId<Control>(view!, "SingleProfileNote").IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
        }
    }

    // ---- The status model ----

    [Fact]
    public void AStatusModelStartsWithoutAnAssessment()
    {
        var model = NewModel();

        Assert.Equal(ModStatusState.Unavailable, model.State);
        Assert.Null(model.Assessment);
        Assert.False(model.HasInstalledMods);
        Assert.False(model.IsDevelopmentPreview);
        Assert.False(model.CanCheckForUpdates);
    }

    [Fact]
    public async Task AssessingPublishesTheResultAndTheCatalogNames()
    {
        var model = NewModel(PreviewSource());
        var changes = 0;
        model.Changed += (_, _) => changes++;

        await model.AssessAsync(FixtureCatalog.Value, LibraryGameIds, TestContext.Current.CancellationToken);

        Assert.Equal(ModStatusState.Ready, model.State);
        Assert.NotNull(model.Assessment);
        Assert.Equal(1, changes);
        Assert.True(model.IsDevelopmentPreview);
        Assert.Equal(FixtureMod(InscryptionModId).DisplayName, model.ModName(InscryptionModId));
        Assert.Equal("not-in-the-catalog", model.ModName("not-in-the-catalog"));
    }

    [Fact]
    public async Task AFailingAssessmentBecomesUnavailableAndLogsOnlyTheExceptionType()
    {
        var logger = new CapturingLogger<ModStatusModel>();
        var model = NewModel(PreviewSource(), new ThrowingDetector(), logger);

        await model.AssessAsync(FixtureCatalog.Value, LibraryGameIds, TestContext.Current.CancellationToken);

        Assert.Equal(ModStatusState.Unavailable, model.State);
        Assert.Null(model.Assessment);
        var log = string.Join("\n", logger.Entries);
        Assert.Contains(typeof(InvalidOperationException).FullName!, log, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretDetail, log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASupersededAssessmentIsNotPublished()
    {
        using var entered = new ManualResetEventSlim(false);
        using var gate = new ManualResetEventSlim(false);
        var model = NewModel(detector: new BlockingDetector(entered, gate));
        var changes = 0;
        model.Changed += (_, _) => changes++;

        var pass = model.AssessAsync(FixtureCatalog.Value, LibraryGameIds, TestContext.Current.CancellationToken);
        Assert.True(entered.Wait(WaitTimeout, TestContext.Current.CancellationToken));
        model.MarkChecking();
        gate.Set();
        await pass;

        Assert.Equal(ModStatusState.Checking, model.State);
        Assert.Null(model.Assessment);
        Assert.Equal(1, changes);
    }

    [Fact]
    public async Task ACancelledAssessmentPropagatesTheCancellation()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var model = NewModel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => model.AssessAsync(FixtureCatalog.Value, LibraryGameIds, source.Token));

        Assert.NotEqual(ModStatusState.Ready, model.State);
    }

    [Fact]
    public async Task MarkingTheCatalogUnavailableForgetsTheAssessmentOnce()
    {
        var model = NewModel(PreviewSource());
        await model.AssessAsync(FixtureCatalog.Value, LibraryGameIds, TestContext.Current.CancellationToken);
        var changes = 0;
        model.Changed += (_, _) => changes++;

        model.MarkCatalogUnavailable();
        model.MarkCatalogUnavailable();

        Assert.Equal(ModStatusState.Unavailable, model.State);
        Assert.Null(model.Assessment);
        Assert.Equal(1, changes);
        Assert.Equal(InscryptionModId, model.ModName(InscryptionModId));
    }

    [Fact]
    public async Task CheckingKeepsTheLastAssessment()
    {
        var model = NewModel(PreviewSource());
        await model.AssessAsync(FixtureCatalog.Value, LibraryGameIds, TestContext.Current.CancellationToken);
        var assessment = model.Assessment;
        var changes = 0;
        model.Changed += (_, _) => changes++;

        model.MarkChecking();
        model.MarkChecking();

        Assert.Equal(ModStatusState.Checking, model.State);
        Assert.Same(assessment, model.Assessment);
        Assert.Equal(1, changes);
    }

    [Fact]
    public void CheckAvailabilityIsReportedOnlyWhenItChanges()
    {
        var model = NewModel();
        var changes = 0;
        model.CheckAvailabilityChanged += (_, _) => changes++;

        model.SetCanCheckForUpdates(false);
        model.SetCanCheckForUpdates(true);
        model.SetCanCheckForUpdates(true);
        model.SetCanCheckForUpdates(false);

        Assert.Equal(2, changes);
        Assert.False(model.CanCheckForUpdates);
    }

    // ---- Mod texts ----

    [Theory]
    [InlineData(ModUpdateState.UpdateAvailable, true, StatusTone.Accent)]
    [InlineData(ModUpdateState.UpToDate, true, StatusTone.Success)]
    [InlineData(ModUpdateState.NewerThanCatalog, true, StatusTone.Info)]
    [InlineData(ModUpdateState.NotInstalled, false, StatusTone.Neutral)]
    [InlineData(ModUpdateState.ReleaseUnknown, false, StatusTone.Neutral)]
    public void UpdateStatesMapToTheirTone(ModUpdateState state, bool shown, StatusTone tone)
    {
        Assert.Equal(shown, ModTexts.ShowsUpdateStatus(state));
        Assert.Equal(tone, ModTexts.UpdateStatusTone(state));
        Assert.False(string.IsNullOrWhiteSpace(ModTexts.UpdateStatusText(state)));
    }

    [Fact]
    public void UpdateStatesThatAreShownHaveDistinctTexts()
    {
        var texts = new HashSet<string>(StringComparer.Ordinal)
        {
            ModTexts.UpdateStatusText(ModUpdateState.UpdateAvailable),
            ModTexts.UpdateStatusText(ModUpdateState.UpToDate),
            ModTexts.UpdateStatusText(ModUpdateState.NewerThanCatalog),
            ModTexts.UpdateStatusText(ModUpdateState.ReleaseUnknown)
        };

        Assert.Equal(4, texts.Count);
        Assert.Equal(
            ModTexts.UpdateStatusText(ModUpdateState.ReleaseUnknown),
            ModTexts.UpdateStatusText(ModUpdateState.NotInstalled));
    }

    [Theory]
    [InlineData(RequiredGameState.Present, StatusTone.Success)]
    [InlineData(RequiredGameState.Missing, StatusTone.Warning)]
    [InlineData(RequiredGameState.Unverifiable, StatusTone.Warning)]
    public void RequiredGameStatesHaveATone(RequiredGameState state, StatusTone tone)
    {
        Assert.Equal(tone, ModTexts.RequiredGameStateTone(state));
    }

    [Fact]
    public void RequiredGameStatesHaveTheirOwnText()
    {
        Assert.Equal(AppStrings.RequiredGameFound, ModTexts.RequiredGameStateText(RequiredGameState.Present));
        Assert.Equal(AppStrings.RequiredGameNotFound, ModTexts.RequiredGameStateText(RequiredGameState.Missing));
        Assert.Equal(AppStrings.RequiredGameCannotBeChecked, ModTexts.RequiredGameStateText(RequiredGameState.Unverifiable));
    }

    [Fact]
    public void ARequiredGameIsNamedByItsDisplayNameOrElseItsId()
    {
        Assert.Equal("CloverPit", ModTexts.RequiredGameName(new RequiredGameStatus("cloverpit", "CloverPit", RequiredGameState.Missing)));
        Assert.Equal("cloverpit", ModTexts.RequiredGameName(new RequiredGameStatus("cloverpit", " ", RequiredGameState.Missing)));
    }

    [Theory]
    [InlineData(DependencyInstallState.Bundled, StatusTone.Neutral)]
    [InlineData(DependencyInstallState.NotInstalled, StatusTone.Neutral)]
    [InlineData(DependencyInstallState.Installed, StatusTone.Success)]
    [InlineData(DependencyInstallState.UpdateRequired, StatusTone.Warning)]
    public void DependencyStatesMapToTheirTone(DependencyInstallState state, StatusTone tone)
    {
        Assert.Equal(tone, ModTexts.DependencyStateTone(state));
        Assert.False(string.IsNullOrWhiteSpace(ModTexts.DependencyStateText(state)));
    }

    [Fact]
    public void AnUnknownDependencyStateIsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ModTexts.DependencyStateText((DependencyInstallState)99));
    }

    [Fact]
    public void WithoutAnEligibilityResultTheReasonSaysTheModWasNotChecked()
    {
        var reasons = ModTexts.BlockedReasons(null, id => id, id => id);

        Assert.Equal(AppStrings.ModBlockedUnchecked, Assert.Single(reasons));
    }

    [Fact]
    public void AVersionConflictNamesBothModsAndTheConstraint()
    {
        var problem = new DependencyProblem(
            DependencyProblemKind.VersionConflict,
            SkulLibraryModId,
            SkulSampleModId,
            VersionConstraint.Parse(">=2.0.0 <3.0.0"),
            SemanticVersion.Parse("1.0.0"));

        var text = ModTexts.DependencyProblemText(problem, id => id, id => $"[{id}]");

        Assert.Contains($"[{SkulLibraryModId}]", text, StringComparison.Ordinal);
        Assert.Contains($"[{SkulSampleModId}]", text, StringComparison.Ordinal);
        Assert.Contains("1.0.0", text, StringComparison.Ordinal);
        Assert.Contains(">=2.0.0 <3.0.0", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AnyVersionConstraintReadsAsAnyVersion()
    {
        Assert.Equal(AppStrings.ModAnyVersion, ModTexts.ConstraintText(VersionConstraint.Any));
        Assert.Equal(">=1.0.0 <2.0.0", ModTexts.ConstraintText(VersionConstraint.Parse(">=1.0.0 <2.0.0")));
    }

    [Theory]
    [InlineData("  hello  ", 10, "hello")]
    [InlineData("hello", 5, "hello")]
    [InlineData("hello world", 5, "hello…")]
    [InlineData("hello world", 6, "hello…")]
    [InlineData("ab\uD83D\uDE00cd", 3, "ab…")]
    [InlineData("ab\uD83D\uDE00cd", 4, "ab\uD83D\uDE00…")]
    public void TruncateTrimsCutsAndNeverSplitsASurrogatePair(string text, int maxLength, string expected)
    {
        Assert.Equal(expected, ModTexts.Truncate(text, maxLength));
    }

    [Fact]
    public void TruncateRejectsInvalidArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ModTexts.Truncate("text", 0));
        Assert.Throws<ArgumentNullException>(() => ModTexts.Truncate(null!, 5));
    }

    // ---- Helpers ----

    private static MainWindowViewModel CreateViewModel(
        ICatalogService catalog,
        IDownloadQueue? downloads = null,
        IRequiredGameDetector? detector = null,
        IInstalledModsSource? installedMods = null,
        ILogger<MainWindowViewModel>? logger = null,
        IModInstallationService? installation = null,
        IGameLibrarySource? librarySource = null)
    {
        return new MainWindowViewModel(
            logger ?? NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            librarySource ?? new PreviewGameLibrarySource(),
            catalog,
            downloads,
            assessor: detector is null ? null : new ModAssessor(detector),
            installedMods: installedMods,
            installation: installation);
    }

    private sealed class RecordingInstallationService : IModInstallationService
    {
        public event EventHandler? InstalledStateChanged
        {
            add { }
            remove { }
        }

        public int InstallCount { get; private set; }
        public int UninstallCount { get; private set; }
        public ModInstallCommand? LastInstallCommand { get; private set; }

        public int CheckCount { get; private set; }

        public bool SupportsGame(string gameId) => gameId is "inscryption" or "skul";

        public Task<InstallationResult> CheckInstallAsync(ModInstallCommand command, CancellationToken cancellationToken)
        {
            CheckCount++;
            return Task.FromResult(new InstallationResult(InstallationOutcome.Succeeded, "The installation can proceed."));
        }

        public Task<InstallationResult> InstallAsync(ModInstallCommand command, CancellationToken cancellationToken)
        {
            InstallCount++;
            LastInstallCommand = command;
            return Task.FromResult(new InstallationResult(InstallationOutcome.Succeeded, "Installed."));
        }

        public Task<InstallationResult> UninstallAsync(ModUninstallCommand command, CancellationToken cancellationToken)
        {
            UninstallCount++;
            return Task.FromResult(new InstallationResult(InstallationOutcome.Succeeded, "Uninstalled."));
        }
    }

    private sealed class FixedInstalledModsSource(InstalledModsSnapshot snapshot) : IInstalledModsSource
    {
        public InstalledModsSnapshot GetSnapshot() => snapshot;
    }

    private sealed class CompletedDownloadQueue(DownloadSnapshot snapshot) : IDownloadQueue
    {
        public event EventHandler<DownloadQueueChangedEventArgs>? Changed
        {
            add { }
            remove { }
        }

        public IReadOnlyList<DownloadSnapshot> GetItems() => [snapshot];
        public DownloadSnapshot Enqueue(PackageDownloadRequest request, string displayName) => snapshot;
        public bool Cancel(Guid id) => false;
        public bool Retry(Guid id) => false;
        public bool Remove(Guid id) => false;
    }

    private sealed class FixedGameLibrarySource(string rootPath, string? skulRootPath = null) : IGameLibrarySource
    {
        public int DiscoveryWarningCount => 0;

        public IReadOnlyList<LibraryGame> GetGames()
        {
            var games = new List<LibraryGame>
            {
                new(
                "inscryption",
                "Inscryption",
                "Daniel Mullins Games",
                2021,
                ArtworkDescriptor.Neutral,
                GameInstallationState.SteamDetected,
                rootPath)
            };
            if (skulRootPath is not null)
            {
                games.Add(new LibraryGame(
                    "skul",
                    "Skul: The Hero Slayer",
                    "NEOWIZ",
                    2021,
                    ArtworkDescriptor.Neutral,
                    GameInstallationState.SteamDetected,
                    skulRootPath));
            }

            return games;
        }

        public Launcher.Core.GamePathOperationResult RegisterManualDirectory(string gameId, string directoryPath) =>
            Launcher.Core.GamePathOperationResult.Failure(Launcher.Core.GamePathOperationError.PersistenceUnavailable);

        public Launcher.Core.GamePathOperationResult RegisterManualExecutable(string gameId, string executablePath) =>
            Launcher.Core.GamePathOperationResult.Failure(Launcher.Core.GamePathOperationError.PersistenceUnavailable);

        public Launcher.Core.GamePathOperationResult RemoveManualRegistration(string gameId) =>
            Launcher.Core.GamePathOperationResult.Failure(Launcher.Core.GamePathOperationError.PersistenceUnavailable);
    }

    private static ModStatusModel NewModel(
        IInstalledModsSource? installed = null,
        IRequiredGameDetector? detector = null,
        ILogger? logger = null)
    {
        return new ModStatusModel(
            installed,
            new ModAssessor(detector ?? new FakeDetector(_ => RequiredGameState.Present)),
            logger ?? NullLogger.Instance);
    }

    private static DevelopmentInstalledModsSource PreviewSource() => new(PreviewInstalled);

    private static InstalledModInfo[] CloverPitInstalled() =>
        [new("inscryption", CloverPitModId, FixtureMod(CloverPitModId).LatestRelease!.Version)];

    private static FakeDetector CloverPit(RequiredGameState state) =>
        new(id => id == "cloverpit" ? state : RequiredGameState.Present);

    private static CatalogMod FixtureMod(string modId) => FixtureCatalog.Value.Mods.Single(mod => mod.Id == modId);

    private static string LatestVersion(string modId) => FixtureMod(modId).LatestRelease!.Version.ToString();

    private static CatalogLoadResult Loaded(CatalogTrust trust) =>
        CatalogLoadResult.Loaded(FixtureCatalog.Value, DateTimeOffset.UtcNow, trust);

    private static GameViewModel Game(MainWindowViewModel viewModel, string gameId) =>
        viewModel.Games.Single(game => game.Id == gameId);

    private static CatalogModItemViewModel Row(BrowseModsScreenViewModel browse, string modId) =>
        browse.Mods.Single(row => row.Mod.Id == modId);

    private static DownloadsScreenViewModel ShowDownloads(MainWindowViewModel viewModel)
    {
        viewModel.SelectedPage = viewModel.Pages[2];
        return Assert.IsType<DownloadsScreenViewModel>(viewModel.CurrentScreen);
    }

    /// <summary>Opens Browse, answers the pending catalog request and waits for the rows and their assessment.</summary>
    private static BrowseModsScreenViewModel LoadBrowse(MainWindowViewModel viewModel, ScriptedCatalogService catalog)
    {
        viewModel.SelectedPage = viewModel.Pages[1];
        var browse = Assert.IsType<BrowseModsScreenViewModel>(viewModel.CurrentScreen);
        catalog.Calls[0].Complete(Loaded(CatalogTrust.DevelopmentFixture));
        var expected = FixtureCatalog.Value.Mods.Count;
        WaitUntil(
            () => browse.HasCatalog && !browse.IsLoading && browse.Mods.Count == expected,
            "the catalog is loaded and assessed");
        return browse;
    }

    private static ModDetailsView ShowDetails(Window window, MainWindowViewModel viewModel, CatalogModItemViewModel row)
    {
        row.OpenDetailsCommand.Execute(null);
        ModDetailsView? view = null;
        WaitUntil(
            () => (view = window.GetVisualDescendants().OfType<ModDetailsView>()
                .SingleOrDefault(candidate => ReferenceEquals(candidate.DataContext, viewModel.SelectedMod))) is not null,
            "the mod details are shown");
        return view!;
    }

    private static GameOverviewView ShowOverview(Window window, MainWindowViewModel viewModel, GameViewModel game)
    {
        viewModel.SelectedGame = game;
        GameOverviewView? view = null;
        WaitUntil(
            () => (view = window.GetVisualDescendants().OfType<GameOverviewView>()
                .SingleOrDefault(candidate => ReferenceEquals(candidate.DataContext, viewModel.CurrentScreen))) is not null,
            "the game overview is shown");
        return view!;
    }

    private static ItemsControl? FindItems(Window window, string name) =>
        window.GetVisualDescendants().OfType<ItemsControl>().SingleOrDefault(control => control.Name == name);

    private static T FindByAutomationId<T>(Visual root, string id)
        where T : Control =>
        root.GetVisualDescendants().OfType<T>()
            .Single(control => control.Name == id || AutomationProperties.GetAutomationId(control) == id);

    private static Button DownloadButton(Visual rows, CatalogModItemViewModel row) =>
        rows.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == row.DownloadName);

    private static PendingDownload NextCall(ControlledDownloader downloader)
    {
        PendingDownload? call = null;
        WaitUntil(() => downloader.Calls.TryDequeue(out call), "the downloader is called");
        return call!;
    }

    private static void WaitUntil(Func<bool> condition, string description)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            if (elapsed.Elapsed > WaitTimeout)
            {
                Assert.Fail($"Timed out waiting until {description}.");
            }

            Thread.Sleep(5);
        }
    }

    private sealed class ScriptedCatalogService(CatalogSourceKind kind) : ICatalogService
    {
        public CatalogSourceInfo Source { get; } = new(kind, "catalog.example.test");

        public List<PendingLoad> Calls { get; } = [];

        /// <summary>What the service reports now; null like a service that keeps no loaded result.</summary>
        public CatalogLoadResult? Live { get; set; }

        public CatalogLoadResult? LoadedResult => Live;

        public Task<CatalogLoadResult> LoadAsync(bool refresh, CancellationToken cancellationToken)
        {
            var call = new PendingLoad(refresh);
            Calls.Add(call);
            return call.Task;
        }
    }

    private sealed class PendingLoad(bool refresh)
    {
        private readonly TaskCompletionSource<CatalogLoadResult> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Refresh { get; } = refresh;

        public Task<CatalogLoadResult> Task => _completion.Task;

        public void Complete(CatalogLoadResult result) => _completion.SetResult(result);
    }

    private sealed class ControlledDownloader : IPackageDownloader
    {
        public ConcurrentQueue<PendingDownload> Calls { get; } = new();

        public Task<PackageDownloadResult> DownloadAsync(
            PackageDownloadRequest request,
            IProgress<DownloadProgress>? progress,
            CancellationToken cancellationToken)
        {
            var call = new PendingDownload(request);
            Calls.Enqueue(call);
            return call.Completion.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed record PendingDownload(PackageDownloadRequest Request)
    {
        public TaskCompletionSource<PackageDownloadResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class FakeDetector(Func<string, RequiredGameState> stateOf) : IRequiredGameDetector
    {
        public RequiredGameStatus Check(string gameId)
        {
            var name = gameId switch
            {
                "inscryption" => "Inscryption",
                "cloverpit" => "CloverPit",
                _ => gameId
            };
            return new RequiredGameStatus(gameId, name, stateOf(gameId));
        }
    }

    private sealed class ThrowingDetector : IRequiredGameDetector
    {
        public RequiredGameStatus Check(string gameId) => throw new InvalidOperationException(SecretDetail);
    }

    private sealed class BlockingDetector(ManualResetEventSlim entered, ManualResetEventSlim gate) : IRequiredGameDetector
    {
        public RequiredGameStatus Check(string gameId)
        {
            entered.Set();
            gate.Wait(WaitTimeout, CancellationToken.None);
            return new RequiredGameStatus(gameId, gameId, RequiredGameState.Present);
        }
    }

    private sealed class FixedInstalledMods(InstalledModsSnapshot snapshot) : IInstalledModsSource
    {
        public InstalledModsSnapshot GetSnapshot() => snapshot;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<string> _entries = new();

        public IReadOnlyCollection<string> Entries => _entries;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(" ", pairs.Select(pair => $"{pair.Key}={pair.Value}"))
                : string.Empty;
            _entries.Enqueue($"{formatter(state, exception)} | {values} | {exception}");
        }
    }
}
