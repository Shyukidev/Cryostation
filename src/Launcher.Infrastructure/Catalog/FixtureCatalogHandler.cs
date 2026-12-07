using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Launcher.Catalog;

namespace Launcher.Infrastructure.Catalog;

/// <summary>
/// Serves a local development catalog directory as if it were hosted at
/// <see cref="BaseUri"/>. It answers GET requests for that host only, serves regular files
/// inside the directory only, and never uses the network.
/// </summary>
public sealed class FixtureCatalogHandler : HttpMessageHandler
{
    private const long ETagLimitBytes = 4 * 1024 * 1024;

    private readonly string _root;

    public FixtureCatalogHandler(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Path.IsPathFullyQualified(directory))
        {
            throw new ArgumentException("The fixture directory must be a fully qualified path.", nameof(directory));
        }

        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
    }

    /// <summary>The reserved host the fixture catalog's package URLs use.</summary>
    public static Uri BaseUri { get; } = new("https://fixtures.invalid/");

    public static Uri CatalogUri { get; } = new(BaseUri, "catalog.json");

    public static bool IsFixtureHost(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return uri.IsAbsoluteUri && string.Equals(uri.IdnHost, BaseUri.IdnHost, StringComparison.OrdinalIgnoreCase);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Send(request, cancellationToken));
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Method != HttpMethod.Get)
        {
            return Respond(request, HttpStatusCode.MethodNotAllowed);
        }

        var path = Resolve(request.RequestUri);
        if (path is null)
        {
            return Respond(request, HttpStatusCode.NotFound);
        }

        FileStream stream;
        try
        {
            stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Respond(request, HttpStatusCode.NotFound);
        }

        try
        {
            EntityTagHeaderValue? etag = null;
            if (stream.Length <= ETagLimitBytes)
            {
                var current = new EntityTagHeaderValue($"\"{Convert.ToHexStringLower(SHA256.HashData(stream))}\"");
                stream.Position = 0;
                if (request.Headers.IfNoneMatch.Any(tag => tag.Tag == "*" || tag.Tag == current.Tag))
                {
                    stream.Dispose();
                    var notModified = Respond(request, HttpStatusCode.NotModified);
                    notModified.Headers.ETag = current;
                    return notModified;
                }

                etag = current;
            }

            var response = Respond(request, HttpStatusCode.OK);
            response.Content = new StreamContent(stream);
            response.Content.Headers.ContentLength = stream.Length;
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(
                path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "application/json" : "application/octet-stream");
            response.Headers.ETag = etag;
            return response;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static HttpResponseMessage Respond(HttpRequestMessage request, HttpStatusCode status) =>
        new(status) { RequestMessage = request };

    private string? Resolve(Uri? uri)
    {
        if (uri is not { IsAbsoluteUri: true }
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            || !IsFixtureHost(uri)
            || uri.Port != BaseUri.Port
            || uri.UserInfo.Length != 0
            || uri.Query.Length != 0)
        {
            return null;
        }

        // Escaped characters are never needed by fixtures, so none are decoded.
        var relative = uri.AbsolutePath.TrimStart('/');
        if (relative.Contains('%', StringComparison.Ordinal) || !PackagePath.IsValid(relative))
        {
            return null;
        }

        var full = Path.GetFullPath(Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            var file = new FileInfo(full);
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return null;
            }

            // A linked folder below the root could lead outside it.
            for (var directory = file.Directory; directory is not null; directory = directory.Parent)
            {
                if (string.Equals(
                        Path.TrimEndingDirectorySeparator(directory.FullName),
                        _root,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return full;
                }

                if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    return null;
                }
            }

            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
