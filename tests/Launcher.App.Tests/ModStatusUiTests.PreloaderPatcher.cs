using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Launcher.App.Controls;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Core.Installations;
using Launcher.Core.Mods;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

/// <summary>
/// ADR 0015 phase 3 on the mod details page: Install and Update first run the advance check, which
/// reads the inspected manifest of the completed download; the confirmation shows the preloader
/// patcher notice only for a package with <c>patchers</c> files, and the count of other unmanaged
/// entries in <c>BepInEx\patchers</c> (O6) only when it is above zero. A refused check shows the
/// installer's reason and the conflicts with their root label instead of a confirmation.
/// </summary>
public sealed partial class ModStatusUiTests
{
    /// <summary>The trust text of ADR 0015, section 9, word for word.</summary>
    internal const string AdrPatcherNotice =
        "This mod includes a preloader patcher. BepInEx runs it before the game's code loads, and it changes that code in "
        + "memory each time the game starts. Game files on disk are not changed. Uninstalling the mod removes it.";

    internal const string CatalogueGameRoot = @"C:\CatalogueGames\Inscryption";

    internal static InstallationResult PatcherCheck(int patcherFiles, int unmanaged) =>
        new(InstallationOutcome.Succeeded, "The installation can proceed.")
        {
            PreloaderPatcherFiles = patcherFiles,
            UnmanagedPatcherEntries = unmanaged
        };

    /// <summary>
    /// A window-less shell with a signed catalog, a completed download of the Inscryption sample and
    /// the given installation service, at a fixed neutral game folder; Browse is loaded and the mod
    /// details are open. <paramref name="show"/>, when given, creates and shows the window first, so
    /// the details view is created as it is in the app.
    /// </summary>
    internal static (MainWindowViewModel ViewModel, ModDetailsViewModel Details) OpenSignedDetails(
        HeldInstallationService installation,
        Action<MainWindowViewModel>? show = null,
        IReadOnlyList<InstalledModInfo>? installed = null)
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
            @"C:\CatalogueData\package.umod");
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        var viewModel = new MainWindowViewModel(
            NullLogger<MainWindowViewModel>.Instance,
            new TestLoggingStatus(),
            new FixedGameLibrarySource(CatalogueGameRoot),
            catalog,
            new CompletedDownloadQueue(download),
            installedMods: new FixedInstalledModsSource(new InstalledModsSnapshot(installed ?? [], IsDevelopmentPreview: false)),
            installation: installation);
        show?.Invoke(viewModel);
        viewModel.SelectedPage = viewModel.Pages[1];
        var browse = Assert.IsType<BrowseModsScreenViewModel>(viewModel.CurrentScreen);
        catalog.Calls[0].Complete(Loaded(CatalogTrust.Signed));
        WaitUntil(() => browse.HasCatalog && !browse.IsLoading, "the signed catalog is loaded");
        Row(browse, InscryptionModId).OpenDetailsCommand.Execute(null);
        var details = Assert.IsType<ModDetailsViewModel>(viewModel.SelectedMod);
        Assert.True(details.CanRequestInstall, details.InstallHelp);
        return (viewModel, details);
    }

    [AvaloniaFact]
    public void APatcherPackageShowsTheTrustNoticeAndTheUnmanagedCountBeforeTheConfirmation()
    {
        var installation = new HeldInstallationService { CheckResult = PatcherCheck(1, 2) };
        Window window = null!;
        var (viewModel, details) = OpenSignedDetails(installation, shell =>
        {
            window = new MainWindow(shell) { Width = 1280, Height = 800 };
            window.Show();
        });
        using var _ = viewModel;
        try
        {
            var view = Assert.IsType<ModDetailsView>(WaitForDetailsView(window, details));
            var notice = FindByAutomationId<InfoBar>(view, "PreloaderPatcherNotice");
            var note = FindByAutomationId<TextBlock>(view, "UnmanagedPatcherNote");
            Assert.False(notice.IsEffectivelyVisible);

            details.RequestInstallCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, installation.CheckCalls);
            Assert.Equal(0, installation.InstallCalls);
            Assert.True(details.ShowInstallConfirmation);
            Assert.True(notice.IsEffectivelyVisible);
            Assert.Equal(AdrPatcherNotice, notice.Message);
            Assert.Equal(AppStrings.PreloaderPatcherNoticeTitle, notice.Title);
            Assert.True(note.IsEffectivelyVisible);
            Assert.Equal(
                "BepInEx\\patchers also contains 2 files that Cryostation does not manage. They run as well and may conflict with this mod.",
                note.Text);

            details.ConfirmInstallCommand.Execute(null);
            Assert.Equal(1, installation.InstallCalls);
            Dispatcher.UIThread.RunJobs();
            Assert.False(notice.IsEffectivelyVisible);
            Assert.False(note.IsEffectivelyVisible);
            installation.Finish(InstallationOutcome.Succeeded);
            WaitUntil(() => !details.IsInstallationBusy, "the installation has ended");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void OneUnmanagedEntryIsNamedInTheSingular()
    {
        var installation = new HeldInstallationService { CheckResult = PatcherCheck(2, 1) };
        var (viewModel, details) = OpenSignedDetails(installation);
        using var _ = viewModel;

        details.RequestInstallCommand.Execute(null);

        Assert.True(details.HasPreloaderPatcherNotice);
        Assert.True(details.HasUnmanagedPatcherNote);
        Assert.Equal(
            "BepInEx\\patchers also contains 1 file that Cryostation does not manage. It runs as well and may conflict with this mod.",
            details.UnmanagedPatcherNoteText);
    }

    [AvaloniaFact]
    public void TheUnmanagedLineIsShownOnlyWhenTheCountIsAboveZero()
    {
        var installation = new HeldInstallationService { CheckResult = PatcherCheck(1, 0) };
        var (viewModel, details) = OpenSignedDetails(installation);
        using var _ = viewModel;

        details.RequestInstallCommand.Execute(null);

        Assert.True(details.ShowInstallConfirmation);
        Assert.True(details.HasPreloaderPatcherNotice);
        Assert.False(details.HasUnmanagedPatcherNote);
        Assert.Equal(string.Empty, details.UnmanagedPatcherNoteText);
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(3)]
    public void APackageWithoutPatcherFilesShowsNoNoticeAndNoUnmanagedLine(int unmanaged)
    {
        var installation = new HeldInstallationService { CheckResult = PatcherCheck(0, unmanaged) };
        var (viewModel, details) = OpenSignedDetails(installation);
        using var _ = viewModel;

        details.RequestInstallCommand.Execute(null);

        Assert.True(details.ShowInstallConfirmation);
        Assert.False(details.HasPreloaderPatcherNotice);
        Assert.False(details.HasUnmanagedPatcherNote);
    }

    [AvaloniaFact]
    public void ARefusedCheckShowsTheConflictsWithTheirRootAndOpensNoConfirmation()
    {
        var installation = new HeldInstallationService
        {
            CheckResult = new InstallationResult(
                InstallationOutcome.Conflict,
                "The operation would affect files that the launcher cannot prove it owns. Nothing was changed.",
                null,
                [
                    new InstallationConflict("patchers/Other/Sample.Preloader.dll", InstallationConflictKind.DuplicatePatcherElsewhere, null, null, InstallationPathBase.BepInEx),
                    new InstallationConflict("patchers/fixture-inscryption-sample", InstallationConflictKind.UnmanagedPatcherFolder, null, null, InstallationPathBase.BepInEx),
                    new InstallationConflict("patchers/Readme.dll", InstallationConflictKind.UnmanagedFile)
                ])
            {
                PreloaderPatcherFiles = 1
            }
        };
        var (viewModel, details) = OpenSignedDetails(installation);
        using var _ = viewModel;

        details.RequestInstallCommand.Execute(null);

        Assert.False(details.IsConfirmingInstall);
        Assert.False(details.HasPreloaderPatcherNotice);
        details.ConfirmInstallCommand.Execute(null);
        Assert.Equal(0, installation.InstallCalls);
        Assert.Equal(StatusTone.Warning, details.InstallationResultTone);
        Assert.Equal(
            "The operation would affect files that the launcher cannot prove it owns. Nothing was changed. "
            + "BepInEx\\patchers already has a folder for this mod that Cryostation did not create. Remove the earlier copy of the mod first. "
            + "BepInEx\\patchers already contains a file with the same name as this mod's preloader patcher, and BepInEx would load both. Give the other copy an extension that does not start with \"dll\" (for example .old), or move it out of BepInEx\\patchers.",
            details.InstallationResultText);
        // Each row names its root in its own element: "Preloader patcher:" below BepInEx, "Plugin:" for
        // a plugin folder, also one that is called "patchers". The path itself is isolated (q78, L3).
        Assert.Equal(
            [
                ("Preloader patcher:", "\u2066patchers/Other/Sample.Preloader.dll\u2069", AppStrings.ConflictKindDuplicatePatcherElsewhere),
                ("Preloader patcher:", "\u2066patchers/fixture-inscryption-sample\u2069", AppStrings.ConflictKindUnmanagedPatcherFolder),
                ("Plugin:", "\u2066patchers/Readme.dll\u2069", AppStrings.ConflictKindUnmanagedFile)
            ],
            details.InstallationConflicts.Select(row => (row.RootLabel, row.Path, row.StateText)));
        // Install can be asked for again once the folder is cleaned up.
        Assert.True(details.CanRequestInstall);
    }

    [AvaloniaFact]
    public void TheVersionFloorRefusalIsShownInsteadOfAConfirmation()
    {
        const string Floor = "This mod needs BepInEx 5.4.21 or newer for its preloader patcher.";
        var installation = new HeldInstallationService { CheckResult = new InstallationResult(InstallationOutcome.Rejected, Floor) };
        var (viewModel, details) = OpenSignedDetails(installation);
        using var _ = viewModel;

        details.RequestInstallCommand.Execute(null);

        Assert.False(details.IsConfirmingInstall);
        Assert.False(details.HasPreloaderPatcherNotice);
        Assert.Equal(Floor, details.InstallationResultText);
        Assert.Equal(StatusTone.Danger, details.InstallationResultTone);
        Assert.False(details.HasInstallationConflicts);
    }

    [AvaloniaFact]
    public void WhileTheCheckRunsNothingCanBeConfirmedAndCancelDropsItsAnswer()
    {
        var gate = new TaskCompletionSource();
        var installation = new HeldInstallationService { CheckResult = PatcherCheck(1, 0), CheckGate = gate };
        var (viewModel, details) = OpenSignedDetails(installation);
        using var _ = viewModel;

        details.RequestInstallCommand.Execute(null);

        Assert.True(details.IsCheckingInstall);
        Assert.True(details.IsInstallRequestOpen);
        Assert.True(details.ShowCancelInstall);
        Assert.False(details.CanRequestInstall);
        Assert.False(details.ShowInstallConfirmation);
        details.ConfirmInstallCommand.Execute(null);
        Assert.Equal(0, installation.InstallCalls);

        details.CancelInstallCommand.Execute(null);
        Assert.False(details.IsCheckingInstall);
        gate.SetResult();
        Dispatcher.UIThread.RunJobs();
        Assert.False(details.IsConfirmingInstall);
        Assert.False(details.HasPreloaderPatcherNotice);
        Assert.True(details.CanRequestInstall);

        // A new request checks again and only then confirms.
        installation.CheckGate = null;
        details.RequestInstallCommand.Execute(null);
        Assert.Equal(2, installation.CheckCalls);
        Assert.True(details.HasPreloaderPatcherNotice);
    }

    [AvaloniaFact]
    public void AConflictPathWithBidirectionalControlsIsShownEscaped()
    {
        var installation = new HeldInstallationService
        {
            CheckResult = new InstallationResult(
                InstallationOutcome.Conflict,
                "Conflict.",
                null,
                [new InstallationConflict("patchers/evil\u202Elld.exe/Sample.Preloader.dll", InstallationConflictKind.DuplicatePatcherElsewhere, null, null, InstallationPathBase.BepInEx)])
        };
        var (viewModel, details) = OpenSignedDetails(installation);
        using var _ = viewModel;

        details.RequestInstallCommand.Execute(null);

        var row = Assert.Single(details.InstallationConflicts);
        Assert.Equal("Preloader patcher:", row.RootLabel);
        Assert.Equal("\u2066patchers/evil<U+202E>lld.exe/Sample.Preloader.dll\u2069", row.Path);
        Assert.DoesNotContain('\u202E', row.Path);
    }

    // ---- q78 review fixes ----

    private const string CheckedSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    /// <summary>
    /// q78, info item a, App half: Confirm sends the hash of the package the check read and whether
    /// the confirmation showed the preloader patcher notice, so the service can refuse anything else.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public void ConfirmSendsTheCheckedPackageAndWhetherThePatcherNoticeWasShown(int patcherFiles, bool acknowledged)
    {
        var installation = new HeldInstallationService
        {
            CheckResult = PatcherCheck(patcherFiles, 0) with { CheckedPackageSha256 = CheckedSha256 }
        };
        var (viewModel, details) = OpenSignedDetails(installation);
        using var _ = viewModel;

        details.RequestInstallCommand.Execute(null);
        Assert.Equal(acknowledged, details.HasPreloaderPatcherNotice);
        details.ConfirmInstallCommand.Execute(null);

        var command = Assert.IsType<ModInstallCommand>(installation.LastInstallCommand);
        Assert.Equal(CheckedSha256, command.AcknowledgedPackageSha256);
        Assert.Equal(acknowledged, command.AcknowledgedPreloaderPatchers);
        installation.Finish(InstallationOutcome.Succeeded);
        WaitUntil(() => !details.IsInstallationBusy, "the installation has ended");
    }

    /// <summary>
    /// q78, info item c: the installed release (1.0.0) has no preloader patcher, the newer one has.
    /// The update's check reports it, so the update confirmation shows the notice like an install.
    /// </summary>
    [AvaloniaFact]
    public void AnUpdateToAReleaseThatAddsAPreloaderPatcherShowsTheNotice()
    {
        var installation = new HeldInstallationService { CheckResult = PatcherCheck(1, 0) with { CheckedPackageSha256 = CheckedSha256 } };
        var (viewModel, details) = OpenSignedDetails(
            installation,
            installed: [new InstalledModInfo("inscryption", InscryptionModId, SemanticVersion.Parse("1.0.0"))]);
        using var _ = viewModel;
        Assert.True(details.IsUpdateAvailable);
        Assert.False(details.HasPreloaderPatcherNotice);

        details.RequestInstallCommand.Execute(null);

        Assert.True(details.ShowInstallConfirmation);
        Assert.Equal(AppStrings.ModConfirmUpdate, details.ConfirmInstallText);
        Assert.True(details.HasPreloaderPatcherNotice);
        Assert.Equal(AdrPatcherNotice, details.PreloaderPatcherNoticeText);
        details.ConfirmInstallCommand.Execute(null);
        Assert.True(installation.LastInstallCommand!.AcknowledgedPreloaderPatchers);
        installation.Finish(InstallationOutcome.Succeeded);
        WaitUntil(() => !details.IsInstallationBusy, "the update has ended");
    }

    /// <summary>q78, info item d: after a successful install or update the O6 count is repeated, only when above zero.</summary>
    [AvaloniaTheory]
    [InlineData(3, " BepInEx\\patchers still contains 3 files that Cryostation does not manage. They run together with this mod.")]
    [InlineData(1, " BepInEx\\patchers still contains 1 file that Cryostation does not manage. It runs together with this mod.")]
    [InlineData(0, "")]
    public void TheSuccessMessageRepeatsTheUnmanagedPatcherCount(int unmanaged, string reminder)
    {
        var installation = new HeldInstallationService { CheckResult = PatcherCheck(1, unmanaged) with { CheckedPackageSha256 = CheckedSha256 } };
        var (viewModel, details) = OpenSignedDetails(installation);
        using var _ = viewModel;
        details.RequestInstallCommand.Execute(null);
        details.ConfirmInstallCommand.Execute(null);

        installation.Finish(new InstallationResult(InstallationOutcome.Succeeded, "The mod was installed.") { UnmanagedPatcherEntries = unmanaged });
        WaitUntil(() => !details.IsInstallationBusy, "the installation has ended");

        Assert.Equal("The mod was installed." + reminder, details.InstallationResultText);
        Assert.Equal(StatusTone.Success, details.InstallationResultTone);
    }

    [AvaloniaFact]
    public void AFailedInstallationDoesNotRepeatTheUnmanagedPatcherCount()
    {
        var installation = new HeldInstallationService { CheckResult = PatcherCheck(1, 2) with { CheckedPackageSha256 = CheckedSha256 } };
        var (viewModel, details) = OpenSignedDetails(installation);
        using var _ = viewModel;
        details.RequestInstallCommand.Execute(null);
        details.ConfirmInstallCommand.Execute(null);

        installation.Finish(new InstallationResult(InstallationOutcome.RolledBack, "Rolled back.") { UnmanagedPatcherEntries = 2 });
        WaitUntil(() => !details.IsInstallationBusy, "the installation has ended");

        Assert.Equal("Rolled back.", details.InstallationResultText);
    }

    private static ModDetailsView? WaitForDetailsView(Window window, ModDetailsViewModel details)
    {
        ModDetailsView? view = null;
        WaitUntil(
            () => (view = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<ModDetailsView>()
                .SingleOrDefault(candidate => ReferenceEquals(candidate.DataContext, details))) is not null,
            "the mod details are shown");
        return view;
    }
}
