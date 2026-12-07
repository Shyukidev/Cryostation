using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Http;

public enum HttpFetchStatus
{
    Ok,
    NotModified,
    Failed
}

/// <summary>The outcome of a bounded in-memory GET.</summary>
public sealed record HttpFetchResult(
    HttpFetchStatus Status,
    byte[]? Body,
    EntityTagHeaderValue? ETag,
    TransferFailure Failure)
{
    /// <summary>
    /// True when the request failed because the final response was 404 Not Found or 410 Gone:
    /// the server answered and the resource does not exist. Every other failure, including other
    /// HTTP statuses, leaves this false.
    /// </summary>
    public bool NotFound { get; init; }
}

/// <summary>
/// The HTTPS-only GET client for catalogs and packages. Redirects are followed manually
/// (HTTPS only, no user information, at most <see cref="HttpTransferOptions.MaxRedirects"/>),
/// bodies are never decompressed, cookies are never stored, and transient failures are
/// retried with bounded backoff. Every attempt also has an overall deadline
/// (<see cref="HttpTransferOptions.AttemptDeadlineFor"/>, measured with the injected clock), so a
/// server that keeps sending a byte now and then cannot hold a transfer open for ever.
/// Logs name the host only, never the path or query.
/// </summary>
public sealed class SecureHttpClient : IDisposable
{
    private const int BufferSize = 81920;
    private const string ProductName = "Cryostation";

    private readonly HttpClient _client;
    private readonly ILogger<SecureHttpClient> _logger;
    private readonly TimeProvider _timeProvider;

    public SecureHttpClient(
        HttpMessageHandler handler,
        HttpTransferOptions options,
        ILogger<SecureHttpClient> logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        options.Validate();
        Options = options;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.Add(UserAgent);
    }

    /// <summary>The <c>User-Agent</c> product token, <c>Cryostation/&lt;version&gt;</c>.</summary>
    public static ProductInfoHeaderValue UserAgent { get; } = CreateUserAgent();

    public HttpTransferOptions Options { get; }

    /// <summary>The production handler: no automatic redirects, decompression, or cookies.</summary>
    public static SocketsHttpHandler CreateHandler(HttpTransferOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            ConnectTimeout = options.ConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
    }

    /// <summary>True for an absolute HTTPS URL that has a host and no user information.</summary>
    public static bool IsAllowed([NotNullWhen(true)] Uri? uri) =>
        uri is { IsAbsoluteUri: true }
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
        && uri.IdnHost.Length > 0
        && uri.UserInfo.Length == 0;

    /// <summary>
    /// Reads a body of at most <paramref name="maxBytes"/> into memory. With
    /// <paramref name="ifNoneMatch"/>, a 304 response returns <see cref="HttpFetchStatus.NotModified"/>.
    /// Throws <see cref="OperationCanceledException"/> only for <paramref name="cancellationToken"/>.
    /// </summary>
    public async Task<HttpFetchResult> GetBytesAsync(
        Uri uri,
        EntityTagHeaderValue? ifNoneMatch,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        var outcome = await SendAsync(
            uri,
            ifNoneMatch,
            maxBytes,
            async (response, token) =>
            {
                var declared = response.Content.Headers.ContentLength ?? 0;
                using var body = new MemoryStream((int)Math.Min(declared, maxBytes));
                await CopyBodyAsync(response, body, maxBytes, TransferFailure.TooLarge, progress: null, token)
                    .ConfigureAwait(false);
                return body.ToArray();
            },
            cancellationToken).ConfigureAwait(false);

        if (outcome.Failure != TransferFailure.None)
        {
            return new HttpFetchResult(HttpFetchStatus.Failed, null, null, outcome.Failure) { NotFound = outcome.NotFound };
        }

        return outcome.NotModified
            ? new HttpFetchResult(HttpFetchStatus.NotModified, null, outcome.ETag, TransferFailure.None)
            : new HttpFetchResult(HttpFetchStatus.Ok, outcome.Value, outcome.ETag, TransferFailure.None);
    }

    /// <summary>
    /// Downloads exactly <paramref name="expectedBytes"/> into <paramref name="destination"/>,
    /// which is emptied before every attempt; <paramref name="progress"/> receives the bytes
    /// of the current attempt. Errors writing <paramref name="destination"/> are thrown, and
    /// <see cref="OperationCanceledException"/> only for <paramref name="cancellationToken"/>.
    /// </summary>
    public async Task<TransferFailure> DownloadToAsync(
        Uri uri,
        Stream destination,
        long expectedBytes,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedBytes);
        if (!destination.CanWrite || !destination.CanSeek)
        {
            throw new ArgumentException("The destination must be writable and seekable.", nameof(destination));
        }

        var outcome = await SendAsync(
            uri,
            ifNoneMatch: null,
            expectedBytes,
            async (response, token) =>
            {
                if (response.Content.Headers.ContentLength is { } declared && declared != expectedBytes)
                {
                    throw new TransferException(TransferFailure.SizeMismatch, transient: false);
                }

                destination.SetLength(0);
                destination.Position = 0;
                progress?.Report(0);
                var received = await CopyBodyAsync(
                    response, destination, expectedBytes, TransferFailure.SizeMismatch, progress, token)
                    .ConfigureAwait(false);
                if (received != expectedBytes)
                {
                    throw new TransferException(TransferFailure.SizeMismatch, transient: false);
                }

                return true;
            },
            cancellationToken).ConfigureAwait(false);
        return outcome.Failure;
    }

    public void Dispose() => _client.Dispose();

    private static ProductInfoHeaderValue CreateUserAgent()
    {
        var informational = typeof(SecureHttpClient).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var version = informational?.Split('+', 2)[0];
        return ProductInfoHeaderValue.TryParse($"{ProductName}/{version}", out var value)
            ? value
            : new ProductInfoHeaderValue(ProductName, "0.0.0");
    }

    private static Uri? ResolveRedirect(Uri current, Uri? location)
    {
        if (location is null)
        {
            return null;
        }

        Uri next;
        try
        {
            next = location.IsAbsoluteUri ? location : new Uri(current, location);
        }
        catch (UriFormatException)
        {
            return null;
        }

        // Fragments are never sent; dropping them keeps the request URL canonical.
        return IsAllowed(next) ? new Uri(next.GetLeftPart(UriPartial.Query)) : null;
    }

    private static bool IsReadFailure(Exception exception, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested
        && exception is OperationCanceledException or IOException or HttpRequestException;

    private static TransferException ReadFailure(CancellationTokenSource inactivity) =>
        new(inactivity.IsCancellationRequested ? TransferFailure.Timeout : TransferFailure.Network, transient: true);

    private async Task<Outcome<T>> SendAsync<T>(
        Uri uri,
        EntityTagHeaderValue? ifNoneMatch,
        long maxBytes,
        Func<HttpResponseMessage, CancellationToken, Task<T>> readBody,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!IsAllowed(uri))
        {
            throw new ArgumentException("Only absolute HTTPS URLs without user information are allowed.", nameof(uri));
        }

        var deadline = Options.AttemptDeadlineFor(maxBytes);
        for (var attempt = 1; ; attempt++)
        {
            var outcome = await SendWithDeadlineAsync(uri, ifNoneMatch, readBody, deadline, cancellationToken).ConfigureAwait(false);
            if (outcome.Failure == TransferFailure.None)
            {
                return outcome;
            }

            if (!outcome.Transient || attempt >= Options.MaxAttempts)
            {
                _logger.LogWarning(
                    "GET to {Host} failed with {Failure} after {Attempts} attempt(s)",
                    uri.IdnHost,
                    outcome.Failure,
                    attempt);
                return outcome;
            }

            var delay = RetryDelay(attempt, outcome.RetryAfter);
            if (delay is null)
            {
                _logger.LogWarning(
                    "GET to {Host} failed with {Failure}; the server asked to wait longer than {Limit}",
                    uri.IdnHost,
                    outcome.Failure,
                    Options.MaxRetryAfter);
                return outcome;
            }

            _logger.LogInformation(
                "Retrying GET to {Host} in {Delay} after {Failure}",
                uri.IdnHost,
                delay.Value,
                outcome.Failure);
            await Options.DelayAsync(delay.Value, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One attempt under its overall <paramref name="deadline"/>. When the deadline passes, the attempt
    /// is cancelled and reported as a <see cref="TransferFailure.Timeout"/>; cancellation by
    /// <paramref name="cancellationToken"/> still throws <see cref="OperationCanceledException"/>.
    /// </summary>
    private async Task<Outcome<T>> SendWithDeadlineAsync<T>(
        Uri uri,
        EntityTagHeaderValue? ifNoneMatch,
        Func<HttpResponseMessage, CancellationToken, Task<T>> readBody,
        TimeSpan deadline,
        CancellationToken cancellationToken)
    {
        using var expiry = new CancellationTokenSource(deadline, _timeProvider);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
        try
        {
            var outcome = await SendOnceAsync(uri, ifNoneMatch, readBody, attempt.Token).ConfigureAwait(false);

            // An attempt cut short by the deadline can surface as a read failure of the body instead
            // of an exception; it is still the deadline that ended it.
            return expiry.IsCancellationRequested && !cancellationToken.IsCancellationRequested && outcome.Failure != TransferFailure.None
                ? DeadlineExceeded<T>(uri, deadline)
                : outcome;
        }
        catch (Exception exception) when (expiry.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested
            && exception is OperationCanceledException or IOException or HttpRequestException)
        {
            return DeadlineExceeded<T>(uri, deadline);
        }
    }

    private Outcome<T> DeadlineExceeded<T>(Uri uri, TimeSpan deadline)
    {
        _logger.LogWarning("GET to {Host} exceeded its overall deadline of {Deadline}", uri.IdnHost, deadline);
        return Outcome<T>.Fail(TransferFailure.Timeout, transient: true);
    }

    private async Task<Outcome<T>> SendOnceAsync<T>(
        Uri uri,
        EntityTagHeaderValue? ifNoneMatch,
        Func<HttpResponseMessage, CancellationToken, Task<T>> readBody,
        CancellationToken cancellationToken)
    {
        var current = uri;
        for (var redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            if (ifNoneMatch is not null)
            {
                request.Headers.IfNoneMatch.Add(ifNoneMatch);
            }

            HttpResponseMessage response;
            try
            {
                using var headersTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                headersTimeout.CancelAfter(Options.ResponseHeadersTimeout);
                response = await _client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headersTimeout.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Outcome<T>.Fail(TransferFailure.Timeout, transient: true);
            }
            catch (HttpRequestException exception)
            {
                // A certificate or TLS failure will not fix itself by retrying.
                var transient = exception.HttpRequestError != HttpRequestError.SecureConnectionError;
                return Outcome<T>.Fail(TransferFailure.Network, transient);
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                if (status is 301 or 302 or 303 or 307 or 308)
                {
                    var next = ResolveRedirect(current, response.Headers.Location);
                    if (next is null || redirects >= Options.MaxRedirects)
                    {
                        _logger.LogWarning("Rejected a {Status} redirect from {Host}", status, current.IdnHost);
                        return Outcome<T>.Fail(TransferFailure.RedirectRejected, transient: false);
                    }

                    _logger.LogInformation(
                        "Following a {Status} redirect from {Host} to {RedirectHost}",
                        status,
                        current.IdnHost,
                        next.IdnHost);
                    current = next;
                    continue;
                }

                if (status == 304 && ifNoneMatch is not null)
                {
                    return Outcome<T>.NotModifiedOutcome(response.Headers.ETag);
                }

                if (status == 200)
                {
                    try
                    {
                        var value = await readBody(response, cancellationToken).ConfigureAwait(false);
                        return Outcome<T>.Ok(value, response.Headers.ETag);
                    }
                    catch (TransferException exception)
                    {
                        return Outcome<T>.Fail(exception.Failure, exception.Transient);
                    }
                }

                var retryAfter = ReadRetryAfter(response);
                return status switch
                {
                    429 => Outcome<T>.Fail(TransferFailure.RateLimited, transient: true, retryAfter),
                    408 or 500 or 502 or 503 or 504 => Outcome<T>.Fail(TransferFailure.HttpStatus, transient: true, retryAfter),
                    404 or 410 => Outcome<T>.Fail(TransferFailure.HttpStatus, transient: false) with { NotFound = true },
                    _ => Outcome<T>.Fail(TransferFailure.HttpStatus, transient: false)
                };
            }
        }
    }

    /// <summary>Copies the body, failing with <paramref name="overLimit"/> beyond <paramref name="maxBytes"/>.</summary>
    private async Task<long> CopyBodyAsync(
        HttpResponseMessage response,
        Stream destination,
        long maxBytes,
        TransferFailure overLimit,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > maxBytes)
        {
            throw new TransferException(overLimit, transient: false);
        }

        using var inactivity = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Stream source;
        try
        {
            inactivity.CancelAfter(Options.BodyInactivityTimeout);
            source = await response.Content.ReadAsStreamAsync(inactivity.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsReadFailure(exception, cancellationToken))
        {
            throw ReadFailure(inactivity);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            await using (source.ConfigureAwait(false))
            {
                long total = 0;
                while (true)
                {
                    int read;
                    try
                    {
                        inactivity.CancelAfter(Options.BodyInactivityTimeout);
                        read = await source.ReadAsync(buffer.AsMemory(0, BufferSize), inactivity.Token).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (IsReadFailure(exception, cancellationToken))
                    {
                        throw ReadFailure(inactivity);
                    }

                    if (read == 0)
                    {
                        return total;
                    }

                    total += read;
                    if (total > maxBytes)
                    {
                        throw new TransferException(overLimit, transient: false);
                    }

                    // Write errors are the caller's storage problem, not a transfer failure.
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    progress?.Report(total);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private TimeSpan? ReadRetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        TimeSpan? wait = header?.Delta ?? (header?.Date is { } date ? date - _timeProvider.GetUtcNow() : null);
        return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
    }

    private TimeSpan? RetryDelay(int attempt, TimeSpan? retryAfter)
    {
        if (retryAfter is { } requested)
        {
            return requested <= Options.MaxRetryAfter ? requested : null;
        }

        var delays = Options.RetryDelays;
        var baseDelay = delays.Count == 0 ? TimeSpan.Zero : delays[Math.Min(attempt, delays.Count) - 1];
        var jitter = Math.Clamp(Options.NextJitter(), 0, 1) * Options.RetryJitterFraction;
        return baseDelay + (baseDelay * jitter);
    }

    private readonly record struct Outcome<T>(
        T? Value,
        bool NotModified,
        EntityTagHeaderValue? ETag,
        TransferFailure Failure,
        bool Transient,
        TimeSpan? RetryAfter)
    {
        /// <summary>The failure was a final 404 or 410 response.</summary>
        public bool NotFound { get; init; }

        public static Outcome<T> Ok(T value, EntityTagHeaderValue? etag) =>
            new(value, false, etag, TransferFailure.None, false, null);

        public static Outcome<T> NotModifiedOutcome(EntityTagHeaderValue? etag) =>
            new(default, true, etag, TransferFailure.None, false, null);

        public static Outcome<T> Fail(TransferFailure failure, bool transient, TimeSpan? retryAfter = null) =>
            new(default, false, null, failure, transient, retryAfter);
    }
}
