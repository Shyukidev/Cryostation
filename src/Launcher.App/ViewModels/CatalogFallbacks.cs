using Launcher.Core.Catalog;
using Launcher.Core.Downloads;

namespace Launcher.App.ViewModels;

/// <summary>Stands in for the catalog when this run has no catalog source configured.</summary>
internal sealed class UnconfiguredCatalogService : ICatalogService
{
    public CatalogSourceInfo Source => CatalogSourceInfo.NotConfigured;

    public Task<CatalogLoadResult> LoadAsync(bool refresh, CancellationToken cancellationToken) =>
        Task.FromResult(CatalogLoadResult.NotConfigured);
}

/// <summary>Stands in for the download queue when no catalog source is configured, so nothing can be offered.</summary>
internal sealed class EmptyDownloadQueue : IDownloadQueue
{
    public event EventHandler<DownloadQueueChangedEventArgs>? Changed
    {
        add { }
        remove { }
    }

    public IReadOnlyList<DownloadSnapshot> GetItems() => [];

    public DownloadSnapshot Enqueue(PackageDownloadRequest request, string displayName) =>
        throw new InvalidOperationException("Downloads are unavailable because no catalog source is configured.");

    public bool Cancel(Guid id) => false;

    public bool Retry(Guid id) => false;

    public bool Remove(Guid id) => false;
}
