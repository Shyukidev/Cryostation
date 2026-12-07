using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Infrastructure.Catalog;
using Launcher.Infrastructure.Downloads;
using Launcher.Infrastructure.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher.Infrastructure.Tests;

public sealed class CatalogServiceCollectionTests
{
    private static readonly Uri RemoteUri = new("https://catalog.example.test/catalog.json");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FixtureModeListsAndDownloadsAPackageWithoutTouchingTheFixtures()
    {
        using var temp = new TemporaryDirectory();
        var fixturesBefore = FileHashes(TestFixtures.FixtureDirectory);
        var options = Options(temp.Path, CatalogSourceConfiguration.DevelopmentFixture(TestFixtures.FixtureDirectory));
        await using var provider = new ServiceCollection().AddLogging().AddLauncherCatalog(options).BuildServiceProvider();

        var result = await provider.GetRequiredService<ICatalogService>().LoadAsync(refresh: false, Token);
        Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
        Assert.Equal(CatalogTrust.DevelopmentFixture, result.Trust);
        var mod = result.Snapshot!.Mods.Single(candidate => candidate.Id == "fixture-sta-sample");
        var request = PackageDownloadRequest.FromRelease(mod.Id, mod.LatestRelease!);

        var queue = provider.GetRequiredService<IDownloadQueue>();
        var finished = new TaskCompletionSource<DownloadSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Changed += (_, change) =>
        {
            if (!change.Item.IsActive)
            {
                finished.TrySetResult(change.Item);
            }
        };
        var queued = queue.Enqueue(request, mod.DisplayName);
        var item = await finished.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);

        Assert.Equal(queued.Id, item.Id);
        Assert.Equal(DownloadState.Completed, item.State);
        Assert.Equal(DownloadFailureKind.None, item.Failure);
        Assert.False(item.FromCache);
        Assert.StartsWith(options.DownloadsDirectory + Path.DirectorySeparatorChar, item.PackagePath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(File.ReadAllBytes(TestFixtures.PackageFile(request)), File.ReadAllBytes(item.PackagePath!));
        Assert.IsType<InMemoryCatalogCache>(provider.GetRequiredService<ICatalogCache>());
        Assert.False(Directory.Exists(options.CatalogCacheRoot));
        Assert.Equal(fixturesBefore, FileHashes(TestFixtures.FixtureDirectory));
    }

    [Fact]
    public async Task RemoteModeCachesUnderAHashOfTheUrlAndCreatesNothingUntilUsed()
    {
        using var temp = new TemporaryDirectory();
        var options = Options(temp.Path, CatalogSourceConfiguration.ForAddress(RemoteUri));
        await using var provider = new ServiceCollection().AddLogging().AddLauncherCatalog(options).BuildServiceProvider();

        var catalog = provider.GetRequiredService<ICatalogService>();
        var cache = Assert.IsType<FileCatalogCache>(provider.GetRequiredService<ICatalogCache>());
        var downloader = provider.GetRequiredService<PackageDownloader>();
        provider.GetRequiredService<IDownloadQueue>();

        Assert.IsType<CatalogService>(catalog);
        Assert.Equal(new CatalogSourceInfo(CatalogSourceKind.Remote, "catalog.example.test"), catalog.Source);
        Assert.Equal(Path.Combine(options.DownloadsDirectory, "packages"), downloader.PackagesDirectory);
        Assert.Equal(Path.Combine(options.DownloadsDirectory, "staging"), downloader.StagingDirectory);
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Path));

        var document = TestFixtures.CatalogBytes();
        cache.Write(new CatalogCacheEntry(
            document, TestFixtures.Sha256(document), TestFixtures.Revision(document), null, DateTimeOffset.UnixEpoch));
        Assert.True(File.Exists(Path.Combine(FileCatalogCache.DirectoryFor(options.CatalogCacheRoot, RemoteUri), FileCatalogCache.EntryFileName)));
    }

    [Fact]
    public async Task ANotConfiguredSourceLoadsNothing()
    {
        using var temp = new TemporaryDirectory();
        var options = Options(temp.Path, CatalogSourceConfiguration.NotConfigured);
        await using var provider = new ServiceCollection().AddLogging().AddLauncherCatalog(options).BuildServiceProvider();

        var result = await provider.GetRequiredService<ICatalogService>().LoadAsync(refresh: true, Token);

        Assert.Same(CatalogLoadResult.NotConfigured, result);
        Assert.IsType<InMemoryCatalogCache>(provider.GetRequiredService<ICatalogCache>());
        Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Path));
    }

    [Fact]
    public async Task RegistersOneDownloaderOneQueueAndTheConfiguredTransferPolicy()
    {
        using var temp = new TemporaryDirectory();
        var http = HttpTransferOptions.Default with { MaxAttempts = 2 };
        var options = new LauncherCatalogOptions
        {
            Source = CatalogSourceConfiguration.DevelopmentFixture(TestFixtures.FixtureDirectory),
            CatalogCacheRoot = Path.Combine(temp.Path, "catalog"),
            DownloadsDirectory = Path.Combine(temp.Path, "downloads"),
            Http = http
        };
        await using var provider = new ServiceCollection().AddLogging().AddLauncherCatalog(options).BuildServiceProvider();

        Assert.Same(provider.GetRequiredService<PackageDownloader>(), provider.GetRequiredService<IPackageDownloader>());
        Assert.Same(provider.GetRequiredService<IDownloadQueue>(), provider.GetRequiredService<IDownloadQueue>());
        var queue = Assert.IsType<DownloadQueue>(provider.GetRequiredService<IDownloadQueue>());
        Assert.Equal(DownloadQueue.DefaultMaxConcurrency, queue.MaxConcurrency);
        Assert.Same(http, provider.GetRequiredService<SecureHttpClient>().Options);
        Assert.Same(options.Source, provider.GetRequiredService<CatalogSourceConfiguration>());
    }

    [Fact]
    public async Task KeepsATimeProviderThatIsAlreadyRegistered()
    {
        using var temp = new TemporaryDirectory();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 2, 8, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection().AddLogging().AddSingleton<TimeProvider>(clock);
        services.AddLauncherCatalog(Options(temp.Path, CatalogSourceConfiguration.DevelopmentFixture(TestFixtures.FixtureDirectory)));
        await using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<ICatalogService>().LoadAsync(refresh: false, Token);

        Assert.Same(clock, provider.GetRequiredService<TimeProvider>());
        Assert.Equal(clock.Now, result.RetrievedAt);
    }

    [Fact]
    public void ValidatesItsArguments()
    {
        var root = Path.GetTempPath();
        var source = CatalogSourceConfiguration.NotConfigured;

        Assert.Throws<ArgumentNullException>(() =>
            CatalogServiceCollectionExtensions.AddLauncherCatalog(null!, Options(root, source)));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddLauncherCatalog(null!));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddLauncherCatalog(
            new LauncherCatalogOptions { Source = null!, CatalogCacheRoot = root, DownloadsDirectory = root }));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddLauncherCatalog(
            new LauncherCatalogOptions { Source = source, CatalogCacheRoot = null!, DownloadsDirectory = root }));
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddLauncherCatalog(
            new LauncherCatalogOptions { Source = source, CatalogCacheRoot = " ", DownloadsDirectory = root }));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddLauncherCatalog(
            new LauncherCatalogOptions { Source = source, CatalogCacheRoot = root, DownloadsDirectory = null! }));
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddLauncherCatalog(
            new LauncherCatalogOptions { Source = source, CatalogCacheRoot = root, DownloadsDirectory = " " }));
    }

    private static LauncherCatalogOptions Options(string root, CatalogSourceConfiguration source) => new()
    {
        Source = source,
        CatalogCacheRoot = Path.Combine(root, "catalog"),
        DownloadsDirectory = Path.Combine(root, "downloads")
    };

    /// <summary>Every file under <paramref name="directory"/> with its SHA-256, in a stable order.</summary>
    private static string[] FileHashes(string directory) =>
    [
        .. Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(path => $"{Path.GetRelativePath(directory, path)} {TestFixtures.Sha256(File.ReadAllBytes(path))}")
            .Order(StringComparer.Ordinal)
    ];
}
