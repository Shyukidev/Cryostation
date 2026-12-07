using Launcher.Core.Catalog;

namespace Launcher.Core.Downloads;

/// <summary>A catalog release to download and verify. Downloading never installs anything.</summary>
public sealed record PackageDownloadRequest(
    string ModId,
    SemanticVersion Version,
    Uri PackageUri,
    string PackageSha256,
    long PackageSizeBytes)
{
    public static PackageDownloadRequest FromRelease(string modId, ModRelease release)
    {
        ArgumentNullException.ThrowIfNull(release);
        return new PackageDownloadRequest(
            modId,
            release.Version,
            release.PackageUri,
            release.PackageSha256,
            release.PackageSizeBytes);
    }
}

public enum DownloadStage
{
    Downloading,
    Verifying
}

public readonly record struct DownloadProgress(DownloadStage Stage, long BytesReceived, long TotalBytes);

public enum DownloadFailureKind
{
    None,
    Network,
    Timeout,
    HttpStatus,
    RateLimited,
    RedirectRejected,
    SizeMismatch,
    TooLarge,
    HashMismatch,
    InvalidPackage,
    Storage,
    Unexpected
}

public sealed record PackageDownloadResult(
    bool Succeeded,
    string? PackagePath,
    bool FromCache,
    DownloadFailureKind Failure)
{
    public static PackageDownloadResult Success(string packagePath, bool fromCache) =>
        new(true, packagePath, fromCache, DownloadFailureKind.None);

    public static PackageDownloadResult Fail(DownloadFailureKind failure) =>
        new(false, null, false, failure);
}

public interface IPackageDownloader
{
    /// <summary>
    /// Downloads into launcher-owned staging, verifies size, SHA-256, and the package
    /// format, then stores the package in the launcher's download cache. Throws
    /// <see cref="OperationCanceledException"/> only when <paramref name="cancellationToken"/>
    /// is cancelled; every other failure is returned as a result.
    /// </summary>
    Task<PackageDownloadResult> DownloadAsync(
        PackageDownloadRequest request,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken);
}

public enum DownloadState
{
    Queued,
    Downloading,
    Verifying,
    Completed,
    Failed,
    Cancelled
}

/// <summary>An immutable view of one download-queue item.</summary>
public sealed record DownloadSnapshot(
    Guid Id,
    PackageDownloadRequest Request,
    string DisplayName,
    DownloadState State,
    long BytesReceived,
    long TotalBytes,
    DownloadFailureKind Failure,
    bool FromCache,
    string? PackagePath)
{
    public bool IsActive => State is DownloadState.Queued or DownloadState.Downloading or DownloadState.Verifying;
}

public sealed class DownloadQueueChangedEventArgs(DownloadSnapshot item, bool removed) : EventArgs
{
    public DownloadSnapshot Item { get; } = item;
    public bool Removed { get; } = removed;
}

/// <summary>
/// A session-only queue of verified downloads. <see cref="Changed"/> may be raised on
/// any thread; user interfaces must marshal it to their own thread.
/// </summary>
public interface IDownloadQueue
{
    event EventHandler<DownloadQueueChangedEventArgs>? Changed;

    IReadOnlyList<DownloadSnapshot> GetItems();

    /// <summary>
    /// Queues a release, or returns the existing item for the same mod, version, and
    /// hash. A failed or cancelled existing item is retried.
    /// </summary>
    DownloadSnapshot Enqueue(PackageDownloadRequest request, string displayName);

    bool Cancel(Guid id);

    bool Retry(Guid id);

    /// <summary>Removes a finished item from the list; downloaded packages stay cached.</summary>
    bool Remove(Guid id);
}
