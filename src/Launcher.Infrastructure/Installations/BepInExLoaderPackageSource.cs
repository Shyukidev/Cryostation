using Launcher.Infrastructure.Http;
using Launcher.Installers;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Installations;

public sealed record BepInExLoaderPackageDownload(byte[]? Package, TransferFailure Failure)
{
    public bool Succeeded => Failure == TransferFailure.None && Package is not null;
}

public interface IBepInExLoaderPackageSource
{
    Task<BepInExLoaderPackageDownload> DownloadAsync(
        BepInExLoaderArchitecture architecture,
        CancellationToken cancellationToken);
}

internal sealed class PinnedBepInExLoaderPackageSource : IBepInExLoaderPackageSource, IDisposable
{
    private readonly SecureHttpClient _http;

    public PinnedBepInExLoaderPackageSource(ILogger<SecureHttpClient> logger)
    {
        var options = HttpTransferOptions.Default;
        _http = new SecureHttpClient(SecureHttpClient.CreateHandler(options), options, logger);
    }

    public async Task<BepInExLoaderPackageDownload> DownloadAsync(
        BepInExLoaderArchitecture architecture,
        CancellationToken cancellationToken)
    {
        var release = Launcher.Installers.BepInExLoaderRelease.ForArchitecture(architecture);
        var response = await _http.GetBytesAsync(
            release.DownloadUri,
            ifNoneMatch: null,
            maxBytes: checked((int)release.PackageSizeBytes),
            cancellationToken).ConfigureAwait(false);
        return response.Status == HttpFetchStatus.Ok && response.Body is not null
            ? new BepInExLoaderPackageDownload(response.Body, TransferFailure.None)
            : new BepInExLoaderPackageDownload(null, response.Failure);
    }

    public void Dispose() => _http.Dispose();
}
