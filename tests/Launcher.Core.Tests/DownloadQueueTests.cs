using System.Collections.Concurrent;
using Launcher.Core.Catalog;
using Launcher.Core.Downloads;

namespace Launcher.Core.Tests;

public sealed class DownloadQueueTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task RunsADownloadToCompletion()
    {
        var downloader = new ControlledDownloader();
        using var queue = new DownloadQueue(downloader);

        var item = queue.Enqueue(Request("alpha"), "Alpha");
        var call = await downloader.NextCallAsync();
        Assert.Equal(DownloadState.Downloading, Find(queue, item.Id).State);

        call.Complete(PackageDownloadResult.Success("C:\\packages\\alpha.umod", fromCache: false));
        var done = await WaitForStateAsync(queue, item.Id, DownloadState.Completed);

        Assert.Equal("C:\\packages\\alpha.umod", done.PackagePath);
        Assert.False(done.FromCache);
        Assert.Equal(done.TotalBytes, done.BytesReceived);
        Assert.Equal(DownloadFailureKind.None, done.Failure);
    }

    [Fact]
    public async Task ReportsProgressAndVerification()
    {
        var downloader = new ControlledDownloader();
        using var queue = new DownloadQueue(downloader);
        var item = queue.Enqueue(Request("alpha"), "Alpha");
        var call = await downloader.NextCallAsync();

        call.Progress!.Report(new DownloadProgress(DownloadStage.Downloading, 40, 100));
        var downloading = Find(queue, item.Id);
        Assert.Equal((DownloadState.Downloading, 40L, 100L), (downloading.State, downloading.BytesReceived, downloading.TotalBytes));

        call.Progress.Report(new DownloadProgress(DownloadStage.Verifying, 100, 100));
        Assert.Equal(DownloadState.Verifying, Find(queue, item.Id).State);

        call.Complete(PackageDownloadResult.Fail(DownloadFailureKind.HashMismatch));
        var failed = await WaitForStateAsync(queue, item.Id, DownloadState.Failed);
        Assert.Equal(DownloadFailureKind.HashMismatch, failed.Failure);
    }

    [Fact]
    public async Task LimitsConcurrentDownloads()
    {
        var downloader = new ControlledDownloader();
        using var queue = new DownloadQueue(downloader, maxConcurrency: 2);

        var first = queue.Enqueue(Request("alpha"), "Alpha");
        queue.Enqueue(Request("beta"), "Beta");
        var third = queue.Enqueue(Request("gamma"), "Gamma");

        // The two started downloads run on pool threads, so their calls arrive in either order.
        Call[] started = [await downloader.NextCallAsync(), await downloader.NextCallAsync()];
        var firstCall = started.Single(call => call.Request.ModId == "alpha");

        Assert.Equal(DownloadState.Queued, Find(queue, third.Id).State);
        Assert.Equal(2, downloader.CallCount);

        firstCall.Complete(PackageDownloadResult.Success("C:\\a.umod", fromCache: false));
        await WaitForStateAsync(queue, first.Id, DownloadState.Completed);
        var thirdCall = await downloader.NextCallAsync();

        Assert.Equal("gamma", thirdCall.Request.ModId);
        Assert.Equal(DownloadState.Downloading, Find(queue, third.Id).State);
    }

    [Fact]
    public async Task ReturnsTheExistingItemForTheSameRelease()
    {
        var downloader = new ControlledDownloader();
        using var queue = new DownloadQueue(downloader);

        var first = queue.Enqueue(Request("alpha"), "Alpha");
        var again = queue.Enqueue(Request("alpha"), "Alpha");
        await downloader.NextCallAsync();

        Assert.Equal(first.Id, again.Id);
        Assert.Single(queue.GetItems());
        Assert.Equal(1, downloader.CallCount);
    }

    [Fact]
    public async Task RequeuesAFailedItemWhenTheSameReleaseIsQueuedAgain()
    {
        var downloader = new ControlledDownloader();
        using var queue = new DownloadQueue(downloader);
        var item = queue.Enqueue(Request("alpha"), "Alpha");
        (await downloader.NextCallAsync()).Complete(PackageDownloadResult.Fail(DownloadFailureKind.Network));
        await WaitForStateAsync(queue, item.Id, DownloadState.Failed);

        var again = queue.Enqueue(Request("alpha"), "Alpha");
        await downloader.NextCallAsync();

        Assert.Equal(item.Id, again.Id);
        var current = Find(queue, item.Id);
        Assert.Equal(DownloadState.Downloading, current.State);
        Assert.Equal(DownloadFailureKind.None, current.Failure);
    }

    [Fact]
    public async Task CancellingARunningItemCancelsTheDownloadAndKeepsItsSlotUntilItStops()
    {
        var downloader = new ControlledDownloader();
        using var queue = new DownloadQueue(downloader, maxConcurrency: 1);
        var running = queue.Enqueue(Request("alpha"), "Alpha");
        var waiting = queue.Enqueue(Request("beta"), "Beta");
        var call = await downloader.NextCallAsync();

        Assert.True(queue.Cancel(running.Id));

        Assert.Equal(DownloadState.Cancelled, Find(queue, running.Id).State);
        Assert.True(call.CancellationToken.IsCancellationRequested);
        Assert.Equal(DownloadState.Queued, Find(queue, waiting.Id).State);

        call.Cancel();
        var next = await downloader.NextCallAsync();
        Assert.Equal("beta", next.Request.ModId);
        Assert.Equal(DownloadState.Cancelled, Find(queue, running.Id).State);
    }

    [Fact]
    public async Task IgnoresTheResultOfACancelledRun()
    {
        var downloader = new ControlledDownloader();
        using var queue = new DownloadQueue(downloader);
        var item = queue.Enqueue(Request("alpha"), "Alpha");
        var call = await downloader.NextCallAsync();
        queue.Cancel(item.Id);

        // A downloader may finish anyway if cancellation arrives after its last check.
        call.Complete(PackageDownloadResult.Success("C:\\a.umod", fromCache: false));
        await downloader.WaitUntilIdleAsync();
        await Task.Delay(50, TestContext.Current.CancellationToken);

        var current = Find(queue, item.Id);
        Assert.Equal(DownloadState.Cancelled, current.State);
        Assert.Null(current.PackagePath);
    }

    [Fact]
    public async Task CancellingAQueuedItemNeverStartsIt()
    {
        var downloader = new ControlledDownloader();
        using var queue = new DownloadQueue(downloader, maxConcurrency: 1);
        var running = queue.Enqueue(Request("alpha"), "Alpha");
        var waiting = queue.Enqueue(Request("beta"), "Beta");
        var call = await downloader.NextCallAsync();

        Assert.True(queue.Cancel(waiting.Id));
        call.Complete(PackageDownloadResult.Success("C:\\a.umod", fromCache: false));
        await WaitForStateAsync(queue, running.Id, DownloadState.Completed);
        await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.Equal(1, downloader.CallCount);
        Assert.Equal(DownloadState.Cancelled, Find(queue, waiting.Id).State);
    }

    [Fact]
    public async Task RetryingWhileACancelledRunStopsWaitsForThatRun()
    {
        var downloader = new ControlledDownloader();
        using var queue = new DownloadQueue(downloader);
        var item = queue.Enqueue(Request("alpha"), "Alpha");
        var first = await downloader.NextCallAsync();
        queue.Cancel(item.Id);

        Assert.True(queue.Retry(item.Id));
        Assert.Equal(DownloadState.Queued, Find(queue, item.Id).State);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(1, downloader.CallCount);

        first.Cancel();
        var second = await downloader.NextCallAsync();
        Assert.False(second.CancellationToken.IsCancellationRequested);
        second.Complete(PackageDownloadResult.Success("C:\\a.umod", fromCache: true));

        var done = await WaitForStateAsync(queue, item.Id, DownloadState.Completed);
        Assert.True(done.FromCache);
    }

    [Fact]
    public async Task RetriesOnlyFailedOrCancelledItems()
    {
        var downloader = new ControlledDownloader();
        using var queue = new DownloadQueue(downloader);
        var item = queue.Enqueue(Request("alpha"), "Alpha");
        var call = await downloader.NextCallAsync();

        Assert.False(queue.Retry(item.Id));
        call.Complete(PackageDownloadResult.Success("C:\\a.umod", fromCache: false));
        await WaitForStateAsync(queue, item.Id, DownloadState.Completed);

        Assert.False(queue.Retry(item.Id));
        Assert.False(queue.Retry(Guid.NewGuid()));
        Assert.False(queue.Cancel(item.Id));
    }

    [Fact]
    public async Task RemovesOnlyInactiveItems()
    {
        var downloader = new ControlledDownloader();
        using var queue = new DownloadQueue(downloader);
        var events = new ConcurrentQueue<DownloadQueueChangedEventArgs>();
        queue.Changed += (_, args) => events.Enqueue(args);
        var item = queue.Enqueue(Request("alpha"), "Alpha");
        var call = await downloader.NextCallAsync();

        Assert.False(queue.Remove(item.Id));
        call.Complete(PackageDownloadResult.Fail(DownloadFailureKind.Storage));
        await WaitForStateAsync(queue, item.Id, DownloadState.Failed);

        Assert.True(queue.Remove(item.Id));
        Assert.Empty(queue.GetItems());
        var last = events.Last();
        Assert.True(last.Removed);
        Assert.Equal(item.Id, last.Item.Id);
    }

    [Fact]
    public async Task MapsAnUnexpectedDownloaderExceptionToAFailure()
    {
        var downloader = new ControlledDownloader();
        using var queue = new DownloadQueue(downloader);
        var item = queue.Enqueue(Request("alpha"), "Alpha");

        (await downloader.NextCallAsync()).Fail(new InvalidOperationException("broken"));

        var failed = await WaitForStateAsync(queue, item.Id, DownloadState.Failed);
        Assert.Equal(DownloadFailureKind.Unexpected, failed.Failure);
    }

    [Fact]
    public async Task RaisesChangesInOrder()
    {
        var downloader = new ControlledDownloader();
        using var queue = new DownloadQueue(downloader);
        var states = new ConcurrentQueue<DownloadState>();
        queue.Changed += (_, args) => states.Enqueue(args.Item.State);

        var item = queue.Enqueue(Request("alpha"), "Alpha");
        var call = await downloader.NextCallAsync();
        call.Progress!.Report(new DownloadProgress(DownloadStage.Verifying, 100, 100));
        call.Complete(PackageDownloadResult.Success("C:\\a.umod", fromCache: false));
        await WaitForStateAsync(queue, item.Id, DownloadState.Completed);

        DownloadState[] expected =
            [DownloadState.Queued, DownloadState.Downloading, DownloadState.Verifying, DownloadState.Completed];
        Assert.Equal(expected, states.ToArray());
    }

    [Fact]
    public async Task DisposingCancelsRunningDownloadsWithoutRaisingEvents()
    {
        var downloader = new ControlledDownloader();
        var queue = new DownloadQueue(downloader);
        var events = 0;
        queue.Changed += (_, _) => Interlocked.Increment(ref events);
        var item = queue.Enqueue(Request("alpha"), "Alpha");
        var call = await downloader.NextCallAsync();

        queue.Dispose();
        var eventsAtDispose = Volatile.Read(ref events);
        Assert.True(call.CancellationToken.IsCancellationRequested);
        call.Cancel();
        await downloader.WaitUntilIdleAsync();
        await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.Equal(eventsAtDispose, Volatile.Read(ref events));
        Assert.Throws<ObjectDisposedException>(() => queue.Enqueue(Request("beta"), "Beta"));
        Assert.Equal(item.Id, Assert.Single(queue.GetItems()).Id);
    }

    [Fact]
    public void RejectsInvalidArguments()
    {
        Assert.Throws<ArgumentNullException>(() => new DownloadQueue(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DownloadQueue(new ControlledDownloader(), maxConcurrency: 0));
        using var queue = new DownloadQueue(new ControlledDownloader());
        Assert.Throws<ArgumentException>(() => queue.Enqueue(Request("alpha"), " "));
    }

    private static PackageDownloadRequest Request(string modId) => new(
        modId,
        SemanticVersion.Parse("1.0.0"),
        new Uri($"https://example.test/{modId}.umod"),
        new string('a', 64),
        100);

    private static DownloadSnapshot Find(DownloadQueue queue, Guid id) =>
        queue.GetItems().Single(item => item.Id == id);

    private static async Task<DownloadSnapshot> WaitForStateAsync(DownloadQueue queue, Guid id, DownloadState state)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (true)
        {
            var current = Find(queue, id);
            if (current.State == state)
            {
                return current;
            }

            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"The item stayed {current.State} instead of becoming {state}.");
            }

            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>A downloader whose calls finish only when a test completes them.</summary>
    private sealed class ControlledDownloader : IPackageDownloader
    {
        private readonly ConcurrentQueue<Call> _pending = new();
        private readonly SemaphoreSlim _available = new(0);
        private int _active;
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);

        public async Task<PackageDownloadResult> DownloadAsync(
            PackageDownloadRequest request,
            IProgress<DownloadProgress>? progress,
            CancellationToken cancellationToken)
        {
            var call = new Call(request, progress, cancellationToken);
            Interlocked.Increment(ref _active);
            Interlocked.Increment(ref _callCount);
            _pending.Enqueue(call);
            _available.Release();
            try
            {
                return await call.Result.Task.ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public async Task<Call> NextCallAsync()
        {
            Assert.True(
                await _available.WaitAsync(WaitLimit, TestContext.Current.CancellationToken),
                "The queue did not start a download.");
            Assert.True(_pending.TryDequeue(out var call));
            return call;
        }

        public async Task WaitUntilIdleAsync()
        {
            var deadline = DateTime.UtcNow + WaitLimit;
            while (Volatile.Read(ref _active) > 0)
            {
                Assert.True(DateTime.UtcNow < deadline, "A download did not finish.");
                await Task.Delay(5, TestContext.Current.CancellationToken);
            }
        }
    }

    private sealed class Call(
        PackageDownloadRequest request,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        public PackageDownloadRequest Request { get; } = request;

        public IProgress<DownloadProgress>? Progress { get; } = progress;

        public CancellationToken CancellationToken { get; } = cancellationToken;

        public TaskCompletionSource<PackageDownloadResult> Result { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Complete(PackageDownloadResult result) => Result.SetResult(result);

        public void Cancel() => Result.SetCanceled(CancellationToken);

        public void Fail(Exception exception) => Result.SetException(exception);
    }
}
