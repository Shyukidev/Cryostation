using Launcher.Catalog;
using Launcher.Core.Catalog;
using Launcher.Infrastructure.Catalog;
using Launcher.Infrastructure.Http;

namespace Launcher.Infrastructure.Tests;

public sealed class CatalogServiceTests
{
    // The path and query stand in for private URL parts that must never reach the logs.
    private static readonly Uri SecretUri = new("https://catalog.example.test/private-path/catalog.json?token=hidden-query");

    private static readonly DateTimeOffset Start = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    public static TheoryData<string, CatalogFailureKind> TransferFailures => new()
    {
        { "not-found", CatalogFailureKind.HttpStatus },
        { "server-error", CatalogFailureKind.HttpStatus },
        { "rate-limited", CatalogFailureKind.RateLimited },
        { "insecure-redirect", CatalogFailureKind.RedirectRejected },
        { "too-large", CatalogFailureKind.TooLarge },
        { "network", CatalogFailureKind.Network },
        { "headers-timeout", CatalogFailureKind.Timeout }
    };

    public static TheoryData<string> CorruptCaches => new()
    {
        "hash-mismatch",
        "invalid-document",
        "revision-mismatch",
        "incomplete",
        "malformed-state",
        "oversized-state",
        "string-revision",
        "lone-surrogate-etag"
    };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ANotConfiguredSourceReturnsTheSharedResultWithoutRequests()
    {
        var handler = StubHttpHandler.Always(() => StubResponses.Ok(TestFixtures.CatalogBytes()));
        using var harness = new ServiceHarness(handler, source: CatalogSourceConfiguration.NotConfigured);

        var result = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Same(CatalogLoadResult.NotConfigured, result);
        Assert.Same(CatalogSourceInfo.NotConfigured, harness.Service.Source);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task TheLoadedResultIsReadWithoutAnyRequestBeforeAndAfterALoad()
    {
        var handler = StubHttpHandler.Always(() => StubResponses.Ok(TestFixtures.CatalogBytes(), "\"v1\""));
        using var harness = new ServiceHarness(handler);
        Launcher.Core.Catalog.ICatalogService service = harness.Service;

        // A session that has not loaded the catalog has none; asking does not load it.
        Assert.Null(service.LoadedResult);
        Assert.Null(service.LoadedResult);
        Assert.Empty(handler.Requests);

        var loaded = await service.LoadAsync(refresh: false, Token);

        Assert.Same(loaded, service.LoadedResult);
        Assert.Single(handler.Requests);

        // A refresh replaces it; reading it again still requests nothing.
        var refreshed = await service.LoadAsync(refresh: true, Token);
        Assert.Same(refreshed, service.LoadedResult);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public void ACatalogServiceThatKeepsNoResultReportsNoneLoaded()
    {
        // The interface's own answer: a caller that may not use the network gets no catalog.
        Launcher.Core.Catalog.ICatalogService service = new ResultlessCatalogService();

        Assert.Null(service.LoadedResult);
    }

    private sealed class ResultlessCatalogService : Launcher.Core.Catalog.ICatalogService
    {
        public CatalogSourceInfo Source => CatalogSourceInfo.NotConfigured;

        public Task<CatalogLoadResult> LoadAsync(bool refresh, CancellationToken cancellationToken) =>
            Task.FromResult(CatalogLoadResult.NotConfigured);
    }

    [Fact]
    public async Task LoadsAValidCatalogOnceAndCachesIt()
    {
        var document = TestFixtures.CatalogBytes();
        var handler = StubHttpHandler.Always(() => StubResponses.Ok(document, "\"v1\""));
        using var harness = new ServiceHarness(handler);

        var first = await harness.Service.LoadAsync(refresh: false, Token);
        var second = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, first.Status);
        Assert.Equal(CatalogFailureKind.None, first.Failure);
        Assert.Equal(CatalogTrust.Unsigned, first.Trust);
        Assert.Equal(Start, first.RetrievedAt);
        Assert.Equal(TestFixtures.Catalog.Mods.Count, first.Snapshot!.Mods.Count);
        Assert.Same(first, second);
        Assert.Null(Assert.Single(handler.Requests).IfNoneMatch);
        Assert.Equal(new CatalogSourceInfo(CatalogSourceKind.Remote, "catalog.example.test"), harness.Service.Source);
        var cached = harness.Cache.Read()!;
        Assert.Equal(document, cached.Document);
        Assert.Equal(TestFixtures.Sha256(document), cached.Sha256);
        Assert.Equal(TestFixtures.Revision(document), cached.Revision);
        Assert.Equal("\"v1\"", cached.ETag);
        Assert.Equal(Start, cached.RetrievedAt);
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains("catalog.example.test", StringComparison.Ordinal));
        harness.AssertLogsShowOnlyTheHost();
    }

    [Fact]
    public async Task AFailedLoadIsRememberedUntilARefresh()
    {
        var handler = StubHttpHandler.Sequence(
            () => StubResponses.Status(404),
            () => StubResponses.Ok(TestFixtures.CatalogBytes()));
        using var harness = new ServiceHarness(handler);

        var failed = await harness.Service.LoadAsync(refresh: false, Token);
        var remembered = await harness.Service.LoadAsync(refresh: false, Token);
        var refreshed = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.Failed, failed.Status);
        Assert.Same(failed, remembered);
        Assert.Equal(CatalogLoadStatus.Loaded, refreshed.Status);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("\"v2\"", "\"v2\"")]
    [InlineData(null, "\"v1\"")]
    public async Task ARefreshRevalidatesWithTheStoredETag(string? newETag, string expectedETag)
    {
        var handler = StubHttpHandler.Sequence(
            () => StubResponses.Ok(TestFixtures.CatalogBytes(), "\"v1\""),
            () => StubResponses.NotModified(newETag));
        using var harness = new ServiceHarness(handler);
        var first = await harness.Service.LoadAsync(refresh: false, Token);
        var later = Start.AddHours(1);
        harness.Time.Now = later;

        var refreshed = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, refreshed.Status);
        Assert.Same(first.Snapshot, refreshed.Snapshot);
        Assert.Equal(later, refreshed.RetrievedAt);
        Assert.Equal("\"v1\"", handler.Requests[1].IfNoneMatch);
        var cached = harness.Cache.Read()!;
        Assert.Equal(expectedETag, cached.ETag);
        Assert.Equal(later, cached.RetrievedAt);
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains("unchanged", StringComparison.Ordinal));
        harness.AssertLogsShowOnlyTheHost();
    }

    [Fact]
    public async Task TheCatalogAndItsETagSurviveARestart()
    {
        using var temp = new TemporaryDirectory();
        var document = TestFixtures.CatalogBytes();
        using (var session = new ServiceHarness(
            StubHttpHandler.Always(() => StubResponses.Ok(document, "\"v1\"")),
            new FileCatalogCache(temp.Path)))
        {
            await session.Service.LoadAsync(refresh: false, Token);
        }

        var handler = StubHttpHandler.Always(() => StubResponses.NotModified(null));
        using var restarted = new ServiceHarness(handler, new FileCatalogCache(temp.Path));
        restarted.Time.Now = Start.AddDays(1);

        var result = await restarted.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
        Assert.Equal(TestFixtures.Revision(document), result.Snapshot!.Revision);
        Assert.Equal(Start.AddDays(1), result.RetrievedAt);
        Assert.Equal("\"v1\"", Assert.Single(handler.Requests).IfNoneMatch);
    }

    [Fact]
    public async Task AnInvalidDocumentFailsWhenNothingIsCached()
    {
        var handler = StubHttpHandler.Always(() => StubResponses.Ok("{\"schemaVersion\": 99}"u8.ToArray()));
        using var harness = new ServiceHarness(handler);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadResult.Failed(CatalogFailureKind.InvalidDocument, CatalogTrust.Unsigned), result);
        Assert.Null(harness.Cache.Read());
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains("is invalid", StringComparison.Ordinal));
        harness.AssertLogsShowOnlyTheHost();
    }

    [Fact]
    public async Task AnInvalidDocumentFallsBackToTheAcceptedCatalog()
    {
        var handler = StubHttpHandler.Sequence(
            () => StubResponses.Ok(TestFixtures.CatalogBytes(), "\"v1\""),
            () => StubResponses.Ok("not json"u8.ToArray(), "\"v2\""));
        using var harness = new ServiceHarness(handler);
        var first = await harness.Service.LoadAsync(refresh: false, Token);
        harness.Time.Now = Start.AddHours(1);

        var result = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogFailureKind.InvalidDocument, result.Failure);
        Assert.Same(first.Snapshot, result.Snapshot);
        Assert.Equal(Start, result.RetrievedAt);
        var cached = harness.Cache.Read()!;
        Assert.Equal("\"v1\"", cached.ETag);
        Assert.Equal(Start, cached.RetrievedAt);
    }

    [Theory]
    [MemberData(nameof(TransferFailures))]
    public async Task ReportsATransferFailureWhenNothingIsCached(string scenario, CatalogFailureKind expected)
    {
        using var harness = new ServiceHarness(FailingHandler(scenario), configure: ShortHeadersTimeout);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadResult.Failed(expected, CatalogTrust.Unsigned), result);
        Assert.Null(harness.Cache.Read());
        harness.AssertLogsShowOnlyTheHost();
    }

    [Theory]
    [MemberData(nameof(TransferFailures))]
    public async Task FallsBackToTheCachedCatalogAfterATransferFailure(string scenario, CatalogFailureKind expected)
    {
        var cache = new InMemoryCatalogCache();
        var document = TestFixtures.CatalogBytes();
        var retrievedAt = Start.AddDays(-1);
        var entry = new CatalogCacheEntry(
            document, TestFixtures.Sha256(document), TestFixtures.Revision(document), "\"v1\"", retrievedAt);
        cache.Write(entry);
        using var harness = new ServiceHarness(FailingHandler(scenario), cache, configure: ShortHeadersTimeout);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(expected, result.Failure);
        Assert.Equal(TestFixtures.Revision(document), result.Snapshot!.Revision);
        Assert.Equal(retrievedAt, result.RetrievedAt);
        Assert.Equal(CatalogTrust.Unsigned, result.Trust);
        Assert.Same(entry, cache.Read());
        harness.AssertLogsShowOnlyTheHost();
    }

    [Fact]
    public async Task RejectsAnOlderRevisionAndKeepsTheAcceptedOne()
    {
        var cache = new InMemoryCatalogCache();
        var older = TestFixtures.CatalogBytes();
        var newerRevision = TestFixtures.Revision(older) + 1;
        var newer = TestFixtures.WithRevision(older, newerRevision);
        var entry = new CatalogCacheEntry(newer, TestFixtures.Sha256(newer), newerRevision, "\"v2\"", Start.AddDays(-1));
        cache.Write(entry);
        var handler = StubHttpHandler.Always(() => StubResponses.Ok(TestFixtures.CatalogBytes(), "\"v1\""));
        using var harness = new ServiceHarness(handler, cache);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogFailureKind.Rollback, result.Failure);
        Assert.Equal(newerRevision, result.Snapshot!.Revision);
        Assert.Equal(Start.AddDays(-1), result.RetrievedAt);
        Assert.Same(entry, cache.Read());
        Assert.Contains(harness.Logger.Entries, logged => logged.Contains("does not supersede", StringComparison.Ordinal));
        harness.AssertLogsShowOnlyTheHost();
    }

    [Fact]
    public async Task RejectsDifferentContentWithTheSameRevision()
    {
        var cache = new InMemoryCatalogCache();
        var accepted = TestFixtures.CatalogBytes();
        var entry = new CatalogCacheEntry(
            accepted, TestFixtures.Sha256(accepted), TestFixtures.Revision(accepted), "\"v1\"", Start.AddDays(-1));
        cache.Write(entry);
        var changed = TestFixtures.WithLaterPublishedAt(accepted);
        using var harness = new ServiceHarness(StubHttpHandler.Always(() => StubResponses.Ok(changed, "\"v2\"")), cache);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogFailureKind.Rollback, result.Failure);
        Assert.Same(entry, cache.Read());
    }

    [Fact]
    public async Task AcceptsTheSameDocumentAgain()
    {
        var cache = new InMemoryCatalogCache();
        var document = TestFixtures.CatalogBytes();
        var revision = TestFixtures.Revision(document);
        cache.Write(new CatalogCacheEntry(document, TestFixtures.Sha256(document), revision, "\"old\"", Start.AddDays(-1)));
        using var harness = new ServiceHarness(StubHttpHandler.Always(() => StubResponses.Ok(document, "\"new\"")), cache);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
        Assert.Equal(Start, result.RetrievedAt);
        var cached = cache.Read()!;
        Assert.Equal("\"new\"", cached.ETag);
        Assert.Equal(Start, cached.RetrievedAt);
    }

    [Fact]
    public async Task AcceptsANewerRevision()
    {
        var cache = new InMemoryCatalogCache();
        var document = TestFixtures.CatalogBytes();
        var revision = TestFixtures.Revision(document);
        cache.Write(new CatalogCacheEntry(document, TestFixtures.Sha256(document), revision, "\"v1\"", Start.AddDays(-1)));
        var newerRevision = revision + 1;
        var newer = TestFixtures.WithRevision(document, newerRevision);
        using var harness = new ServiceHarness(StubHttpHandler.Always(() => StubResponses.Ok(newer, "\"v2\"")), cache);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
        Assert.Equal(newerRevision, result.Snapshot!.Revision);
        var cached = cache.Read()!;
        Assert.Equal(newer, cached.Document);
        Assert.Equal(TestFixtures.Sha256(newer), cached.Sha256);
        Assert.Equal(newerRevision, cached.Revision);
        Assert.Equal("\"v2\"", cached.ETag);
    }

    [Fact]
    public async Task TheRollbackHighWaterMarkSurvivesARestart()
    {
        using var temp = new TemporaryDirectory();
        var current = TestFixtures.CatalogBytes();
        var newerRevision = TestFixtures.Revision(current) + 1;
        var newer = TestFixtures.WithRevision(current, newerRevision);
        using (var session = new ServiceHarness(
            StubHttpHandler.Always(() => StubResponses.Ok(newer)),
            new FileCatalogCache(temp.Path)))
        {
            Assert.Equal(CatalogLoadStatus.Loaded, (await session.Service.LoadAsync(refresh: false, Token)).Status);
        }

        using var restarted = new ServiceHarness(
            StubHttpHandler.Always(() => StubResponses.Ok(TestFixtures.CatalogBytes())),
            new FileCatalogCache(temp.Path));

        var result = await restarted.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogFailureKind.Rollback, result.Failure);
        Assert.Equal(newerRevision, result.Snapshot!.Revision);
        Assert.Equal(newer, new FileCatalogCache(temp.Path).Read()!.Document);
    }

    [Theory]
    [MemberData(nameof(CorruptCaches))]
    public async Task DiscardsACorruptCacheAndLoadsAFreshCatalog(string corruption)
    {
        using var temp = new TemporaryDirectory();
        WriteCorruptCache(temp.Path, corruption);
        var document = TestFixtures.CatalogBytes();
        var handler = StubHttpHandler.Always(() => StubResponses.Ok(document, "\"fresh\""));
        var cache = new FileCatalogCache(temp.Path);
        using var harness = new ServiceHarness(handler, cache);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
        Assert.Null(Assert.Single(handler.Requests).IfNoneMatch);
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains("discarded", StringComparison.Ordinal));
        var cached = cache.Read()!;
        Assert.Equal(document, cached.Document);
        Assert.Equal(TestFixtures.Sha256(document), cached.Sha256);
        Assert.Equal("\"fresh\"", cached.ETag);
    }

    // Only a cache whose content is invalid is discarded; access denied is transient (variant V9).
    [Fact]
    public async Task DiscardsACacheThatIsInvalid()
    {
        var cache = new FaultyCache { ReadFailure = Failure("data") };
        using var harness = new ServiceHarness(StubHttpHandler.Always(() => StubResponses.Ok(TestFixtures.CatalogBytes())), cache);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
        Assert.Equal(1, cache.Deletes);
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains("could not be read", StringComparison.Ordinal));
    }

    // Security review 2026-12-07 (M2/L1, variant V9): a cache that cannot be read now (a sharing
    // violation, a locked file, or access denied, which Windows also reports for a file pending deletion)
    // is not damage. It is kept, this load fails without contacting the server, and the next load reads
    // it again.
    [Theory]
    [InlineData("io")]
    [InlineData("access")]
    public async Task ACacheThatCannotBeReadNowIsKeptAndReadAgainByTheNextLoad(string failure)
    {
        var document = TestFixtures.CatalogBytes();
        var entry = new CatalogCacheEntry(document, TestFixtures.Sha256(document), TestFixtures.Revision(document), "\"kept\"", Start);
        var cache = new FaultyCache { ReadFailure = Failure(failure), Entry = entry };
        var handler = StubHttpHandler.Always(() => StubResponses.NotModified("\"kept\""));
        using var harness = new ServiceHarness(handler, cache);

        var failed = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Failed, failed.Status);
        Assert.Equal(CatalogFailureKind.Storage, failed.Failure);
        Assert.Null(failed.Snapshot);
        Assert.Equal(0, cache.Deletes);
        Assert.Empty(handler.Requests);
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains("kept and read again", StringComparison.Ordinal));
        Assert.DoesNotContain(harness.Logger.Entries, entry => entry.Contains("locked", StringComparison.Ordinal)
            || entry.Contains("not accessible", StringComparison.Ordinal));

        cache.ReadFailure = null;
        var loaded = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, loaded.Status);
        Assert.Equal(TestFixtures.Revision(document), loaded.Snapshot!.Revision);
        Assert.Equal("\"kept\"", Assert.Single(handler.Requests).IfNoneMatch);
        Assert.Equal(0, cache.Deletes);
    }

    [Fact]
    public async Task StillLoadsWhenADiscardedCacheCannotBeDeleted()
    {
        var cache = new FaultyCache
        {
            ReadFailure = new InvalidDataException("corrupt"),
            DeleteFailure = new IOException("locked")
        };
        using var harness = new ServiceHarness(StubHttpHandler.Always(() => StubResponses.Ok(TestFixtures.CatalogBytes())), cache);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains("could not be deleted", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("io")]
    [InlineData("access")]
    public async Task ACatalogThatCannotBeCachedIsStillUsedAndRevalidated(string failure)
    {
        var cache = new FaultyCache { WriteFailure = Failure(failure) };
        var handler = StubHttpHandler.Sequence(
            () => StubResponses.Ok(TestFixtures.CatalogBytes(), "\"v1\""),
            () => StubResponses.NotModified(null));
        using var harness = new ServiceHarness(handler, cache);

        var loaded = await harness.Service.LoadAsync(refresh: false, Token);
        var refreshed = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, loaded.Status);
        Assert.Equal(CatalogLoadStatus.Loaded, refreshed.Status);
        Assert.Same(loaded.Snapshot, refreshed.Snapshot);
        Assert.Equal("\"v1\"", handler.Requests[1].IfNoneMatch);
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains("could not be cached", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DoesNotStoreOrSendAnOversizedETag()
    {
        var etag = "\"" + new string('a', FileCatalogCache.MaxETagLength) + "\"";
        var handler = StubHttpHandler.Always(() => StubResponses.Ok(TestFixtures.CatalogBytes(), etag));
        using var harness = new ServiceHarness(handler);

        await harness.Service.LoadAsync(refresh: false, Token);
        await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Null(harness.Cache.Read()!.ETag);
        Assert.Null(handler.Requests[1].IfNoneMatch);
    }

    [Fact]
    public async Task GivesUpWhenTheWholeLoadTakesTooLong()
    {
        using var harness = new ServiceHarness(
            StubHttpHandler.Hanging(),
            configure: options => options with { CatalogTotalTimeout = TimeSpan.FromMilliseconds(200) });

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadResult.Failed(CatalogFailureKind.Timeout, CatalogTrust.Unsigned), result);
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains("exceeded", StringComparison.Ordinal));
        harness.AssertLogsShowOnlyTheHost();
    }

    [Fact]
    public async Task ACancelledLoadIsNotRemembered()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHttpHandler(async (_, index, cancellationToken) =>
        {
            if (index == 0)
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return StubResponses.Ok(TestFixtures.CatalogBytes());
        });
        using var harness = new ServiceHarness(handler);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var load = harness.Service.LoadAsync(refresh: false, cancellation.Token);
        await entered.Task.WaitAsync(Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load);
        var result = await harness.Service.LoadAsync(refresh: false, Token);
        Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ConcurrentLoadsShareOneRequest()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var counting = new CountingHandler(StubHttpHandler.Always(() => StubResponses.Ok(TestFixtures.CatalogBytes())))
        {
            HoldFirst = release
        };
        using var harness = new ServiceHarness(counting);

        var first = harness.Service.LoadAsync(refresh: false, Token);
        var second = harness.Service.LoadAsync(refresh: false, Token);
        await counting.FirstEntered.WaitAsync(Token);
        release.SetResult();
        var results = await Task.WhenAll(first, second);

        Assert.Equal(CatalogLoadStatus.Loaded, results[0].Status);
        Assert.Same(results[0], results[1]);
        Assert.Equal(1, counting.Count);
    }

    [Fact]
    public async Task AWaitingCallerCanGiveUpWithoutCancellingTheLoad()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var counting = new CountingHandler(StubHttpHandler.Always(() => StubResponses.Ok(TestFixtures.CatalogBytes())))
        {
            HoldFirst = release
        };
        using var harness = new ServiceHarness(counting);
        using var impatient = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var first = harness.Service.LoadAsync(refresh: false, Token);
        var second = harness.Service.LoadAsync(refresh: false, impatient.Token);
        await counting.FirstEntered.WaitAsync(Token);
        await impatient.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        release.SetResult();
        Assert.Equal(CatalogLoadStatus.Loaded, (await first).Status);
        Assert.Equal(1, counting.Count);
    }

    [Fact]
    public async Task AFixtureSourceIsMarkedAsADevelopmentFixture()
    {
        var source = CatalogSourceConfiguration.DevelopmentFixture(TestFixtures.FixtureDirectory);
        using var harness = new ServiceHarness(new FixtureCatalogHandler(TestFixtures.FixtureDirectory), source: source);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
        Assert.Equal(CatalogTrust.DevelopmentFixture, result.Trust);
        Assert.Equal(new CatalogSourceInfo(CatalogSourceKind.DevelopmentFixture, "fixtures.invalid"), harness.Service.Source);
        Assert.Equal(TestFixtures.Catalog.Mods.Select(mod => mod.Id), result.Snapshot!.Mods.Select(mod => mod.Id));
    }

    [Fact]
    public async Task AMissingFixtureCatalogFailsAsADevelopmentFixture()
    {
        using var temp = new TemporaryDirectory();
        var source = CatalogSourceConfiguration.DevelopmentFixture(temp.Path);
        using var harness = new ServiceHarness(new FixtureCatalogHandler(temp.Path), source: source);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadResult.Failed(CatalogFailureKind.HttpStatus, CatalogTrust.DevelopmentFixture), result);
    }

    [Fact]
    public void RequiresEveryDependency()
    {
        using var http = new HttpClientHarness(StubHttpHandler.Always(() => StubResponses.Status(404)));
        var source = CatalogSourceConfiguration.Remote(SecretUri, CatalogSignaturePolicy.Optional, []);
        var cache = new InMemoryCatalogCache();
        var logger = new RecordingLogger<CatalogService>();
        var store = new InMemoryCatalogRevisionStore();

        Assert.Throws<ArgumentNullException>(() => new CatalogService(null!, http.Client, cache, logger, TimeProvider.System, store));
        Assert.Throws<ArgumentNullException>(() => new CatalogService(source, null!, cache, logger, TimeProvider.System, store));
        Assert.Throws<ArgumentNullException>(() => new CatalogService(source, http.Client, null!, logger, TimeProvider.System, store));
        Assert.Throws<ArgumentNullException>(() => new CatalogService(source, http.Client, cache, null!, TimeProvider.System, store));
        Assert.Throws<ArgumentNullException>(() => new CatalogService(source, http.Client, cache, logger, null!, store));
        Assert.Throws<ArgumentNullException>(() => new CatalogService(source, http.Client, cache, logger, TimeProvider.System, null!));
    }

    private static HttpTransferOptions ShortHeadersTimeout(HttpTransferOptions options) =>
        options with { ResponseHeadersTimeout = TimeSpan.FromMilliseconds(100) };

    private static HttpMessageHandler FailingHandler(string scenario) => scenario switch
    {
        "not-found" => StubHttpHandler.Always(() => StubResponses.Status(404)),
        "server-error" => StubHttpHandler.Always(() => StubResponses.Status(503)),
        "rate-limited" => StubHttpHandler.Always(() => StubResponses.Status(429)),
        "insecure-redirect" => StubHttpHandler.Always(() => StubResponses.Redirect(302, "http://catalog.example.test/catalog.json")),
        "too-large" => StubHttpHandler.Always(() =>
            StubResponses.Body(new ScriptedBodyStream([]), CatalogLimits.MaxDocumentBytes + 1L)),
        "network" => new StubHttpHandler((_, _) => throw new HttpRequestException("The network is unavailable.")),
        "headers-timeout" => StubHttpHandler.Hanging(),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null)
    };

    private static Exception Failure(string kind) => kind switch
    {
        "io" => new IOException("The cache is locked."),
        "access" => new UnauthorizedAccessException("The cache is not accessible."),
        "data" => new InvalidDataException("The cache is malformed."),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
    };

    private static void WriteCorruptCache(string directory, string corruption)
    {
        var document = TestFixtures.CatalogBytes();
        var sha256 = TestFixtures.Sha256(document);
        var other = "{}"u8.ToArray();
        (byte[] Document, string? State) files = corruption switch
        {
            "hash-mismatch" => (document, State(TestFixtures.Sha256(other))),
            "invalid-document" => (other, State(TestFixtures.Sha256(other))),
            "revision-mismatch" => (document, State(sha256, revision: (TestFixtures.Revision(document) + 1).ToString())),
            "incomplete" => (document, null),
            "malformed-state" => (document, "not json"),
            "oversized-state" => (document, State(sha256) + new string(' ', FileCatalogCache.MaxStateBytes)),
            "string-revision" => (document, State(sha256, revision: "\"1\"")),
            "lone-surrogate-etag" => (document, State(sha256, etag: "\"\\uD800\"")),
            _ => throw new ArgumentOutOfRangeException(nameof(corruption), corruption, null)
        };

        File.WriteAllBytes(Path.Combine(directory, "catalog.json"), files.Document);
        if (files.State is not null)
        {
            File.WriteAllText(Path.Combine(directory, "state.json"), files.State);
        }

        // The stale ETag shows whether the service trusted the cache: it would be sent back.
        static string State(string sha256, string revision = "1", string etag = "\"\\\"stale\\\"\"") =>
            $"{{\"version\":1,\"sha256\":\"{sha256}\",\"revision\":{revision},\"etag\":{etag},"
            + "\"retrievedAt\":\"2026-10-31T12:00:00.0000000+00:00\"}";
    }

    private sealed class ServiceHarness : IDisposable
    {
        public ServiceHarness(
            HttpMessageHandler handler,
            ICatalogCache? cache = null,
            CatalogSourceConfiguration? source = null,
            Func<HttpTransferOptions, HttpTransferOptions>? configure = null)
        {
            Http = new HttpClientHarness(handler, configure, Time);
            Cache = cache ?? new InMemoryCatalogCache();
            Service = new CatalogService(
                source ?? CatalogSourceConfiguration.Remote(SecretUri, CatalogSignaturePolicy.Optional, []),
                Http.Client,
                Cache,
                Logger,
                Time,
                new InMemoryCatalogRevisionStore());
        }

        public ManualTimeProvider Time { get; } = new(Start);

        public RecordingLogger<CatalogService> Logger { get; } = new();

        public HttpClientHarness Http { get; }

        public ICatalogCache Cache { get; }

        public CatalogService Service { get; }

        /// <summary>Fails if any log event shows more of the catalog URL than its host.</summary>
        public void AssertLogsShowOnlyTheHost()
        {
            Logger.AssertNoEntryContains("private-path", "hidden-query");
            Http.Logger.AssertNoEntryContains("private-path", "hidden-query");
        }

        public void Dispose()
        {
            Service.Dispose();
            Http.Dispose();
        }
    }

    private sealed class FaultyCache : ICatalogCache
    {
        public Exception? ReadFailure { get; set; }

        /// <summary>What a read returns once <see cref="ReadFailure"/> is cleared.</summary>
        public CatalogCacheEntry? Entry { get; init; }

        public Exception? WriteFailure { get; init; }

        public Exception? DeleteFailure { get; init; }

        public int Deletes { get; private set; }

        public CatalogCacheEntry? Read() => ReadFailure is null ? Entry : throw ReadFailure;

        public void Write(CatalogCacheEntry entry)
        {
            if (WriteFailure is not null)
            {
                throw WriteFailure;
            }
        }

        public void Delete()
        {
            Deletes++;
            if (DeleteFailure is not null)
            {
                throw DeleteFailure;
            }
        }
    }
}
