namespace Launcher.Core.Downloads;

/// <summary>
/// The session-only download queue. At most <see cref="MaxConcurrency"/> downloads run at
/// once. <see cref="Changed"/> is raised while the queue's lock is held, so events arrive in
/// order; handlers must return quickly and must not wait on other threads.
/// </summary>
public sealed class DownloadQueue : IDownloadQueue, IDisposable
{
    public const int DefaultMaxConcurrency = 2;

    private readonly Lock _sync = new();
    private readonly List<Entry> _entries = [];
    private readonly IPackageDownloader _downloader;
    private int _running;
    private bool _disposed;

    public DownloadQueue(IPackageDownloader downloader, int maxConcurrency = DefaultMaxConcurrency)
    {
        ArgumentNullException.ThrowIfNull(downloader);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);
        _downloader = downloader;
        MaxConcurrency = maxConcurrency;
    }

    public event EventHandler<DownloadQueueChangedEventArgs>? Changed;

    public int MaxConcurrency { get; }

    public IReadOnlyList<DownloadSnapshot> GetItems()
    {
        lock (_sync)
        {
            return [.. _entries.Select(entry => entry.Snapshot)];
        }
    }

    public DownloadSnapshot Enqueue(PackageDownloadRequest request, string displayName)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var existing = _entries.Find(entry => IsSameRelease(entry.Snapshot.Request, request));
            if (existing is not null)
            {
                if (existing.Snapshot.State is DownloadState.Failed or DownloadState.Cancelled)
                {
                    Requeue(existing);
                }

                return existing.Snapshot;
            }

            var created = new Entry(new DownloadSnapshot(
                Guid.NewGuid(),
                request,
                displayName,
                DownloadState.Queued,
                0,
                request.PackageSizeBytes,
                DownloadFailureKind.None,
                FromCache: false,
                PackagePath: null));
            _entries.Add(created);
            Publish(created.Snapshot, removed: false);
            Pump();
            return created.Snapshot;
        }
    }

    public bool Cancel(Guid id)
    {
        lock (_sync)
        {
            var entry = Find(id);
            if (entry is null || !entry.Snapshot.IsActive)
            {
                return false;
            }

            if (entry.Running && !entry.CancelRequested)
            {
                entry.CancelRequested = true;

                // CancelAsync runs cancellation callbacks off this thread, so no download
                // continuation can run while the lock is held.
                _ = entry.Cancellation!.CancelAsync();
            }

            Update(entry, entry.Snapshot with { State = DownloadState.Cancelled, Failure = DownloadFailureKind.None });
            return true;
        }
    }

    public bool Retry(Guid id)
    {
        lock (_sync)
        {
            var entry = Find(id);
            if (entry is null || entry.Snapshot.State is not (DownloadState.Failed or DownloadState.Cancelled))
            {
                return false;
            }

            Requeue(entry);
            return true;
        }
    }

    public bool Remove(Guid id)
    {
        lock (_sync)
        {
            var entry = Find(id);
            if (entry is null || entry.Snapshot.IsActive)
            {
                return false;
            }

            _entries.Remove(entry);
            entry.Removed = true;
            Publish(entry.Snapshot, removed: true);
            return true;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var entry in _entries)
            {
                if (entry.Running && !entry.CancelRequested)
                {
                    entry.CancelRequested = true;
                    _ = entry.Cancellation!.CancelAsync();
                }
            }
        }
    }

    private static bool IsSameRelease(PackageDownloadRequest left, PackageDownloadRequest right) =>
        string.Equals(left.ModId, right.ModId, StringComparison.Ordinal)
        && left.Version.Equals(right.Version)
        && string.Equals(left.PackageSha256, right.PackageSha256, StringComparison.Ordinal);

    private Entry? Find(Guid id) => _entries.Find(entry => entry.Snapshot.Id == id);

    private void Requeue(Entry entry)
    {
        Update(entry, entry.Snapshot with
        {
            State = DownloadState.Queued,
            BytesReceived = 0,
            TotalBytes = entry.Snapshot.Request.PackageSizeBytes,
            Failure = DownloadFailureKind.None,
            FromCache = false,
            PackagePath = null
        });
        Pump();
    }

    private void Pump()
    {
        if (_disposed)
        {
            return;
        }

        // A copy, because event handlers may re-enter the queue on this thread.
        foreach (var entry in _entries.ToArray())
        {
            if (_running >= MaxConcurrency)
            {
                return;
            }

            // A cancelled run that is still stopping keeps its slot until it finishes.
            if (entry.Snapshot.State == DownloadState.Queued && !entry.Running && !entry.Removed)
            {
                Start(entry);
            }
        }
    }

    private void Start(Entry entry)
    {
        _running++;
        entry.Running = true;
        entry.CancelRequested = false;
        var cancellation = new CancellationTokenSource();
        entry.Cancellation = cancellation;
        Update(entry, entry.Snapshot with { State = DownloadState.Downloading, BytesReceived = 0 });
        var request = entry.Snapshot.Request;
        _ = Task.Run(() => RunAsync(entry, request, cancellation.Token), CancellationToken.None);
    }

    private async Task RunAsync(Entry entry, PackageDownloadRequest request, CancellationToken cancellationToken)
    {
        PackageDownloadResult result;
        try
        {
            result = await _downloader
                .DownloadAsync(request, new ProgressRelay(this, entry), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            result = PackageDownloadResult.Fail(DownloadFailureKind.None);
        }
#pragma warning disable CA1031 // The downloader returns failures as results; this keeps the queue alive if one breaks that contract.
        catch (Exception)
#pragma warning restore CA1031
        {
            result = PackageDownloadResult.Fail(DownloadFailureKind.Unexpected);
        }

        lock (_sync)
        {
            _running--;
            entry.Running = false;
            entry.Cancellation = null;
            if (entry.CancelRequested)
            {
                // The snapshot already says Cancelled, or Queued if it was retried meanwhile.
                entry.CancelRequested = false;
            }
            else if (!entry.Removed)
            {
                Update(entry, result.Succeeded
                    ? entry.Snapshot with
                    {
                        State = DownloadState.Completed,
                        BytesReceived = request.PackageSizeBytes,
                        TotalBytes = request.PackageSizeBytes,
                        FromCache = result.FromCache,
                        PackagePath = result.PackagePath
                    }
                    : entry.Snapshot with { State = DownloadState.Failed, Failure = result.Failure });
            }

            Pump();
        }
    }

    private void OnProgress(Entry entry, DownloadProgress progress)
    {
        lock (_sync)
        {
            if (!entry.Running || entry.CancelRequested || entry.Removed)
            {
                return;
            }

            var state = progress.Stage == DownloadStage.Verifying ? DownloadState.Verifying : DownloadState.Downloading;
            var snapshot = entry.Snapshot with
            {
                State = state,
                BytesReceived = progress.BytesReceived,
                TotalBytes = progress.TotalBytes
            };
            if (snapshot != entry.Snapshot)
            {
                Update(entry, snapshot);
            }
        }
    }

    private void Update(Entry entry, DownloadSnapshot snapshot)
    {
        entry.Snapshot = snapshot;
        Publish(snapshot, removed: false);
    }

    private void Publish(DownloadSnapshot snapshot, bool removed)
    {
        if (!_disposed)
        {
            Changed?.Invoke(this, new DownloadQueueChangedEventArgs(snapshot, removed));
        }
    }

    private sealed class Entry(DownloadSnapshot snapshot)
    {
        public DownloadSnapshot Snapshot { get; set; } = snapshot;

        public CancellationTokenSource? Cancellation { get; set; }

        public bool Running { get; set; }

        public bool CancelRequested { get; set; }

        public bool Removed { get; set; }
    }

    private sealed class ProgressRelay(DownloadQueue queue, Entry entry) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => queue.OnProgress(entry, value);
    }
}
