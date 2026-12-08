using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Launcher.App.Library;
using Launcher.App.Resources;
using Launcher.App.ViewModels;
using Launcher.App.Views;
using Launcher.Catalog;
using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Infrastructure.Catalog;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.App.Tests;

public sealed class CatalogUiTests
{
    private static readonly string FixtureDirectory = Path.Combine(AppContext.BaseDirectory, "fixtures", "development");
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);
    private static readonly Lazy<CatalogSnapshot> FixtureCatalog = new(() =>
        CatalogDocumentReader.Read(File.ReadAllBytes(Path.Combine(FixtureDirectory, "catalog.json"))));

    [AvaloniaFact]
    public void WithoutACatalogSourceBrowseSaysSoAndDownloadsStayEmpty()
    {
        using var viewModel = CreateViewModel(catalog: null, downloads: null);

        viewModel.SelectedPage = viewModel.Pages[1];
        var browse = Assert.IsType<BrowseModsScreenViewModel>(viewModel.CurrentScreen);
        Assert.True(browse.IsNotConfigured);
        Assert.False(browse.IsLoading);
        Assert.False(browse.HasCatalog);
        Assert.False(browse.ShowFailure);
        Assert.Empty(browse.Mods);

        viewModel.SelectedPage = viewModel.Pages[2];
        Assert.False(Assert.IsType<DownloadsScreenViewModel>(viewModel.CurrentScreen).HasItems);
    }

    [AvaloniaFact]
    public void BrowseLoadsTheCatalogWhenFirstShownAndOnlyRefreshLoadsItAgain()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(catalog, downloads: null);
        Assert.Empty(catalog.Calls);

        viewModel.SelectedPage = viewModel.Pages[1];
        var browse = Assert.IsType<BrowseModsScreenViewModel>(viewModel.CurrentScreen);
        var first = Assert.Single(catalog.Calls);
        Assert.False(first.Refresh);
        Assert.True(browse.ShowLoading);
        browse.RefreshCommand.Execute(null);
        Assert.Single(catalog.Calls);

        first.Complete(Loaded(CatalogTrust.DevelopmentFixture));
        WaitUntil(() => browse.HasCatalog && !browse.IsLoading, "the catalog is shown");
        Assert.Equal(FixtureCatalog.Value.Mods.Count, browse.Mods.Count);
        Assert.True(browse.IsFixture);
        Assert.False(browse.IsUnsigned);
        Assert.False(browse.ShowLoading);
        Assert.False(browse.ShowFailure);

        viewModel.SelectedPage = viewModel.Pages[0];
        viewModel.SelectedPage = viewModel.Pages[1];
        Assert.Single(catalog.Calls);

        browse.RefreshCommand.Execute(null);
        Assert.Equal(2, catalog.Calls.Count);
        Assert.True(catalog.Calls[1].Refresh);
        Assert.True(browse.ShowRefreshing);
        Assert.True(browse.HasCatalog);
        catalog.Calls[1].Complete(Loaded(CatalogTrust.DevelopmentFixture));
        WaitUntil(() => !browse.IsLoading, "the refresh finishes");
        Assert.False(browse.ShowRefreshing);
    }

    [AvaloniaTheory]
    [InlineData(1280)]
    [InlineData(900)]
    [InlineData(760)]
    public void BrowseModActionsStayInsideThePanelAtNarrowWindowWidths(double width)
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(catalog, downloads: null);
        var window = new MainWindow(viewModel) { Width = width, Height = 720 };
        window.Show();
        try
        {
            viewModel.SelectedPage = viewModel.Pages[1];
            var browse = Assert.IsType<BrowseModsScreenViewModel>(viewModel.CurrentScreen);
            catalog.Calls[0].Complete(Loaded(CatalogTrust.DevelopmentFixture));
            WaitUntil(() => browse.HasCatalog, "the fixture catalog is shown");

            var modRows = Assert.IsType<ItemsControl>(FindItems(window, "ModRows"));
            var panel = modRows.GetVisualAncestors().OfType<Border>()
                .First(border => border.Classes.Contains("panel"));
            var actions = modRows.GetVisualDescendants().OfType<Button>()
                .Where(button =>
                {
                    var name = AutomationProperties.GetName(button) ?? string.Empty;
                    return name.StartsWith("Download ", StringComparison.Ordinal)
                        || name.StartsWith("Show details for ", StringComparison.Ordinal);
                })
                .ToArray();

            Assert.NotEmpty(actions);
            Assert.All(actions, button =>
            {
                var right = button.TranslatePoint(new Point(button.Bounds.Width, 0), panel);
                Assert.True(right.HasValue);
                var rightPoint = right.GetValueOrDefault();
                Assert.True(
                    rightPoint.X <= panel.Bounds.Width,
                    $"{AutomationProperties.GetName(button)} overflows the mod panel at {width} px.");
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void AFailedLoadOffersTryAgainAndAKeptCatalogSaysWhyItIsOld()
    {
        var catalog = new ScriptedCatalogService(CatalogSourceKind.Remote);
        using var viewModel = CreateViewModel(catalog, downloads: null);
        viewModel.SelectedPage = viewModel.Pages[1];
        var browse = Assert.IsType<BrowseModsScreenViewModel>(viewModel.CurrentScreen);

        catalog.Calls[0].Complete(CatalogLoadResult.Failed(CatalogFailureKind.Network, CatalogTrust.Unsigned));
        WaitUntil(() => browse.ShowFailure, "the failure is shown");
        Assert.Equal(AppStrings.CatalogFailedNetwork, browse.FailureText);
        Assert.False(browse.HasCatalog);
        Assert.Empty(browse.Mods);

        browse.RefreshCommand.Execute(null);
        Assert.True(catalog.Calls[1].Refresh);
        Assert.True(browse.ShowLoading);
        Assert.False(browse.ShowFailure);
        var retrievedAt = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero);
        catalog.Calls[1].Complete(CatalogLoadResult.CachedAfterFailure(
            FixtureCatalog.Value, retrievedAt, CatalogFailureKind.Timeout, CatalogTrust.Unsigned));
        WaitUntil(() => browse.HasCatalog, "the kept catalog is shown");
        Assert.True(browse.IsCachedAfterFailure);
        Assert.True(browse.IsUnsigned);
        Assert.False(browse.IsFixture);
        Assert.False(browse.ShowFailure);
        Assert.StartsWith(AppStrings.CatalogFailedTimeout, browse.CachedMessage, StringComparison.Ordinal);

        browse.RefreshCommand.Execute(null);
        catalog.Calls[2].Fail(new InvalidOperationException("The catalog service broke its contract."));
        WaitUntil(() => browse.ShowFailure, "the unexpected failure is shown");
        Assert.Equal(AppStrings.CatalogFailedUnexpected, browse.FailureText);
    }

    [AvaloniaFact]
    public void DownloadRowsFollowTheQueueThroughProgressFailureRetryCancellationAndRemoval()
    {
        var downloader = new ControlledDownloader();
        using var queue = new DownloadQueue(downloader);
        var catalog = new ScriptedCatalogService(CatalogSourceKind.DevelopmentFixture);
        using var viewModel = CreateViewModel(catalog, queue);
        viewModel.SelectedPage = viewModel.Pages[2];
        var downloads = Assert.IsType<DownloadsScreenViewModel>(viewModel.CurrentScreen);
        viewModel.SelectedPage = viewModel.Pages[1];
        var browse = Assert.IsType<BrowseModsScreenViewModel>(viewModel.CurrentScreen);
        catalog.Calls[0].Complete(Loaded(CatalogTrust.DevelopmentFixture));
        WaitUntil(() => browse.HasCatalog, "the catalog is shown");

        var unreleased = browse.Mods.Single(item => item.Mod.Id == "fixture-unreleased");
        Assert.False(unreleased.HasRelease);
        Assert.False(unreleased.CanDownload);

        var mod = browse.Mods.Single(item => item.Mod.Id == "fixture-inscryption-sample");
        Assert.True(mod.CanDownload);
        Assert.Equal(AppStrings.ModDownload, mod.DownloadText);
        mod.DownloadCommand.Execute(null);
        var row = Assert.Single(downloads.Items);
        Assert.True(downloads.HasItems);
        Assert.Equal(mod.Title, row.Title);
        Assert.Equal("Inscryption", row.GameTitle);
        Assert.True(row.CanCancel);
        Assert.False(row.CanRemove);
        Assert.False(mod.CanDownload);

        var call = NextCall(downloader);
        Assert.Equal(mod.Mod.Id, call.Request.ModId);
        var size = call.Request.PackageSizeBytes;
        call.Progress!.Report(new DownloadProgress(DownloadStage.Downloading, size / 2, size));
        WaitUntil(() => row.ProgressPercent > 0, "progress is shown");
        Assert.True(row.ShowProgress);
        Assert.False(row.IsIndeterminate);
        Assert.Equal(100.0 * (size / 2) / size, row.ProgressPercent, precision: 3);
        Assert.Equal(AppStrings.DownloadDownloading, row.StatusText);

        call.Completion.SetResult(PackageDownloadResult.Fail(DownloadFailureKind.HashMismatch));
        WaitUntil(() => row.State == DownloadState.Failed, "the failure is shown");
        Assert.Equal(AppStrings.DownloadFailedHashMismatch, row.FailureText);
        Assert.Equal(StatusTone.Danger, row.Tone);
        Assert.True(row.CanRetry);
        Assert.True(row.CanRemove);
        Assert.True(mod.CanDownload);
        Assert.Equal(AppStrings.ModRetryDownload, mod.DownloadText);
        Assert.Equal(row.FailureText, mod.DownloadFailureText);

        row.RetryCommand.Execute(null);
        var packagePath = Path.Combine(Path.GetTempPath(), "never-written.umod");
        NextCall(downloader).Completion.SetResult(PackageDownloadResult.Success(packagePath, fromCache: false));
        WaitUntil(() => row.State == DownloadState.Completed, "the retried download completes");
        Assert.Same(row, Assert.Single(downloads.Items));
        Assert.Equal(packagePath, row.PackagePath);
        Assert.False(row.HasFailure);
        Assert.Equal(StatusTone.Success, row.Tone);
        Assert.False(mod.CanDownload);
        Assert.Equal(AppStrings.DownloadCompleted, mod.DownloadText);
        Assert.Equal(AppStrings.ModDownloadedHelp, mod.DownloadHelp);

        var library = browse.Mods.Single(item => item.Mod.Id == "fixture-skul-library");
        library.DownloadCommand.Execute(null);
        var libraryRow = downloads.Items.Single(item => item.Request.ModId == library.Mod.Id);
        NextCall(downloader);
        libraryRow.CancelCommand.Execute(null);
        WaitUntil(() => libraryRow.State == DownloadState.Cancelled, "the download is cancelled");
        Assert.Equal(AppStrings.DownloadCancelled, libraryRow.StatusText);
        Assert.False(libraryRow.HasFailure);
        Assert.True(libraryRow.CanRetry);
        Assert.Equal(AppStrings.ModRetryDownload, library.DownloadText);

        row.RemoveCommand.Execute(null);
        libraryRow.RemoveCommand.Execute(null);
        WaitUntil(() => !downloads.HasItems, "both rows are removed");
        Assert.True(mod.CanDownload);
        Assert.Equal(AppStrings.ModDownload, mod.DownloadText);
        Assert.False(File.Exists(packagePath));
    }

    [AvaloniaFact]
    public void TheComposedLauncherDownloadsFixturePackagesOnlyIntoItsDataFolder()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "uml-app-tests-" + Guid.NewGuid().ToString("N"));
        var fixturesBefore = FileHashes(FixtureDirectory);
        var options = new LauncherCatalogOptions
        {
            Source = CatalogSourceConfiguration.DevelopmentFixture(FixtureDirectory),
            CatalogCacheRoot = Path.Combine(dataRoot, "catalog"),
            DownloadsDirectory = Path.Combine(dataRoot, "downloads")
        };
        try
        {
            using (var services = AppComposition.Create(null, ":memory:", enableSteamDiscovery: false, catalog: options))
            {
                var window = services.GetRequiredService<MainWindow>();
                window.Show();
                try
                {
                    var viewModel = Assert.IsType<MainWindowViewModel>(window.DataContext);
                    viewModel.SelectedPage = viewModel.Pages[1];
                    var browse = Assert.IsType<BrowseModsScreenViewModel>(viewModel.CurrentScreen);
                    WaitUntil(() => browse.HasCatalog, "the fixture catalog is shown");
                    Assert.True(browse.IsFixture);
                    WaitUntil(() => FindItems(window, "ModRows") is { ItemCount: 10, IsEffectivelyVisible: true }, "ten mod rows are shown");

                    string[] modIds =
                    [
                        "fixture-inscryption-sample",
                        "fixture-bad-checksum",
                        "fixture-bad-manifest",
                        "fixture-missing-package",
                        "cryostation-sample-mod"
                    ];
                    foreach (var modId in modIds)
                    {
                        browse.Mods.Single(item => item.Mod.Id == modId).DownloadCommand.Execute(null);
                    }

                    viewModel.SelectedPage = viewModel.Pages[2];
                    var downloads = Assert.IsType<DownloadsScreenViewModel>(viewModel.CurrentScreen);
                    WaitUntil(() => downloads.Items.Count == modIds.Length && downloads.Items.All(item => !item.CanCancel), "every download finishes");
                    WaitUntil(() => FindItems(window, "DownloadRows") is { ItemCount: 5, IsEffectivelyVisible: true }, "five download rows are shown");

                    var completed = Row(downloads, "fixture-inscryption-sample");
                    Assert.Equal(DownloadState.Completed, completed.State);
                    Assert.StartsWith(options.DownloadsDirectory + Path.DirectorySeparatorChar, completed.PackagePath, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal(completed.Request.PackageSha256, Sha256(completed.PackagePath!), ignoreCase: true);
                    Assert.Equal(DownloadFailureKind.HashMismatch, Row(downloads, "fixture-bad-checksum").Failure);
                    Assert.Equal(DownloadFailureKind.InvalidPackage, Row(downloads, "fixture-bad-manifest").Failure);
                    Assert.Equal(DownloadFailureKind.HttpStatus, Row(downloads, "fixture-missing-package").Failure);
                    var sample = Row(downloads, "cryostation-sample-mod");
                    Assert.Equal(DownloadState.Completed, sample.State);
                    Assert.StartsWith(options.DownloadsDirectory + Path.DirectorySeparatorChar, sample.PackagePath, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal(sample.Request.PackageSha256, Sha256(sample.PackagePath!), ignoreCase: true);
                }
                finally
                {
                    window.Close();
                }
            }

            Assert.Equal(fixturesBefore, FileHashes(FixtureDirectory));
            Assert.False(Directory.Exists(options.CatalogCacheRoot));
            var written = Directory.EnumerateFiles(dataRoot, "*", SearchOption.AllDirectories).ToArray();
            Assert.NotEmpty(written);
            Assert.All(written, path =>
                Assert.StartsWith(options.DownloadsDirectory + Path.DirectorySeparatorChar, path, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(dataRoot))
            {
                Directory.Delete(dataRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void EveryFailureStateAndCompatibilityHasItsOwnText()
    {
        var catalogFailures = Enum.GetValues<CatalogFailureKind>()
            .Where(kind => kind != CatalogFailureKind.None)
            .Select(CatalogTexts.CatalogFailureText)
            .ToArray();
        Assert.DoesNotContain(AppStrings.CatalogFailedUnexpected, catalogFailures);
        AssertDistinctText(catalogFailures);

        var downloadFailures = Enum.GetValues<DownloadFailureKind>()
            .Where(kind => kind is not (DownloadFailureKind.None or DownloadFailureKind.Unexpected))
            .Select(CatalogTexts.DownloadFailureText)
            .ToArray();
        Assert.DoesNotContain(AppStrings.DownloadFailedUnexpected, downloadFailures);
        AssertDistinctText(downloadFailures);

        AssertDistinctText(Enum.GetValues<DownloadState>().Select(CatalogTexts.DownloadStateText).ToArray());
        AssertDistinctText(Enum.GetValues<CompatibilityStatus>().Select(CatalogTexts.CompatibilityText).ToArray());
    }

    [Fact]
    public void TheStorageFailureTellsTheUserHowToRecoverWithoutRevealingAPath()
    {
        var text = CatalogTexts.CatalogFailureText(CatalogFailureKind.Storage);

        Assert.Equal(AppStrings.CatalogFailedStorage, text);
        // A transient cause (another window holds the lock) and a lasting one (a damaged record) both need a step.
        Assert.Contains("close it and try again", text, StringComparison.Ordinal);
        Assert.Contains(@"catalog\signed-revisions", text, StringComparison.Ordinal);
        // Only the one damaged record named in the log is moved aside and kept, never deleted (review I2, L4) and
        // never the whole folder (security review 2026-12-08, L2: the folder holds the record that retires a key).
        Assert.Contains("the log names its signing key", text, StringComparison.Ordinal);
        Assert.Contains(@"move only that one file, catalog\signed-revisions\<key ID>.json, out of its data folder, keeping it as a backup", text, StringComparison.Ordinal);
        Assert.Contains(@"Never move the whole catalog\signed-revisions folder", text, StringComparison.Ordinal);
        Assert.DoesNotContain(@"move the catalog\signed-revisions folder", text, StringComparison.Ordinal);
        Assert.DoesNotContain("delete", text, StringComparison.OrdinalIgnoreCase);
        // Moving a record lowers the rollback protection until a current catalog is loaded, so only while online,
        // and a record the log says to keep (one that retires a key) must stay.
        Assert.Contains("accept an older catalog signed with that key", text, StringComparison.Ordinal);
        Assert.Contains("keep a record the log says to keep", text, StringComparison.Ordinal);
        Assert.Contains("signing key it had retired", text, StringComparison.Ordinal);
        Assert.Contains("only while you are online", text, StringComparison.Ordinal);
        Assert.Contains("log", text, StringComparison.Ordinal);
        // Follow-up review, L2: a record that cannot be read (a folder in its place, access denied) is not damaged and
        // needs its own way out: remove the folder or fix the permissions; moving it aside is safe once a catalog
        // signed with that key was shown, because its cached copy re-creates the record.
        Assert.Contains("If the log says the record could not be read", text, StringComparison.Ordinal);
        Assert.Contains("if a folder is in the record's place, remove that folder", text, StringComparison.Ordinal);
        Assert.Contains("give your Windows account permission to read the file again", text, StringComparison.Ordinal);
        Assert.Contains("If the log says the record is damaged", text, StringComparison.Ordinal);
        Assert.Contains(
            "A record that cannot be read may be moved aside once Cryostation has shown a catalog signed with that record's key, because the cached copy of that catalog re-creates the record and keeps the retired key retired",
            text,
            StringComparison.Ordinal);
        // Only the folder inside the data folder is named, never a user-specific location.
        Assert.DoesNotContain(@":\", text, StringComparison.Ordinal);
        Assert.DoesNotContain("AppData", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Users", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRetiredKeyFailureNamesNoPathAndPointsToTheReleaseNotice()
    {
        var text = CatalogTexts.CatalogFailureText(CatalogFailureKind.SigningKeyRetired);

        Assert.Equal(AppStrings.CatalogFailedSigningKeyRetired, text);
        Assert.Contains("rejected", text, StringComparison.Ordinal);
        Assert.Contains("security notice", text, StringComparison.Ordinal);
        Assert.DoesNotContain(@"\", text, StringComparison.Ordinal);
        Assert.DoesNotContain("cryostation-", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(2048, "2 KB")]
    [InlineData(3L * 1024 * 1024, "3 MB")]
    [InlineData(5L * 1024 * 1024 * 1024, "5 GB")]
    public void SizesUseBinaryUnits(long bytes, string expected)
    {
        Assert.Equal(expected, CatalogTexts.Size(bytes));
    }

    private static MainWindowViewModel CreateViewModel(ICatalogService? catalog, IDownloadQueue? downloads) =>
        new(NullLogger<MainWindowViewModel>.Instance, new TestLoggingStatus(), new PreviewGameLibrarySource(), catalog, downloads);

    private static CatalogLoadResult Loaded(CatalogTrust trust) =>
        CatalogLoadResult.Loaded(FixtureCatalog.Value, DateTimeOffset.UtcNow, trust);

    private static PendingDownload NextCall(ControlledDownloader downloader)
    {
        PendingDownload? call = null;
        WaitUntil(() => downloader.Calls.TryDequeue(out call), "the downloader is called");
        return call!;
    }

    private static DownloadItemViewModel Row(DownloadsScreenViewModel downloads, string modId) =>
        downloads.Items.Single(item => item.Request.ModId == modId);

    private static ItemsControl? FindItems(Window window, string name) =>
        window.GetVisualDescendants().OfType<ItemsControl>().SingleOrDefault(control => control.Name == name);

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

    private static void AssertDistinctText(string[] texts)
    {
        Assert.All(texts, text => Assert.False(string.IsNullOrWhiteSpace(text)));
        Assert.Equal(texts.Length, texts.Distinct(StringComparer.Ordinal).Count());
    }

    private static string[] FileHashes(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(directory, path) + ":" + Sha256(path))
            .ToArray();

    private static string Sha256(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private sealed class ScriptedCatalogService(CatalogSourceKind kind) : ICatalogService
    {
        public CatalogSourceInfo Source { get; } = new(kind, "catalog.example.test");

        public List<PendingLoad> Calls { get; } = [];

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

        public void Fail(Exception exception) => _completion.SetException(exception);
    }

    private sealed class ControlledDownloader : IPackageDownloader
    {
        public ConcurrentQueue<PendingDownload> Calls { get; } = new();

        public Task<PackageDownloadResult> DownloadAsync(
            PackageDownloadRequest request,
            IProgress<DownloadProgress>? progress,
            CancellationToken cancellationToken)
        {
            var call = new PendingDownload(request, progress);
            Calls.Enqueue(call);
            return call.Completion.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed record PendingDownload(PackageDownloadRequest Request, IProgress<DownloadProgress>? Progress)
    {
        public TaskCompletionSource<PackageDownloadResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
