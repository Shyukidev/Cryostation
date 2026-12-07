using System.Net.Http.Headers;
using Launcher.Catalog;
using Launcher.Infrastructure.Downloads;
using Launcher.Infrastructure.Http;

namespace Launcher.Infrastructure.Tests;

/// <summary>
/// Runs the production <see cref="SocketsHttpHandler"/> against a real TLS server on
/// 127.0.0.1, so header handling, certificate checks, and broken connections are tested
/// against the real transport rather than an in-process stub.
/// </summary>
public sealed class SecureHttpClientTransportTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SendsNoCookiesOrCompressionHeadersAndFollowsRedirectsItself()
    {
        var body = "catalog"u8.ToArray();
        await using var server = new LoopbackHttpsServer(request => request.Target == "/start"
            ? new LoopbackResponse { Status = 302, Headers = [new("Location", "/final"), new("Set-Cookie", "session=tracking; Path=/")] }
            : new LoopbackResponse { Body = body, Headers = [new("ETag", "\"abc\""), new("Set-Cookie", "second=1; Path=/")] });
        var options = Options();
        using var client = new SecureHttpClient(server.CreateTrustingHandler(options), options, new RecordingLogger<SecureHttpClient>());

        var first = await client.GetBytesAsync(new Uri(server.BaseUri, "start"), null, 1024, Token);
        var second = await client.GetBytesAsync(new Uri(server.BaseUri, "final"), null, 1024, Token);

        Assert.Equal(HttpFetchStatus.Ok, first.Status);
        Assert.Equal(body, first.Body);
        Assert.Equal("\"abc\"", first.ETag?.Tag);
        Assert.Equal(HttpFetchStatus.Ok, second.Status);
        string[] targets = ["/start", "/final", "/final"];
        Assert.Equal(targets, server.Requests.Select(request => request.Target));
        Assert.All(server.Requests, request =>
        {
            Assert.Equal("GET", request.Method);
            Assert.False(request.Headers.ContainsKey("Cookie"));
            Assert.False(request.Headers.ContainsKey("Accept-Encoding"));
            Assert.Equal(SecureHttpClient.UserAgent.ToString(), request.Headers["User-Agent"]);
        });
    }

    [Fact]
    public async Task SendsTheETagForConditionalRequests()
    {
        await using var server = new LoopbackHttpsServer(request =>
            request.Headers.TryGetValue("If-None-Match", out var tag) && tag == "\"abc\""
                ? new LoopbackResponse { Status = 304, Headers = [new("ETag", "\"abc\"")] }
                : new LoopbackResponse { Body = "catalog"u8.ToArray() });
        var options = Options();
        using var client = new SecureHttpClient(server.CreateTrustingHandler(options), options, new RecordingLogger<SecureHttpClient>());

        var result = await client.GetBytesAsync(server.BaseUri, new EntityTagHeaderValue("\"abc\""), 1024, Token);

        Assert.Equal(HttpFetchStatus.NotModified, result.Status);
        Assert.Equal("\"abc\"", result.ETag?.Tag);
    }

    [Fact]
    public async Task RejectsAnUntrustedCertificateWithoutRetrying()
    {
        await using var server = new LoopbackHttpsServer(_ => new LoopbackResponse { Body = "x"u8.ToArray() });
        var options = Options();
        using var client = new SecureHttpClient(SecureHttpClient.CreateHandler(options), options, new RecordingLogger<SecureHttpClient>());

        var result = await client.GetBytesAsync(server.BaseUri, null, 1024, Token);

        Assert.Equal(HttpFetchStatus.Failed, result.Status);
        Assert.Equal(TransferFailure.Network, result.Failure);
        Assert.Equal(1, server.ConnectionCount);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task RetriesABodyThatEndsBeforeItsContentLength()
    {
        await using var server = new LoopbackHttpsServer(_ => new LoopbackResponse { Body = new byte[100], BodyBytesToSend = 40 });
        var options = Options();
        using var client = new SecureHttpClient(server.CreateTrustingHandler(options), options, new RecordingLogger<SecureHttpClient>());

        var result = await client.GetBytesAsync(server.BaseUri, null, 1024, Token);

        Assert.Equal(TransferFailure.Network, result.Failure);
        Assert.Equal(options.MaxAttempts, server.Requests.Count);
    }

    [Fact]
    public async Task ReportsAResetConnectionAsANetworkFailure()
    {
        await using var server = new LoopbackHttpsServer(_ => new LoopbackResponse
        {
            Body = new byte[100],
            BodyBytesToSend = 40,
            Ending = LoopbackEnding.Reset
        });
        var options = Options() with { MaxAttempts = 1 };
        using var client = new SecureHttpClient(server.CreateTrustingHandler(options), options, new RecordingLogger<SecureHttpClient>());

        var result = await client.GetBytesAsync(server.BaseUri, null, 1024, Token);

        Assert.Equal(TransferFailure.Network, result.Failure);
    }

    [Fact]
    public async Task TimesOutWhenTheServerSendsNoHeaders()
    {
        await using var server = new LoopbackHttpsServer(_ => new LoopbackResponse { StallBeforeHeaders = true });
        var options = Options() with { ResponseHeadersTimeout = TimeSpan.FromSeconds(1), MaxAttempts = 1 };
        using var client = new SecureHttpClient(server.CreateTrustingHandler(options), options, new RecordingLogger<SecureHttpClient>());

        var result = await client.GetBytesAsync(server.BaseUri, null, 1024, Token);

        Assert.Equal(TransferFailure.Timeout, result.Failure);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task TimesOutWhenTheBodyStalls()
    {
        await using var server = new LoopbackHttpsServer(_ => new LoopbackResponse
        {
            Body = new byte[100],
            BodyBytesToSend = 40,
            Ending = LoopbackEnding.Stall
        });
        var options = Options() with { BodyInactivityTimeout = TimeSpan.FromSeconds(1), MaxAttempts = 1 };
        using var client = new SecureHttpClient(server.CreateTrustingHandler(options), options, new RecordingLogger<SecureHttpClient>());

        var result = await client.GetBytesAsync(server.BaseUri, null, 1024, Token);

        Assert.Equal(TransferFailure.Timeout, result.Failure);
    }

    [Theory]
    [InlineData(80)]
    [InlineData(120)]
    public async Task RejectsAConnectionDelimitedBodyOfTheWrongSize(int length)
    {
        await using var server = new LoopbackHttpsServer(_ => new LoopbackResponse
        {
            Body = new byte[length],
            OmitContentLength = true
        });
        var options = Options();
        using var client = new SecureHttpClient(server.CreateTrustingHandler(options), options, new RecordingLogger<SecureHttpClient>());
        using var destination = new MemoryStream();

        var failure = await client.DownloadToAsync(server.BaseUri, destination, 100, null, Token);

        Assert.Equal(TransferFailure.SizeMismatch, failure);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task DownloadsAndVerifiesAFixturePackageOverTls()
    {
        var fixture = TestFixtures.Request("fixture-sta-sample", "1.0.0");
        var package = File.ReadAllBytes(TestFixtures.PackageFile(fixture));
        await using var server = new LoopbackHttpsServer(request => request.Target == "/packages/sta.umod"
            ? new LoopbackResponse { Body = package, Headers = [new("Content-Type", "application/octet-stream")] }
            : new LoopbackResponse { Status = 404 });
        var request = fixture with { PackageUri = new Uri(server.BaseUri, "packages/sta.umod") };
        var options = Options();
        using var directory = new TemporaryDirectory();
        using var http = new SecureHttpClient(server.CreateTrustingHandler(options), options, new RecordingLogger<SecureHttpClient>());
        var downloader = new PackageDownloader(
            Path.Combine(directory.Path, "downloads"),
            http,
            new UmodPackageInspector(),
            new RecordingLogger<PackageDownloader>());

        var result = await downloader.DownloadAsync(request, null, Token);

        Assert.True(result.Succeeded);
        Assert.Equal(package, File.ReadAllBytes(result.PackagePath!));
        Assert.Empty(Directory.EnumerateFileSystemEntries(downloader.StagingDirectory));
    }

    // Security review 2026-12-07 (L3): a server that drips one byte at a time never trips the
    // inactivity timeout; the overall deadline of each attempt ends the transfer. The limits are
    // shortened here so the test is fast; production uses max(10 min, size / 64 KiB/s).
    [Theory]
    [InlineData("download", 1)]
    [InlineData("download", 2)]
    [InlineData("bytes", 1)]
    public async Task ASlowDripTransferEndsAtTheOverallDeadlineOfEachAttempt(string kind, int attempts)
    {
        await using var server = new LoopbackHttpsServer(_ => new LoopbackResponse
        {
            Body = new byte[100_000],
            DripInterval = TimeSpan.FromMilliseconds(20)
        });
        var options = Options() with
        {
            BodyInactivityTimeout = TimeSpan.FromSeconds(30),
            MinAttemptDeadline = TimeSpan.FromMilliseconds(500),
            MinTransferBytesPerSecond = 1024 * 1024 * 1024,
            MaxAttempts = attempts
        };
        var logger = new RecordingLogger<SecureHttpClient>();
        using var client = new SecureHttpClient(server.CreateTrustingHandler(options), options, logger);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var failure = kind == "download"
            ? await client.DownloadToAsync(server.BaseUri, new MemoryStream(), 100_000, null, Token)
            : (await client.GetBytesAsync(server.BaseUri, null, 100_000, Token)).Failure;

        watch.Stop();
        Assert.Equal(TransferFailure.Timeout, failure);
        Assert.Equal(attempts, server.Requests.Count);
        // 100,000 bytes at 20 ms each would take over half an hour; the inactivity timeout never fired.
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(450 * attempts), TimeSpan.FromSeconds(20));
        Assert.Contains(logger.Entries, entry => entry.Contains("overall deadline", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheOverallDeadlineStillLetsTheCallerCancel()
    {
        await using var server = new LoopbackHttpsServer(_ => new LoopbackResponse
        {
            Body = new byte[100_000],
            DripInterval = TimeSpan.FromMilliseconds(20)
        });
        var options = Options() with { MaxAttempts = 1 };
        using var client = new SecureHttpClient(server.CreateTrustingHandler(options), options, new RecordingLogger<SecureHttpClient>());
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.DownloadToAsync(server.BaseUri, new MemoryStream(), 100_000, null, cancel.Token));
    }

    [Fact]
    public async Task TheOverallDeadlineIsMeasuredWithTheInjectedClock()
    {
        await using var server = new LoopbackHttpsServer(_ => new LoopbackResponse
        {
            Body = new byte[100_000],
            DripInterval = TimeSpan.FromMilliseconds(20)
        });
        var options = Options() with { MaxAttempts = 1 };
        var clock = new ImmediateDeadlineClock();
        using var client = new SecureHttpClient(server.CreateTrustingHandler(options), options, new RecordingLogger<SecureHttpClient>(), clock);

        var failure = await client.DownloadToAsync(server.BaseUri, new MemoryStream(), 100_000, null, Token);

        Assert.Equal(TransferFailure.Timeout, failure);
        // The production deadline for 100,000 bytes: the 10-minute minimum.
        Assert.Contains(TimeSpan.FromMinutes(10), clock.Timers);
    }

    [Theory]
    [InlineData(0L, 600)]
    [InlineData(1L, 600)]
    [InlineData(16L * 1024 * 600, 600)]
    [InlineData(16L * 1024 * 601, 601)]
    [InlineData(100L * 1024 * 1024, 6400)]
    [InlineData(long.MaxValue, 7 * 24 * 3600)]
    public void TheAttemptDeadlineIsTenMinutesOrTheSizeAt16KiBPerSecond(long bytes, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), HttpTransferOptions.Default.AttemptDeadlineFor(bytes));
    }

    /// <summary>A clock whose timers fire at once, recording each requested due time.</summary>
    private sealed class ImmediateDeadlineClock : TimeProvider
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<TimeSpan> _timers = new();

        public IReadOnlyCollection<TimeSpan> Timers => [.. _timers];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timers.Enqueue(dueTime);
            return System.CreateTimer(callback, state, TimeSpan.FromMilliseconds(300), period);
        }
    }

    private static HttpTransferOptions Options() => HttpTransferOptions.Default with
    {
        DelayAsync = static (_, _) => Task.CompletedTask,
        NextJitter = static () => 0
    };
}
