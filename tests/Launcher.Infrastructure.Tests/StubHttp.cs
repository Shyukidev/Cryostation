using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Launcher.Infrastructure.Http;

namespace Launcher.Infrastructure.Tests;

/// <summary>A <see cref="SecureHttpClient"/> that records retry delays instead of sleeping, with no jitter.</summary>
internal sealed class HttpClientHarness : IDisposable
{
    private readonly ConcurrentQueue<TimeSpan> _delays = new();

    public HttpClientHarness(
        HttpMessageHandler handler,
        Func<HttpTransferOptions, HttpTransferOptions>? configure = null,
        TimeProvider? timeProvider = null)
    {
        var options = HttpTransferOptions.Default with
        {
            DelayAsync = (delay, _) =>
            {
                _delays.Enqueue(delay);
                return Task.CompletedTask;
            },
            NextJitter = static () => 0
        };
        Options = configure is null ? options : configure(options);
        Client = new SecureHttpClient(handler, Options, Logger, timeProvider);
    }

    public HttpTransferOptions Options { get; }

    public RecordingLogger<SecureHttpClient> Logger { get; } = new();

    public SecureHttpClient Client { get; }

    public IReadOnlyList<TimeSpan> Delays => [.. _delays];

    public void Dispose() => Client.Dispose();
}

internal sealed record RecordedRequest(Uri Uri, string? IfNoneMatch, string? UserAgent, bool HasAcceptEncoding);

/// <summary>An in-process handler whose responses are scripted per request.</summary>
internal sealed class StubHttpHandler(Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> respond)
    : HttpMessageHandler
{
    private readonly Lock _sync = new();
    private readonly List<RecordedRequest> _requests = [];

    public StubHttpHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond)
        : this((request, index, _) => Task.FromResult(respond(request, index)))
    {
    }

    public IReadOnlyList<RecordedRequest> Requests
    {
        get
        {
            lock (_sync)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>Answers request <c>n</c> with step <c>n</c>; the last step repeats.</summary>
    public static StubHttpHandler Sequence(params Func<HttpResponseMessage>[] steps) =>
        new((_, index) => steps[Math.Min(index, steps.Length - 1)]());

    public static StubHttpHandler Always(Func<HttpResponseMessage> response) => new((_, _) => response());

    /// <summary>Waits until the request is cancelled; <paramref name="entered"/> is set first.</summary>
    public static StubHttpHandler Hanging(TaskCompletionSource? entered = null) =>
        new(async (_, _, cancellationToken) =>
        {
            entered?.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("Unreachable.");
        });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        int index;
        lock (_sync)
        {
            index = _requests.Count;
            _requests.Add(new RecordedRequest(
                request.RequestUri!,
                request.Headers.IfNoneMatch.Count == 0 ? null : request.Headers.IfNoneMatch.ToString(),
                request.Headers.UserAgent.Count == 0 ? null : request.Headers.UserAgent.ToString(),
                request.Headers.AcceptEncoding.Count != 0));
        }

        var response = await respond(request, index, cancellationToken);
        response.RequestMessage = request;
        return response;
    }
}

internal static class StubResponses
{
    public static HttpResponseMessage Ok(byte[] body, string? etag = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        if (etag is not null)
        {
            response.Headers.ETag = new EntityTagHeaderValue(etag);
        }

        return response;
    }

    public static HttpResponseMessage Body(Stream body, long? declaredLength)
    {
        var content = new StreamContent(body);
        content.Headers.ContentLength = declaredLength;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    public static HttpResponseMessage Status(int status) =>
        new((HttpStatusCode)status) { Content = new ByteArrayContent([]) };

    public static HttpResponseMessage Status(int status, TimeSpan retryAfter)
    {
        var response = Status(status);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter);
        return response;
    }

    public static HttpResponseMessage Status(int status, DateTimeOffset retryAfter)
    {
        var response = Status(status);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter);
        return response;
    }

    public static HttpResponseMessage NotModified(string? etag)
    {
        var response = Status(304);
        if (etag is not null)
        {
            response.Headers.ETag = new EntityTagHeaderValue(etag);
        }

        return response;
    }

    public static HttpResponseMessage Redirect(int status, string? location)
    {
        var response = Status(status);
        if (location is not null)
        {
            response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        }

        return response;
    }
}

internal enum BodyEnding
{
    End,
    Fail,
    Stall
}

/// <summary>
/// A non-seekable response body that serves <c>bytesBeforeEnding</c> bytes and then ends,
/// fails with an <see cref="IOException"/>, or waits until the read is cancelled.
/// </summary>
internal sealed class ScriptedBodyStream(byte[] data, int bytesBeforeEnding, BodyEnding ending) : Stream
{
    private readonly TaskCompletionSource _stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _position;

    public ScriptedBodyStream(byte[] data)
        : this(data, data.Length, BodyEnding.End)
    {
    }

    /// <summary>Completes when a read starts waiting in <see cref="BodyEnding.Stall"/> mode.</summary>
    public Task Stalled => _stalled.Task;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var limit = Math.Min(bytesBeforeEnding, data.Length);
        if (_position < limit)
        {
            var count = Math.Min(buffer.Length, limit - _position);
            data.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        switch (ending)
        {
            case BodyEnding.Fail:
                throw new IOException("The test body was cut off.");
            case BodyEnding.Stall:
                _stalled.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            default:
                return 0;
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Counts requests and can hold the first one until released.</summary>
internal sealed class CountingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private readonly TaskCompletionSource _firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _count;

    public int Count => Volatile.Read(ref _count);

    /// <summary>When set, the first request waits for it before it is sent on.</summary>
    public TaskCompletionSource? HoldFirst { get; init; }

    public Task FirstEntered => _firstEntered.Task;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref _count) == 1)
        {
            _firstEntered.TrySetResult();
            if (HoldFirst is not null)
            {
                await HoldFirst.Task.WaitAsync(cancellationToken);
            }
        }

        return await base.SendAsync(request, cancellationToken);
    }
}
