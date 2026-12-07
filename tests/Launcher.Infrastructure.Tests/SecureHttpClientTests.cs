using System.Net;
using System.Net.Http.Headers;
using Launcher.Infrastructure.Http;

namespace Launcher.Infrastructure.Tests;

public sealed class SecureHttpClientTests
{
    private const int Limit = 1024;

    // The path and query stand in for private URL parts that must never reach the logs.
    private static readonly Uri SecretUri = new("https://files.example.test/private-path/catalog.json?token=hidden-query");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ReturnsTheBodyAndETagAndIdentifiesTheLauncher()
    {
        var body = "catalog"u8.ToArray();
        var handler = StubHttpHandler.Always(() => StubResponses.Ok(body, "\"v1\""));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(HttpFetchStatus.Ok, result.Status);
        Assert.Equal(body, result.Body);
        Assert.Equal("\"v1\"", result.ETag?.Tag);
        Assert.Equal(TransferFailure.None, result.Failure);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(SecretUri.AbsoluteUri, request.Uri.AbsoluteUri);
        Assert.Null(request.IfNoneMatch);
        Assert.Equal(SecureHttpClient.UserAgent.ToString(), request.UserAgent);
        Assert.False(request.HasAcceptEncoding);
    }

    [Fact]
    public void TheUserAgentNamesTheProductWithoutBuildMetadata()
    {
        var product = SecureHttpClient.UserAgent.Product!;

        Assert.Equal("Cryostation", product.Name);
        Assert.False(string.IsNullOrEmpty(product.Version));
        Assert.DoesNotContain("+", product.Version, StringComparison.Ordinal);
    }

    [Fact]
    public void DoesNotAllowANullUrl()
    {
        Assert.False(SecureHttpClient.IsAllowed(null));
    }

    [Fact]
    public void TheProductionHandlerDisablesRedirectsDecompressionAndCookies()
    {
        using var handler = SecureHttpClient.CreateHandler(HttpTransferOptions.Default with { ConnectTimeout = TimeSpan.FromSeconds(9) });

        Assert.False(handler.AllowAutoRedirect);
        Assert.Equal(DecompressionMethods.None, handler.AutomaticDecompression);
        Assert.False(handler.UseCookies);
        Assert.Equal(TimeSpan.FromSeconds(9), handler.ConnectTimeout);
    }

    [Theory]
    [InlineData("https://files.example.test/catalog.json", true)]
    [InlineData("HTTPS://FILES.EXAMPLE.TEST/catalog.json", true)]
    [InlineData("https://127.0.0.1:8443/catalog.json", true)]
    [InlineData("http://files.example.test/catalog.json", false)]
    [InlineData("https://user@files.example.test/catalog.json", false)]
    [InlineData("https://user:password@files.example.test/catalog.json", false)]
    [InlineData("ftp://files.example.test/catalog.json", false)]
    [InlineData("file:///C:/catalog.json", false)]
    [InlineData("catalog.json", false)]
    public void AllowsOnlyAbsoluteHttpsUrlsWithoutUserInformation(string url, bool allowed)
    {
        Assert.Equal(allowed, SecureHttpClient.IsAllowed(new Uri(url, UriKind.RelativeOrAbsolute)));
    }

    [Theory]
    [InlineData("http://files.example.test/catalog.json")]
    [InlineData("https://user:password@files.example.test/catalog.json")]
    [InlineData("file:///C:/catalog.json")]
    [InlineData("catalog.json")]
    public async Task RejectsDisallowedUrlsWithoutSendingAnything(string url)
    {
        var handler = StubHttpHandler.Always(() => StubResponses.Ok([]));
        using var harness = new HttpClientHarness(handler);
        var uri = new Uri(url, UriKind.RelativeOrAbsolute);
        using var destination = new MemoryStream();

        await Assert.ThrowsAsync<ArgumentException>(() => harness.Client.GetBytesAsync(uri, null, Limit, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Client.DownloadToAsync(uri, destination, 1, null, Token));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void RejectsInvalidOptions()
    {
        using var first = StubHttpHandler.Always(() => StubResponses.Ok([]));
        using var second = StubHttpHandler.Always(() => StubResponses.Ok([]));
        var logger = new RecordingLogger<SecureHttpClient>();

        Assert.Throws<ArgumentOutOfRangeException>(
            () => new SecureHttpClient(first, HttpTransferOptions.Default with { MaxAttempts = 0 }, logger));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new SecureHttpClient(second, HttpTransferOptions.Default with { MaxRedirects = -1 }, logger));
    }

    // Sharp-edges L1: every transfer option is validated, also by the handler factory.
    public static TheoryData<string> InvalidOptionValues => new()
    {
        "connect-zero", "connect-negative", "connect-too-long", "headers-zero", "headers-infinite", "body-zero",
        "body-too-long", "catalog-zero", "catalog-too-long", "attempts-too-many", "redirects-too-many",
        "delays-null", "delays-too-many", "delay-negative", "delay-too-long", "retry-after-negative",
        "retry-after-too-long", "jitter-negative", "jitter-above-one", "jitter-nan", "rate-too-high"
    };

    [Theory]
    [MemberData(nameof(InvalidOptionValues))]
    public void RejectsEveryOptionOutsideItsRange(string variant)
    {
        var d = HttpTransferOptions.Default;
        var options = variant switch
        {
            "connect-zero" => d with { ConnectTimeout = TimeSpan.Zero },
            "connect-negative" => d with { ConnectTimeout = TimeSpan.FromSeconds(-1) },
            "connect-too-long" => d with { ConnectTimeout = HttpTransferOptions.MaxStepTimeout + TimeSpan.FromTicks(1) },
            "headers-zero" => d with { ResponseHeadersTimeout = TimeSpan.Zero },
            "headers-infinite" => d with { ResponseHeadersTimeout = Timeout.InfiniteTimeSpan },
            "body-zero" => d with { BodyInactivityTimeout = TimeSpan.Zero },
            "body-too-long" => d with { BodyInactivityTimeout = TimeSpan.FromHours(1) },
            "catalog-zero" => d with { CatalogTotalTimeout = TimeSpan.Zero },
            "catalog-too-long" => d with { CatalogTotalTimeout = HttpTransferOptions.MaxCatalogTotalTimeout + TimeSpan.FromTicks(1) },
            "attempts-too-many" => d with { MaxAttempts = HttpTransferOptions.MaxAttemptsLimit + 1 },
            "redirects-too-many" => d with { MaxRedirects = HttpTransferOptions.MaxRedirectsLimit + 1 },
            "delays-null" => d with { RetryDelays = null! },
            "delays-too-many" => d with { RetryDelays = Enumerable.Repeat(TimeSpan.FromSeconds(1), HttpTransferOptions.MaxRetryDelayCount + 1).ToArray() },
            "delay-negative" => d with { RetryDelays = [TimeSpan.FromSeconds(-1)] },
            "delay-too-long" => d with { RetryDelays = [TimeSpan.FromHours(1)] },
            "retry-after-negative" => d with { MaxRetryAfter = TimeSpan.FromSeconds(-1) },
            "retry-after-too-long" => d with { MaxRetryAfter = TimeSpan.FromHours(1) },
            "jitter-negative" => d with { RetryJitterFraction = -0.1 },
            "jitter-above-one" => d with { RetryJitterFraction = 1.5 },
            "jitter-nan" => d with { RetryJitterFraction = double.NaN },
            _ => d with { MinTransferBytesPerSecond = HttpTransferOptions.MaxMinTransferBytesPerSecond + 1 }
        };
        using var handler = StubHttpHandler.Always(() => StubResponses.Ok([]));

        Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SecureHttpClient(handler, options, new RecordingLogger<SecureHttpClient>()));
        Assert.Throws<ArgumentOutOfRangeException>(() => SecureHttpClient.CreateHandler(options));
    }

    [Fact]
    public void TheDefaultsAndTheRangeBoundsAreAccepted()
    {
        HttpTransferOptions.Default.Validate();
        (HttpTransferOptions.Default with
        {
            ConnectTimeout = HttpTransferOptions.MaxStepTimeout,
            ResponseHeadersTimeout = TimeSpan.FromTicks(1),
            CatalogTotalTimeout = HttpTransferOptions.MaxCatalogTotalTimeout,
            MaxAttempts = HttpTransferOptions.MaxAttemptsLimit,
            MaxRedirects = 0,
            RetryDelays = [],
            MaxRetryAfter = TimeSpan.Zero,
            RetryJitterFraction = 1,
            MinTransferBytesPerSecond = 1
        }).Validate();

        // The test hooks that remove back-off are not part of the public policy.
        Assert.Null(typeof(HttpTransferOptions).GetProperty("DelayAsync"));
        Assert.Null(typeof(HttpTransferOptions).GetProperty("NextJitter"));
    }

    // Differential review L3: the speed floor is 16 KiB/s, with the 10-minute minimum and the 7-day cap.
    [Theory]
    [InlineData(0L, 600L)]
    [InlineData(1024L * 1024, 600L)]
    [InlineData(600L * 16 * 1024, 600L)]
    [InlineData((600L * 16 * 1024) + 1, 601L)]
    [InlineData(1024L * 1024 * 1024, 65536L)]
    [InlineData(4L * 1024 * 1024 * 1024, 262144L)]
    [InlineData(long.MaxValue, 604800L)]
    public void TheAttemptDeadlineGrowsWithTheSizeAtSixteenKiBPerSecondUpToSevenDays(long maxBytes, long seconds)
    {
        Assert.Equal(16 * 1024, HttpTransferOptions.Default.MinTransferBytesPerSecond);
        Assert.Equal(TimeSpan.FromMinutes(10), HttpTransferOptions.Default.MinAttemptDeadline);
        Assert.Equal(TimeSpan.FromSeconds(seconds), HttpTransferOptions.Default.AttemptDeadlineFor(maxBytes));
    }

    // Security review 2026-12-07 (follow-up): the attempt deadline must be positive and within the cap.
    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(-10_000_000L)]
    public void RejectsAMinimumAttemptDeadlineThatIsNotPositive(long ticks)
    {
        using var handler = StubHttpHandler.Always(() => StubResponses.Ok([]));

        Assert.Throws<ArgumentOutOfRangeException>(() => new SecureHttpClient(
            handler,
            HttpTransferOptions.Default with { MinAttemptDeadline = TimeSpan.FromTicks(ticks) },
            new RecordingLogger<SecureHttpClient>()));
    }

    [Fact]
    public void RejectsAMinimumAttemptDeadlineAboveTheMaximumAndAZeroTransferRate()
    {
        using var first = StubHttpHandler.Always(() => StubResponses.Ok([]));
        using var second = StubHttpHandler.Always(() => StubResponses.Ok([]));
        var logger = new RecordingLogger<SecureHttpClient>();

        Assert.Throws<ArgumentOutOfRangeException>(() => new SecureHttpClient(
            first,
            HttpTransferOptions.Default with { MinAttemptDeadline = HttpTransferOptions.MaxAttemptDeadline + TimeSpan.FromTicks(1) },
            logger));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SecureHttpClient(
            second,
            HttpTransferOptions.Default with { MinTransferBytesPerSecond = 0 },
            logger));

        // The bounds themselves are accepted.
        using var smallest = new SecureHttpClient(
            StubHttpHandler.Always(() => StubResponses.Ok([])),
            HttpTransferOptions.Default with { MinAttemptDeadline = TimeSpan.FromTicks(1) },
            logger);
        using var largest = new SecureHttpClient(
            StubHttpHandler.Always(() => StubResponses.Ok([])),
            HttpTransferOptions.Default with { MinAttemptDeadline = HttpTransferOptions.MaxAttemptDeadline },
            logger);
        Assert.Equal(HttpTransferOptions.MaxAttemptDeadline, largest.Options.MinAttemptDeadline);
    }

    [Fact]
    public async Task ReturnsNotModifiedForAMatchingConditionalRequest()
    {
        var handler = StubHttpHandler.Always(() => StubResponses.NotModified("\"v2\""));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, new EntityTagHeaderValue("\"v1\""), Limit, Token);

        Assert.Equal(HttpFetchStatus.NotModified, result.Status);
        Assert.Null(result.Body);
        Assert.Equal("\"v2\"", result.ETag?.Tag);
        Assert.Equal("\"v1\"", Assert.Single(handler.Requests).IfNoneMatch);
    }

    [Fact]
    public async Task TreatsAnUnconditional304AsAPermanentFailure()
    {
        var handler = StubHttpHandler.Always(() => StubResponses.NotModified(null));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(HttpFetchStatus.Failed, result.Status);
        Assert.Equal(TransferFailure.HttpStatus, result.Failure);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task FollowsARelativeRedirectAndDropsItsFragment(int status)
    {
        var body = "moved"u8.ToArray();
        var handler = StubHttpHandler.Sequence(
            () => StubResponses.Redirect(status, "/moved/catalog.json?v=2#section"),
            () => StubResponses.Ok(body));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(HttpFetchStatus.Ok, result.Status);
        Assert.Equal(body, result.Body);
        string[] expected = [SecretUri.AbsoluteUri, "https://files.example.test/moved/catalog.json?v=2"];
        Assert.Equal(expected, handler.Requests.Select(request => request.Uri.AbsoluteUri));
    }

    [Fact]
    public async Task FollowsAnHttpsRedirectToAnotherHostAndLogsHostsOnly()
    {
        var handler = StubHttpHandler.Sequence(
            () => StubResponses.Redirect(302, "https://cdn.example.test/secret-blob-path?signature=hidden-signature"),
            () => StubResponses.Ok("x"u8.ToArray()));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(HttpFetchStatus.Ok, result.Status);
        Assert.Equal("cdn.example.test", handler.Requests[1].Uri.Host);
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains("cdn.example.test", StringComparison.Ordinal));
        harness.Logger.AssertNoEntryContains("private-path", "hidden-query", "secret-blob-path", "hidden-signature");
    }

    [Theory]
    [InlineData("http://files.example.test/catalog.json")]
    [InlineData("https://user:password@files.example.test/catalog.json")]
    [InlineData("ftp://files.example.test/catalog.json")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData(null)]
    public async Task RejectsAnUnsafeOrMissingRedirectTarget(string? location)
    {
        var handler = StubHttpHandler.Always(() => StubResponses.Redirect(302, location));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(HttpFetchStatus.Failed, result.Status);
        Assert.Equal(TransferFailure.RedirectRejected, result.Failure);
        Assert.Single(handler.Requests);
        Assert.Empty(harness.Delays);
        harness.Logger.AssertNoEntryContains("password", "win.ini");
    }

    [Fact]
    public async Task FollowsUpToTheRedirectLimit()
    {
        var limit = HttpTransferOptions.Default.MaxRedirects;
        var handler = new StubHttpHandler((_, index) =>
            index < limit ? StubResponses.Redirect(302, $"/hop-{index + 1}") : StubResponses.Ok("x"u8.ToArray()));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(HttpFetchStatus.Ok, result.Status);
        Assert.Equal(limit + 1, handler.Requests.Count);
    }

    [Fact]
    public async Task RejectsARedirectBeyondTheLimitWithoutRetrying()
    {
        var handler = new StubHttpHandler((_, index) => StubResponses.Redirect(302, $"/hop-{index + 1}"));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(TransferFailure.RedirectRejected, result.Failure);
        Assert.Equal(HttpTransferOptions.Default.MaxRedirects + 1, handler.Requests.Count);
        Assert.Empty(harness.Delays);
    }

    [Fact]
    public async Task RetriesTransientStatusesWithBackoff()
    {
        var body = "ok"u8.ToArray();
        var handler = StubHttpHandler.Sequence(
            () => StubResponses.Status(503),
            () => StubResponses.Status(503),
            () => StubResponses.Ok(body));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(HttpFetchStatus.Ok, result.Status);
        Assert.Equal(body, result.Body);
        Assert.Equal(3, handler.Requests.Count);
        TimeSpan[] expected = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];
        Assert.Equal(expected, harness.Delays);
    }

    [Theory]
    [InlineData(408)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task ReportsATransientStatusAfterTheLastAttempt(int status)
    {
        var handler = StubHttpHandler.Always(() => StubResponses.Status(status));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(HttpFetchStatus.Failed, result.Status);
        Assert.Equal(TransferFailure.HttpStatus, result.Failure);
        Assert.Equal(HttpTransferOptions.Default.MaxAttempts, handler.Requests.Count);
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains("files.example.test", StringComparison.Ordinal));
        harness.Logger.AssertNoEntryContains("private-path", "hidden-query");
    }

    [Theory]
    [InlineData(204)]
    [InlineData(206)]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(410)]
    [InlineData(501)]
    public async Task DoesNotRetryPermanentStatuses(int status)
    {
        var handler = StubHttpHandler.Always(() => StubResponses.Status(status));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(HttpFetchStatus.Failed, result.Status);
        Assert.Equal(TransferFailure.HttpStatus, result.Failure);
        Assert.Equal(status is 404 or 410, result.NotFound);
        Assert.Single(handler.Requests);
        Assert.Empty(harness.Delays);
    }

    // Only a final "not there" answer is NotFound; a transient status or a network failure never is.
    [Theory]
    [InlineData("server-error")]
    [InlineData("network")]
    [InlineData("redirect-to-missing")]
    public async Task NotFoundIsReportedOnlyForAFinal404Or410(string scenario)
    {
        var handler = scenario switch
        {
            "server-error" => StubHttpHandler.Always(() => StubResponses.Status(503)),
            "network" => new StubHttpHandler((_, _) => throw new HttpRequestException("The network is unavailable.")),
            _ => StubHttpHandler.Sequence(
                () => StubResponses.Redirect(302, "https://files.example.test/elsewhere.json"),
                () => StubResponses.Status(404))
        };
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(HttpFetchStatus.Failed, result.Status);
        Assert.Equal(scenario == "redirect-to-missing", result.NotFound);
    }

    [Theory]
    [InlineData(0.0, 1000, 2000)]
    [InlineData(0.5, 1125, 2250)]
    [InlineData(1.0, 1250, 2500)]
    [InlineData(7.0, 1250, 2500)]
    [InlineData(-3.0, 1000, 2000)]
    public async Task AddsBoundedJitterToTheBackoff(double jitter, int firstMilliseconds, int secondMilliseconds)
    {
        var handler = StubHttpHandler.Always(() => StubResponses.Status(500));
        using var harness = new HttpClientHarness(handler, options => options with { NextJitter = () => jitter });

        await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        TimeSpan[] expected = [TimeSpan.FromMilliseconds(firstMilliseconds), TimeSpan.FromMilliseconds(secondMilliseconds)];
        Assert.Equal(expected, harness.Delays);
    }

    [Fact]
    public async Task ReportsRateLimitingAfterTheLastAttempt()
    {
        var handler = StubHttpHandler.Always(() => StubResponses.Status(429));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(TransferFailure.RateLimited, result.Failure);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task HonorsARetryAfterDelay()
    {
        var handler = StubHttpHandler.Sequence(
            () => StubResponses.Status(429, TimeSpan.FromSeconds(7)),
            () => StubResponses.Ok("ok"u8.ToArray()));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(HttpFetchStatus.Ok, result.Status);
        Assert.Equal(TimeSpan.FromSeconds(7), Assert.Single(harness.Delays));
    }

    [Fact]
    public async Task HonorsARetryAfterDate()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero));
        var handler = StubHttpHandler.Sequence(
            () => StubResponses.Status(503, time.Now.AddSeconds(12)),
            () => StubResponses.Ok("ok"u8.ToArray()));
        using var harness = new HttpClientHarness(handler, timeProvider: time);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(HttpFetchStatus.Ok, result.Status);
        Assert.Equal(TimeSpan.FromSeconds(12), Assert.Single(harness.Delays));
    }

    [Fact]
    public async Task TreatsAPastRetryAfterDateAsNoWait()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero));
        var handler = StubHttpHandler.Sequence(
            () => StubResponses.Status(503, time.Now.AddMinutes(-5)),
            () => StubResponses.Ok("ok"u8.ToArray()));
        using var harness = new HttpClientHarness(handler, timeProvider: time);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(HttpFetchStatus.Ok, result.Status);
        Assert.Equal(TimeSpan.Zero, Assert.Single(harness.Delays));
    }

    [Fact]
    public async Task FailsWithoutRetryingWhenRetryAfterExceedsTheLimit()
    {
        var handler = StubHttpHandler.Always(() => StubResponses.Status(503, TimeSpan.FromSeconds(31)));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(TransferFailure.HttpStatus, result.Failure);
        Assert.Single(handler.Requests);
        Assert.Empty(harness.Delays);
    }

    [Fact]
    public async Task RetriesNetworkFailures()
    {
        var handler = new StubHttpHandler((_, index) =>
            index < 2 ? throw new HttpRequestException("The connection was refused.") : StubResponses.Ok("ok"u8.ToArray()));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(HttpFetchStatus.Ok, result.Status);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task DoesNotRetryTlsFailures()
    {
        var handler = StubHttpHandler.Always(
            () => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "The certificate was rejected."));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(TransferFailure.Network, result.Failure);
        Assert.Single(handler.Requests);
        Assert.Empty(harness.Delays);
    }

    [Fact]
    public async Task TimesOutWaitingForResponseHeaders()
    {
        var handler = StubHttpHandler.Hanging();
        using var harness = new HttpClientHarness(
            handler,
            options => options with { ResponseHeadersTimeout = TimeSpan.FromMilliseconds(100), MaxAttempts = 2 });

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(TransferFailure.Timeout, result.Failure);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task TimesOutWhenTheBodyStalls()
    {
        var data = new byte[100];
        var handler = StubHttpHandler.Always(
            () => StubResponses.Body(new ScriptedBodyStream(data, 10, BodyEnding.Stall), data.Length));
        using var harness = new HttpClientHarness(
            handler,
            options => options with { BodyInactivityTimeout = TimeSpan.FromMilliseconds(100), MaxAttempts = 2 });

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(TransferFailure.Timeout, result.Failure);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task RetriesABodyThatIsCutOff()
    {
        var data = Bytes(100);
        var handler = StubHttpHandler.Sequence(
            () => StubResponses.Body(new ScriptedBodyStream(data, 40, BodyEnding.Fail), data.Length),
            () => StubResponses.Ok(data));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(HttpFetchStatus.Ok, result.Status);
        Assert.Equal(data, result.Body);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ReportsANetworkFailureWhenEveryBodyIsCutOff()
    {
        var data = Bytes(100);
        var handler = StubHttpHandler.Always(
            () => StubResponses.Body(new ScriptedBodyStream(data, 40, BodyEnding.Fail), data.Length));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, Limit, Token);

        Assert.Equal(TransferFailure.Network, result.Failure);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task RejectsADeclaredBodyOverTheLimit()
    {
        var handler = StubHttpHandler.Always(() => StubResponses.Ok(new byte[11]));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, 10, Token);

        Assert.Equal(TransferFailure.TooLarge, result.Failure);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RejectsAnUndeclaredBodyOverTheLimit()
    {
        var handler = StubHttpHandler.Always(() => StubResponses.Body(new ScriptedBodyStream(new byte[11]), null));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, 10, Token);

        Assert.Equal(TransferFailure.TooLarge, result.Failure);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AcceptsAnUndeclaredBodyExactlyAtTheLimit()
    {
        var data = Bytes(10);
        var handler = StubHttpHandler.Always(() => StubResponses.Body(new ScriptedBodyStream(data), null));
        using var harness = new HttpClientHarness(handler);

        var result = await harness.Client.GetBytesAsync(SecretUri, null, 10, Token);

        Assert.Equal(HttpFetchStatus.Ok, result.Status);
        Assert.Equal(data, result.Body);
    }

    [Fact]
    public async Task PropagatesCallerCancellationWhileWaitingForHeaders()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = StubHttpHandler.Hanging(entered);
        using var harness = new HttpClientHarness(handler);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var fetch = harness.Client.GetBytesAsync(SecretUri, null, Limit, cancellation.Token);
        await entered.Task.WaitAsync(Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch);
        Assert.Single(handler.Requests);
        Assert.Empty(harness.Delays);
    }

    [Fact]
    public async Task PropagatesCallerCancellationWhileReadingTheBody()
    {
        var body = new ScriptedBodyStream(new byte[100], 10, BodyEnding.Stall);
        var handler = StubHttpHandler.Always(() => StubResponses.Body(body, 100));
        using var harness = new HttpClientHarness(handler);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var fetch = harness.Client.GetBytesAsync(SecretUri, null, Limit, cancellation.Token);
        await body.Stalled.WaitAsync(Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task DownloadsExactlyTheExpectedBytesWithProgress()
    {
        var data = Bytes(1000);
        var handler = StubHttpHandler.Always(() => StubResponses.Ok(data));
        using var harness = new HttpClientHarness(handler);
        using var destination = new MemoryStream();
        var progress = new RecordingProgress<long>();

        var failure = await harness.Client.DownloadToAsync(SecretUri, destination, data.Length, progress, Token);

        Assert.Equal(TransferFailure.None, failure);
        Assert.Equal(data, destination.ToArray());
        long[] expected = [0, data.Length];
        Assert.Equal(expected, progress.Values);
    }

    [Theory]
    [InlineData(999)]
    [InlineData(1001)]
    public async Task RejectsADeclaredLengthThatDiffersFromTheExpectedSize(int actualLength)
    {
        var handler = StubHttpHandler.Always(() => StubResponses.Ok(new byte[actualLength]));
        using var harness = new HttpClientHarness(handler);
        using var destination = new MemoryStream();

        var failure = await harness.Client.DownloadToAsync(SecretUri, destination, 1000, null, Token);

        Assert.Equal(TransferFailure.SizeMismatch, failure);
        Assert.Single(handler.Requests);
        Assert.Equal(0, destination.Length);
    }

    [Theory]
    [InlineData(999)]
    [InlineData(1001)]
    public async Task RejectsAnUndeclaredBodyOfTheWrongSize(int actualLength)
    {
        var handler = StubHttpHandler.Always(
            () => StubResponses.Body(new ScriptedBodyStream(new byte[actualLength]), null));
        using var harness = new HttpClientHarness(handler);
        using var destination = new MemoryStream();

        var failure = await harness.Client.DownloadToAsync(SecretUri, destination, 1000, null, Token);

        Assert.Equal(TransferFailure.SizeMismatch, failure);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RestartsTheDestinationOnEveryAttempt()
    {
        var data = Bytes(100);
        var handler = StubHttpHandler.Sequence(
            () => StubResponses.Body(new ScriptedBodyStream(data, 60, BodyEnding.Fail), data.Length),
            () => StubResponses.Ok(data));
        using var harness = new HttpClientHarness(handler);
        using var destination = new MemoryStream();
        destination.Write(Bytes(500));
        var progress = new RecordingProgress<long>();

        var failure = await harness.Client.DownloadToAsync(SecretUri, destination, data.Length, progress, Token);

        Assert.Equal(TransferFailure.None, failure);
        Assert.Equal(data, destination.ToArray());
        long[] expected = [0, 60, 0, 100];
        Assert.Equal(expected, progress.Values);
    }

    [Fact]
    public async Task PropagatesDestinationWriteFailures()
    {
        var handler = StubHttpHandler.Always(() => StubResponses.Ok(new byte[100]));
        using var harness = new HttpClientHarness(handler);
        using var destination = new FailingWriteStream();

        await Assert.ThrowsAsync<IOException>(() => harness.Client.DownloadToAsync(SecretUri, destination, 100, null, Token));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RequiresAWritableSeekableDestination()
    {
        var handler = StubHttpHandler.Always(() => StubResponses.Ok(new byte[10]));
        using var harness = new HttpClientHarness(handler);
        using var readOnly = new MemoryStream(new byte[10], writable: false);
        using var nonSeekable = new ScriptedBodyStream([]);

        await Assert.ThrowsAsync<ArgumentException>(() => harness.Client.DownloadToAsync(SecretUri, readOnly, 10, null, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Client.DownloadToAsync(SecretUri, nonSeekable, 10, null, Token));
        Assert.Empty(handler.Requests);
    }

    private static byte[] Bytes(int length)
    {
        var data = new byte[length];
        for (var index = 0; index < length; index++)
        {
            data[index] = (byte)(index * 7);
        }

        return data;
    }

    private sealed class FailingWriteStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("The disk is full."));

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromException(new IOException("The disk is full."));
    }
}
