using System.Collections.Concurrent;
using System.Security;
using System.Security.Cryptography;
using Launcher.Catalog;
using Launcher.Core.Catalog;
using Launcher.Core.Downloads;
using Launcher.Infrastructure.Http;
using Launcher.Infrastructure.Logging;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Downloads;

/// <summary>
/// Downloads a package into launcher-owned staging, verifies its size, SHA-256, and UMOD
/// format, and only then moves it into the download cache as
/// <c>packages\&lt;sha256&gt;.umod</c>. It never extracts, installs, or runs anything and
/// writes only below its own directory.
/// </summary>
public sealed class PackageDownloader : IPackageDownloader
{
    public const string PackageExtension = ".umod";
    public const string StagingExtension = ".partial";

    private const int BufferSize = 81920;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);

    private readonly SecureHttpClient _http;
    private readonly UmodPackageInspector _inspector;
    private readonly ILogger<PackageDownloader> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _packageLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _activeStaging = new(StringComparer.OrdinalIgnoreCase);

    public PackageDownloader(
        string downloadsDirectory,
        SecureHttpClient http,
        UmodPackageInspector inspector,
        ILogger<PackageDownloader> logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadsDirectory);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(inspector);
        ArgumentNullException.ThrowIfNull(logger);
        if (!Path.IsPathFullyQualified(downloadsDirectory))
        {
            throw new ArgumentException("The downloads directory must be a fully qualified path.", nameof(downloadsDirectory));
        }

        var root = Path.GetFullPath(downloadsDirectory);
        PackagesDirectory = Path.Combine(root, "packages");
        StagingDirectory = Path.Combine(root, "staging");
        _http = http;
        _inspector = inspector;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Verified packages, named by their SHA-256.</summary>
    public string PackagesDirectory { get; }

    /// <summary>Unverified partial downloads; nothing here is ever used.</summary>
    public string StagingDirectory { get; }

    public async Task<PackageDownloadResult> DownloadAsync(
        PackageDownloadRequest request,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var rejection = Check(request);
        if (rejection != DownloadFailureKind.None)
        {
            // An invalid request did not come from a validated catalog, so none of it is logged.
            _logger.LogWarning("Rejected a package download request: {Failure}", rejection);
            return PackageDownloadResult.Fail(rejection);
        }

        var packageLock = _packageLocks.GetOrAdd(request.PackageSha256, static _ => new SemaphoreSlim(1, 1));
        await packageLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await DownloadLockedAsync(request, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Cancelled the download of {ModId} {Version}", request.ModId, request.Version);
            throw;
        }
        catch (OperationCanceledException exception)
        {
            _logger.LogError(
                "The download of {ModId} {Version} stopped unexpectedly: {Error}",
                request.ModId,
                request.Version,
                ExceptionSummary.Describe(exception));
            return PackageDownloadResult.Fail(DownloadFailureKind.Unexpected);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            _logger.LogError(
                "Could not store the package for {ModId} {Version}: {Error}",
                request.ModId,
                request.Version,
                ExceptionSummary.Describe(exception));
            return PackageDownloadResult.Fail(DownloadFailureKind.Storage);
        }
        finally
        {
            packageLock.Release();
        }
    }

    /// <summary>
    /// Deletes staging files left behind by an earlier session. Files that are in use are
    /// skipped. Returns the number of files deleted.
    /// </summary>
    public int CleanStaging()
    {
        if (!Directory.Exists(StagingDirectory))
        {
            return 0;
        }

        var removed = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(StagingDirectory))
            {
                if (!string.Equals(Path.GetExtension(path), StagingExtension, StringComparison.OrdinalIgnoreCase)
                    || _activeStaging.ContainsKey(path))
                {
                    continue;
                }

                try
                {
                    File.Delete(path);
                    removed++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Another launcher instance may still be writing it.
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not clean the download staging folder: {Error}", ExceptionSummary.Describe(exception));
        }

        if (removed > 0)
        {
            _logger.LogInformation("Removed {Count} unfinished download(s) from staging", removed);
        }

        return removed;
    }

    private static DownloadFailureKind Check(PackageDownloadRequest request)
    {
        if (!StableId.IsValid(request.ModId)
            || request.Version is null
            || !SecureHttpClient.IsAllowed(request.PackageUri)
            || request.PackageSha256 is not { Length: 64 }
            || !request.PackageSha256.All(char.IsAsciiHexDigitLower)
            || request.PackageSizeBytes <= 0)
        {
            return DownloadFailureKind.Unexpected;
        }

        return request.PackageSizeBytes > PackageLimits.MaxPackageBytes
            ? DownloadFailureKind.TooLarge
            : DownloadFailureKind.None;
    }

    private static DownloadFailureKind Map(TransferFailure failure) => failure switch
    {
        TransferFailure.Network => DownloadFailureKind.Network,
        TransferFailure.Timeout => DownloadFailureKind.Timeout,
        TransferFailure.HttpStatus => DownloadFailureKind.HttpStatus,
        TransferFailure.RateLimited => DownloadFailureKind.RateLimited,
        TransferFailure.RedirectRejected => DownloadFailureKind.RedirectRejected,
        TransferFailure.TooLarge => DownloadFailureKind.TooLarge,
        TransferFailure.SizeMismatch => DownloadFailureKind.SizeMismatch,
        _ => DownloadFailureKind.Unexpected
    };

    private async Task<PackageDownloadResult> DownloadLockedAsync(
        PackageDownloadRequest request,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var total = request.PackageSizeBytes;
        var packagePath = Path.Combine(PackagesDirectory, request.PackageSha256 + PackageExtension);
        if (File.Exists(packagePath))
        {
            progress?.Report(new DownloadProgress(DownloadStage.Verifying, total, total));
            if (await VerifyCachedAsync(packagePath, request, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogInformation("Using the verified cached package for {ModId} {Version}", request.ModId, request.Version);
                return PackageDownloadResult.Success(packagePath, fromCache: true);
            }

            File.Delete(packagePath);
        }

        Directory.CreateDirectory(StagingDirectory);
        Directory.CreateDirectory(PackagesDirectory);
        var stagingPath = Path.Combine(StagingDirectory, Guid.NewGuid().ToString("N") + StagingExtension);
        _activeStaging.TryAdd(stagingPath, 0);
        try
        {
            DownloadFailureKind failure;
            var staging = new FileStream(
                stagingPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                BufferSize,
                FileOptions.Asynchronous);
            await using (staging.ConfigureAwait(false))
            {
                var transfer = await _http
                    .DownloadToAsync(
                        request.PackageUri,
                        staging,
                        total,
                        new ThrottledProgress(progress, total, _timeProvider),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (transfer != TransferFailure.None)
                {
                    _logger.LogWarning(
                        "Downloading {ModId} {Version} from {Host} failed: {Failure}",
                        request.ModId,
                        request.Version,
                        request.PackageUri.IdnHost,
                        transfer);
                    return PackageDownloadResult.Fail(Map(transfer));
                }

                await staging.FlushAsync(cancellationToken).ConfigureAwait(false);
                progress?.Report(new DownloadProgress(DownloadStage.Verifying, total, total));
                failure = await VerifyAsync(staging, request, cancellationToken).ConfigureAwait(false);
            }

            if (failure != DownloadFailureKind.None)
            {
                return PackageDownloadResult.Fail(failure);
            }

            File.Move(stagingPath, packagePath, overwrite: true);
            _logger.LogInformation("Downloaded and verified {ModId} {Version}", request.ModId, request.Version);
            return PackageDownloadResult.Success(packagePath, fromCache: false);
        }
        finally
        {
            DeleteStaging(stagingPath);
            _activeStaging.TryRemove(stagingPath, out _);
        }
    }

    private async Task<bool> VerifyCachedAsync(string path, PackageDownloadRequest request, CancellationToken cancellationToken)
    {
        DownloadFailureKind failure;
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
        {
            failure = DownloadFailureKind.Storage;
        }
        else
        {
            var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                BufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (stream.ConfigureAwait(false))
            {
                failure = await VerifyAsync(stream, request, cancellationToken).ConfigureAwait(false);
            }
        }

        if (failure == DownloadFailureKind.None)
        {
            return true;
        }

        _logger.LogWarning(
            "The cached package for {ModId} {Version} failed verification ({Failure}) and will be downloaded again",
            request.ModId,
            request.Version,
            failure);
        return false;
    }

    private async Task<DownloadFailureKind> VerifyAsync(
        FileStream stream,
        PackageDownloadRequest request,
        CancellationToken cancellationToken)
    {
        if (stream.Length != request.PackageSizeBytes)
        {
            return DownloadFailureKind.SizeMismatch;
        }

        stream.Position = 0;
        var actual = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(request.PackageSha256)))
        {
            _logger.LogWarning(
                "The package for {ModId} {Version} does not match the SHA-256 in the catalog",
                request.ModId,
                request.Version);
            return DownloadFailureKind.HashMismatch;
        }

        stream.Position = 0;
        try
        {
            _inspector.Inspect(stream, request.ModId, request.Version.ToString(), cancellationToken);
            return DownloadFailureKind.None;
        }
        catch (PackageValidationException exception)
        {
            _logger.LogWarning(
                "The package for {ModId} {Version} is not a valid UMOD package: {Reason}",
                request.ModId,
                request.Version,
                exception.Message);
            return DownloadFailureKind.InvalidPackage;
        }
    }

    private void DeleteStaging(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // CleanStaging removes it in a later session.
            _logger.LogWarning("Could not delete a staging file: {Error}", ExceptionSummary.Describe(exception));
        }
    }

    /// <summary>Reports at most every 100 ms, plus the first and the final byte count.</summary>
    private sealed class ThrottledProgress(IProgress<DownloadProgress>? target, long total, TimeProvider timeProvider)
        : IProgress<long>
    {
        private long _lastTimestamp;
        private bool _reported;

        public void Report(long value)
        {
            if (target is null)
            {
                return;
            }

            var now = timeProvider.GetTimestamp();
            if (_reported
                && value != 0
                && value != total
                && timeProvider.GetElapsedTime(_lastTimestamp, now) < ProgressInterval)
            {
                return;
            }

            _reported = true;
            _lastTimestamp = now;
            target.Report(new DownloadProgress(DownloadStage.Downloading, value, total));
        }
    }
}
