using Launcher.Catalog;
using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Infrastructure.Downloads;
using Launcher.Infrastructure.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Catalog;

public sealed class LauncherCatalogOptions
{
    public required CatalogSourceConfiguration Source { get; init; }

    /// <summary>Holds one hashed subdirectory per remote catalog URL.</summary>
    public required string CatalogCacheRoot { get; init; }

    public required string DownloadsDirectory { get; init; }

    public HttpTransferOptions Http { get; init; } = HttpTransferOptions.Default;
}

public static class CatalogServiceCollectionExtensions
{
    /// <summary>
    /// Registers the catalog, the package downloader, and the download queue. A development
    /// fixture source serves every request from its directory and keeps the catalog cache in
    /// memory, so fixture mode never uses the network or persists catalog state.
    /// </summary>
    public static IServiceCollection AddLauncherCatalog(this IServiceCollection services, LauncherCatalogOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Source);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.CatalogCacheRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.DownloadsDirectory);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options.Source);
        services.AddSingleton(provider => new SecureHttpClient(
            CreateHandler(options),
            options.Http,
            provider.GetRequiredService<ILogger<SecureHttpClient>>(),
            provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton(_ => CreateCache(options));
        services.AddSingleton(_ => CreateRevisionStore(options));
        services.AddSingleton<ICatalogService>(provider => new CatalogService(
            options.Source,
            provider.GetRequiredService<SecureHttpClient>(),
            provider.GetRequiredService<ICatalogCache>(),
            provider.GetRequiredService<ILogger<CatalogService>>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ICatalogRevisionStore>()));
        services.AddSingleton(_ => new UmodPackageInspector());
        services.AddSingleton(provider => new PackageDownloader(
            options.DownloadsDirectory,
            provider.GetRequiredService<SecureHttpClient>(),
            provider.GetRequiredService<UmodPackageInspector>(),
            provider.GetRequiredService<ILogger<PackageDownloader>>(),
            provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IPackageDownloader>(provider => provider.GetRequiredService<PackageDownloader>());
        services.AddSingleton<IDownloadQueue>(provider => new DownloadQueue(provider.GetRequiredService<IPackageDownloader>()));
        return services;
    }

    private static HttpMessageHandler CreateHandler(LauncherCatalogOptions options) =>
        options.Source.FixtureDirectory is { } fixtures
            ? new FixtureCatalogHandler(fixtures)
            : SecureHttpClient.CreateHandler(options.Http);

    /// <summary>
    /// A remote source keeps its signed-revision records in the catalog cache root, shared by every
    /// catalog URL of the data folder; the development fixture keeps them in memory like its cache.
    /// </summary>
    private static ICatalogRevisionStore CreateRevisionStore(LauncherCatalogOptions options) =>
        options.Source.Kind == CatalogSourceKind.Remote
            ? new FileCatalogRevisionStore(options.CatalogCacheRoot)
            : new InMemoryCatalogRevisionStore();

    private static ICatalogCache CreateCache(LauncherCatalogOptions options) =>
        options.Source is { Kind: CatalogSourceKind.Remote, CatalogUri: { } catalogUri }
            ? new FileCatalogCache(FileCatalogCache.DirectoryFor(options.CatalogCacheRoot, catalogUri))
            : new InMemoryCatalogCache();
}
