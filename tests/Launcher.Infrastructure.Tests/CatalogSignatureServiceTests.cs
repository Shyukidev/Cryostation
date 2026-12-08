using System.Security.Cryptography;
using Launcher.Catalog;
using Launcher.Core.Catalog;
using Launcher.Infrastructure.Catalog;

namespace Launcher.Infrastructure.Tests;

public sealed class CatalogSignatureServiceTests : IDisposable
{
    private const string KeyId = "cryo-test-1";

    // The path and query stand in for private URL parts that must never reach the logs.
    private static readonly Uri CatalogUri = new("https://catalog.example.test/private-path/catalog.json?token=hidden-query");
    private static readonly Uri SignatureUri = new("https://catalog.example.test/private-path/catalog.json.sig?token=hidden-query");
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ECDsa _impostor = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _first = TestFixtures.CatalogBytes();
    private readonly byte[] _second;

    public CatalogSignatureServiceTests() =>
        _second = TestFixtures.WithRevision(_first, TestFixtures.Revision(_first) + 1);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _key.Dispose();
        _impostor.Dispose();
    }

    [Fact]
    public void TheSignatureIsFetchedFromTheCatalogPathWithSigAppended()
    {
        Assert.Equal(SignatureUri, CatalogService.SignatureUriFor(CatalogUri));
        Assert.Equal(
            new Uri("https://h.example.test/a%20b/c.json.sig"),
            CatalogService.SignatureUriFor(new Uri("https://h.example.test/a%20b/c.json#fragment")));
    }

    [Fact]
    public async Task ASignedCatalogIsTrustedAndItsSignatureCached()
    {
        var signature = Sign(_first);
        var server = new Server { Catalog = () => StubResponses.Ok(_first, "\"v1\""), Signature = () => StubResponses.Ok(signature) };
        using var harness = new Harness(server, null, Trusted);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
        Assert.Equal(CatalogTrust.Signed, result.Trust);
        Assert.True(result.Trust.GrantsInstallAuthority());
        Assert.Equal([CatalogUri, SignatureUri], server.Handler.Requests.Select(request => request.Uri));
        Assert.Equal(signature, harness.Cache.Read()!.Signature);
        harness.AssertLogsShowOnlyTheHost();
    }

    [Fact]
    public void DevelopmentFixtureDoesNotGrantInstallationAuthority()
    {
        Assert.False(CatalogTrust.DevelopmentFixture.GrantsInstallAuthority());
    }

    // Only a server that answers "not there" makes a catalog unsigned.
    [Theory]
    [InlineData(404)]
    [InlineData(410)]
    public async Task AMissingSignatureLeavesTheCatalogUnsigned(int status)
    {
        var server = new Server { Catalog = () => StubResponses.Ok(_first), Signature = () => StubResponses.Status(status) };
        using var harness = new Harness(server, null, Trusted);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
        Assert.Equal(CatalogTrust.Unsigned, result.Trust);
        Assert.False(result.Trust.GrantsInstallAuthority());
        Assert.Null(harness.Cache.Read()!.Signature);
        harness.AssertLogsShowOnlyTheHost();
    }

    // Security review 2026-12-06 (M1): a signature that could not be read is not proof that there is none.
    [Theory]
    [InlineData("server-error", CatalogFailureKind.HttpStatus)]
    [InlineData("forbidden", CatalogFailureKind.HttpStatus)]
    [InlineData("rate-limited", CatalogFailureKind.RateLimited)]
    [InlineData("network", CatalogFailureKind.Network)]
    [InlineData("too-large", CatalogFailureKind.TooLarge)]
    public async Task ASignatureThatCannotBeFetchedFailsTheLoadInsteadOfLeavingItUnsigned(string scenario, CatalogFailureKind expected)
    {
        var server = new Server { Catalog = () => StubResponses.Ok(_first), Signature = () => SignatureFailure(scenario) };
        using var harness = new Harness(server, null, Trusted);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Failed, result.Status);
        Assert.Equal(expected, result.Failure);
        Assert.Null(result.Snapshot);
        Assert.Null(harness.Cache.Read());
        harness.AssertLogsShowOnlyTheHost();
    }

    [Fact]
    public async Task ASignatureThatCannotBeFetchedKeepsTheSignedPreviousCatalog()
    {
        var signature = Sign(_first);
        var server = new Server { Catalog = () => StubResponses.Ok(_first), Signature = () => StubResponses.Ok(signature) };
        using var harness = new Harness(server, null, Trusted);
        await harness.Service.LoadAsync(refresh: false, Token);
        server.Catalog = () => StubResponses.Ok(_second);
        server.Signature = () => StubResponses.Status(503);

        var result = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogFailureKind.HttpStatus, result.Failure);
        Assert.Equal(CatalogTrust.Signed, result.Trust);
        Assert.Equal(_first, harness.Cache.Read()!.Document);
        Assert.Equal(signature, harness.Cache.Read()!.Signature);
    }

    [Fact]
    public async Task ASignatureThatCannotBeFetchedForAnUnchangedCatalogIsAFailedRefresh()
    {
        var signature = Sign(_first);
        var server = new Server { Catalog = () => StubResponses.Ok(_first, "\"v1\""), Signature = () => StubResponses.Ok(signature) };
        using var harness = new Harness(server, null, Trusted);
        await harness.Service.LoadAsync(refresh: false, Token);
        server.Catalog = () => StubResponses.NotModified("\"v1\"");
        server.Signature = () => throw new HttpRequestException("The network is unavailable.");

        var result = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogFailureKind.Network, result.Failure);
        Assert.Equal(CatalogTrust.Signed, result.Trust);
        Assert.Equal(signature, harness.Cache.Read()!.Signature);
    }

    // Security review 2026-12-06 (M1): the built-in production catalog requires a signature. An unsigned
    // document with the highest possible revision is refused and never cached, so it cannot become a
    // rollback limit that rejects the genuine signed catalog afterwards.
    [Fact]
    public async Task ASignatureRequiringSourceRefusesAnUnsignedCatalogAndStillAcceptsTheSignedOneLater()
    {
        var unsigned = TestFixtures.WithRevision(_first, MaxRevision);
        var server = new Server { Catalog = () => StubResponses.Ok(unsigned, "\"u\""), Signature = () => StubResponses.Status(404) };
        using var harness = new Harness(server, null, Trusted, requireSignature: true);

        var refused = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Failed, refused.Status);
        Assert.Equal(CatalogFailureKind.SignatureRequired, refused.Failure);
        Assert.Null(refused.Snapshot);
        Assert.False(refused.Trust.GrantsInstallAuthority());
        Assert.Null(harness.Cache.Read());

        var signature = Sign(_first);
        server.Catalog = () => StubResponses.Ok(_first, "\"s\"");
        server.Signature = () => StubResponses.Ok(signature);

        var accepted = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, accepted.Status);
        Assert.Equal(CatalogTrust.Signed, accepted.Trust);
        Assert.Equal(2, TestFixtures.Revision(_first));
        Assert.Equal(TestFixtures.Revision(_first), accepted.Snapshot!.Revision);
        Assert.Equal(_first, harness.Cache.Read()!.Document);
        // No ETag of the refused document was kept and sent back.
        Assert.All(server.Handler.Requests, request => Assert.Null(request.IfNoneMatch));
        harness.AssertLogsShowOnlyTheHost();
    }

    [Fact]
    public async Task ASignatureRequiringSourceKeepsItsSignedCacheWhenAnUnsignedCatalogAppears()
    {
        var signature = Sign(_first);
        var cache = new InMemoryCatalogCache();
        cache.Write(new CatalogCacheEntry(_first, TestFixtures.Sha256(_first), TestFixtures.Revision(_first), null, Start, signature));
        var server = new Server
        {
            Catalog = () => StubResponses.Ok(TestFixtures.WithRevision(_first, MaxRevision)),
            Signature = () => StubResponses.Status(404)
        };
        using var harness = new Harness(server, cache, Trusted, requireSignature: true);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogFailureKind.SignatureRequired, result.Failure);
        Assert.Equal(CatalogTrust.Signed, result.Trust);
        Assert.Equal(_first, cache.Read()!.Document);
        Assert.Equal(signature, cache.Read()!.Signature);
    }

    [Fact]
    public async Task ASignatureRequiringSourceKeepsTheSignatureOfTheSameDocument()
    {
        var signature = Sign(_first);
        var server = new Server { Catalog = () => StubResponses.Ok(_first), Signature = () => StubResponses.Ok(signature) };
        using var harness = new Harness(server, null, Trusted, requireSignature: true);
        Assert.Equal(CatalogTrust.Signed, (await harness.Service.LoadAsync(refresh: false, Token)).Trust);
        server.Signature = () => StubResponses.Status(404);

        var result = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
        Assert.Equal(CatalogTrust.Signed, result.Trust);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASignatureRequiringSourceDiscardsAnUnsignedCache(bool serverAnswers)
    {
        var cache = new InMemoryCatalogCache();
        var unsigned = TestFixtures.WithRevision(_first, MaxRevision);
        cache.Write(new CatalogCacheEntry(unsigned, TestFixtures.Sha256(unsigned), MaxRevision, "\"u\"", Start, null));
        var signature = Sign(_first);
        var server = new Server
        {
            Catalog = () => serverAnswers ? StubResponses.Ok(_first) : StubResponses.Status(503),
            Signature = () => StubResponses.Ok(signature)
        };
        using var harness = new Harness(server, cache, Trusted, requireSignature: true);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Null(server.Handler.Requests[0].IfNoneMatch);
        if (serverAnswers)
        {
            Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
            Assert.Equal(CatalogTrust.Signed, result.Trust);
            Assert.Equal(_first, cache.Read()!.Document);
        }
        else
        {
            Assert.Equal(CatalogLoadStatus.Failed, result.Status);
            Assert.Null(result.Snapshot);
            Assert.Null(cache.Read());
        }
    }

    [Fact]
    public async Task ASignatureRequiringSourceWithoutTrustedKeysAcceptsNothing()
    {
        var server = new Server { Catalog = () => StubResponses.Ok(_first), Signature = () => StubResponses.Ok(Sign(_first)) };
        using var harness = new Harness(server, null, [], requireSignature: true);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Failed, result.Status);
        Assert.Equal(CatalogFailureKind.SignatureRequired, result.Failure);
        Assert.Null(harness.Cache.Read());
    }

    // Security review 2026-12-06 (M1, part 2): also for a source that may be unsigned, an unsigned
    // document never sets the revision limit for signed documents.
    [Fact]
    public async Task AnUnsignedCatalogNeverBlocksALaterSignedOne()
    {
        var unsigned = TestFixtures.WithRevision(_first, MaxRevision);
        var server = new Server { Catalog = () => StubResponses.Ok(unsigned), Signature = () => StubResponses.Status(404) };
        using var harness = new Harness(server, null, Trusted);
        var first = await harness.Service.LoadAsync(refresh: false, Token);
        Assert.Equal(CatalogTrust.Unsigned, first.Trust);
        Assert.Equal(MaxRevision, harness.Cache.Read()!.Revision);

        var signature = Sign(_first);
        server.Catalog = () => StubResponses.Ok(_first);
        server.Signature = () => StubResponses.Ok(signature);
        var signed = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, signed.Status);
        Assert.Equal(CatalogTrust.Signed, signed.Trust);
        Assert.Equal(_first, harness.Cache.Read()!.Document);

        // From now on the source is signed: the unsigned document is refused again.
        server.Catalog = () => StubResponses.Ok(unsigned);
        server.Signature = () => StubResponses.Status(404);
        var downgrade = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, downgrade.Status);
        Assert.Equal(CatalogFailureKind.SignatureRequired, downgrade.Failure);
        Assert.Equal(_first, harness.Cache.Read()!.Document);
    }

    [Fact]
    public async Task AnOlderSignedRevisionIsStillARollbackAfterASignedOne()
    {
        var server = new Server { Catalog = () => StubResponses.Ok(_second), Signature = () => StubResponses.Ok(Sign(_second)) };
        using var harness = new Harness(server, null, Trusted);
        Assert.Equal(CatalogTrust.Signed, (await harness.Service.LoadAsync(refresh: false, Token)).Trust);
        var older = Sign(_first);
        server.Catalog = () => StubResponses.Ok(_first);
        server.Signature = () => StubResponses.Ok(older);

        var result = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogFailureKind.Rollback, result.Failure);
        Assert.Equal(_second, harness.Cache.Read()!.Document);
    }

    [Theory]
    [InlineData("impostor")]
    [InlineData("expired")]
    [InlineData("other-catalog")]
    [InlineData("malformed")]
    public async Task AnInvalidSignatureRejectsTheCatalog(string variant)
    {
        var server = new Server { Catalog = () => StubResponses.Ok(_first), Signature = () => StubResponses.Ok(BadSignature(variant, _first)) };
        using var harness = new Harness(server, null, Trusted);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Failed, result.Status);
        Assert.Equal(CatalogFailureKind.SignatureInvalid, result.Failure);
        Assert.False(result.Trust.GrantsInstallAuthority());
        Assert.Null(harness.Cache.Read());
        harness.AssertLogsShowOnlyTheHost();
    }

    [Fact]
    public async Task AnInvalidSignatureOnANewerCatalogKeepsTheSignedPreviousOne()
    {
        var signature = Sign(_first);
        var server = new Server { Catalog = () => StubResponses.Ok(_first), Signature = () => StubResponses.Ok(signature) };
        using var harness = new Harness(server, null, Trusted);
        await harness.Service.LoadAsync(refresh: false, Token);
        server.Catalog = () => StubResponses.Ok(_second);
        server.Signature = () => StubResponses.Ok(BadSignature("impostor", _second));

        var result = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogFailureKind.SignatureInvalid, result.Failure);
        Assert.Equal(CatalogTrust.Signed, result.Trust);
        Assert.Equal(TestFixtures.Revision(_first), result.Snapshot!.Revision);
        Assert.Equal(_first, harness.Cache.Read()!.Document);
    }

    [Fact]
    public async Task ASignedSourceCannotBeDowngradedToAnUnsignedNewerCatalog()
    {
        var signature = Sign(_first);
        var server = new Server { Catalog = () => StubResponses.Ok(_first), Signature = () => StubResponses.Ok(signature) };
        using var harness = new Harness(server, null, Trusted);
        await harness.Service.LoadAsync(refresh: false, Token);
        server.Catalog = () => StubResponses.Ok(_second);
        server.Signature = () => StubResponses.Status(404);

        var result = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogFailureKind.SignatureRequired, result.Failure);
        Assert.Equal(CatalogTrust.Signed, result.Trust);
        Assert.Equal(_first, harness.Cache.Read()!.Document);
        harness.AssertLogsShowOnlyTheHost();
    }

    // Variant V11: "once signed, never unsigned" is kept per signing key in the durable revision record, not
    // in the per-URL cache, so another spelling of the source (or another address that trusts the same key)
    // cannot start over and accept an unsigned document. A source that trusts no key is unaffected.
    [Fact]
    public async Task AKeyThatSignedBeforeRefusesAnUnsignedDocumentFromAnyUrl()
    {
        var store = new InMemoryCatalogRevisionStore();
        var signedServer = new Server { Catalog = () => StubResponses.Ok(_first), Signature = () => StubResponses.Ok(Sign(_first)) };
        using (var signedSource = new Harness(signedServer, null, Trusted, store: store))
        {
            Assert.Equal(CatalogTrust.Signed, (await signedSource.Service.LoadAsync(refresh: false, Token)).Trust);
        }

        var unsignedServer = new Server { Catalog = () => StubResponses.Ok(_second), Signature = () => StubResponses.Status(404) };
        var otherSpelling = new Uri("https://catalog.example.test/private-path/catalog.json?token=hidden-query&copy=1");
        using var other = new Harness(unsignedServer, null, Trusted, store: store, catalogUri: otherSpelling);

        var refused = await other.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Failed, refused.Status);
        Assert.Equal(CatalogFailureKind.SignatureRequired, refused.Failure);
        Assert.Null(refused.Snapshot);
        Assert.Null(other.Cache.Read());
        Assert.Equal(TestFixtures.Revision(_first), store.Read(KeyId)!.Revision);

        // A source that trusts no key never checks signatures, so the record does not concern it.
        using var keyless = new Harness(unsignedServer, null, [], store: store, catalogUri: otherSpelling);
        var unsigned = await keyless.Service.LoadAsync(refresh: false, Token);
        Assert.Equal(CatalogLoadStatus.Loaded, unsigned.Status);
        Assert.Equal(CatalogTrust.Unsigned, unsigned.Trust);
    }

    [Fact]
    public async Task AnUnsignedDocumentIsRefusedWhileTheSigningRecordCannotBeRead()
    {
        var store = new FailingStore();
        var server = new Server { Catalog = () => StubResponses.Ok(_first), Signature = () => StubResponses.Status(404) };
        using var harness = new Harness(server, null, Trusted, store: store);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Failed, result.Status);
        Assert.Equal(CatalogFailureKind.Storage, result.Failure);
        Assert.Null(harness.Cache.Read());
    }

    [Fact]
    public async Task TheSameDocumentWithoutASignatureKeepsItsAcceptedSignature()
    {
        var signature = Sign(_first);
        var server = new Server { Catalog = () => StubResponses.Ok(_first), Signature = () => StubResponses.Ok(signature) };
        using var harness = new Harness(server, null, Trusted);
        await harness.Service.LoadAsync(refresh: false, Token);
        server.Signature = () => StubResponses.Status(404);

        var result = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
        Assert.Equal(CatalogTrust.Signed, result.Trust);
        Assert.Equal(signature, harness.Cache.Read()!.Signature);
    }

    [Fact]
    public async Task AnUnchangedCatalogCanBeReSignedAndOtherwiseExpires()
    {
        var shortLived = Sign(_first, Start.AddDays(1));
        var server = new Server { Catalog = () => StubResponses.Ok(_first, "\"v1\""), Signature = () => StubResponses.Ok(shortLived) };
        using var harness = new Harness(server, null, Trusted);
        Assert.Equal(CatalogTrust.Signed, (await harness.Service.LoadAsync(refresh: false, Token)).Trust);
        harness.Time.Now = Start.AddDays(2);
        server.Catalog = () => StubResponses.NotModified("\"v1\"");
        server.Signature = () => StubResponses.Status(404);

        var expired = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, expired.Status);
        Assert.Equal(CatalogTrust.Unsigned, expired.Trust);

        var renewed = Sign(_first, Start.AddDays(60), Start.AddDays(2));
        server.Signature = () => StubResponses.Ok(renewed);
        var resigned = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, resigned.Status);
        Assert.Equal(CatalogTrust.Signed, resigned.Trust);
        Assert.Equal(renewed, harness.Cache.Read()!.Signature);
    }

    [Fact]
    public async Task AnInvalidSignatureForAnUnchangedCatalogIsRejected()
    {
        var signature = Sign(_first);
        var server = new Server { Catalog = () => StubResponses.Ok(_first, "\"v1\""), Signature = () => StubResponses.Ok(signature) };
        using var harness = new Harness(server, null, Trusted);
        await harness.Service.LoadAsync(refresh: false, Token);
        server.Catalog = () => StubResponses.NotModified("\"v1\"");
        server.Signature = () => StubResponses.Ok(BadSignature("impostor", _first));

        var result = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogFailureKind.SignatureInvalid, result.Failure);
        Assert.Equal(CatalogTrust.Signed, result.Trust);
        Assert.Equal(signature, harness.Cache.Read()!.Signature);
    }

    [Fact]
    public async Task AStoredSignatureIsRecheckedWhenTheCacheIsLoaded()
    {
        var cache = new InMemoryCatalogCache();
        cache.Write(new CatalogCacheEntry(
            _first, TestFixtures.Sha256(_first), TestFixtures.Revision(_first), null, Start, BadSignature("impostor", _first)));
        var server = new Server { Catalog = () => StubResponses.Status(503), Signature = () => StubResponses.Status(503) };
        using var harness = new Harness(server, cache, Trusted);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogTrust.Unsigned, result.Trust);
    }

    [Fact]
    public async Task WithoutTrustedKeysNoSignatureIsRequestedAndCatalogsStayUnsigned()
    {
        var signature = Sign(_first);
        var server = new Server { Catalog = () => StubResponses.Ok(_first), Signature = () => StubResponses.Ok(signature) };
        using var harness = new Harness(server, null, []);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogTrust.Unsigned, result.Trust);
        Assert.Equal(CatalogUri, Assert.Single(server.Handler.Requests).Uri);
        Assert.Null(harness.Cache.Read()!.Signature);
    }

    // Security review q60 (Medium 1): a cached signature that no longer verifies with a currently trusted
    // key (its key was removed, or it is malformed, wrong, or for another document) is no signed rollback
    // limit. Otherwise every genuine lower-revision signed catalog would be refused as Rollback forever.
    [Theory]
    [InlineData("impostor", true)]
    [InlineData("impostor", false)]
    [InlineData("removed-key", true)]
    [InlineData("removed-key", false)]
    [InlineData("other-catalog", true)]
    [InlineData("other-catalog", false)]
    [InlineData("malformed", true)]
    [InlineData("malformed", false)]
    public async Task ACachedSignatureThatNoLongerVerifiesIsNoRollbackLimit(string variant, bool requireSignature)
    {
        var stale = TestFixtures.WithRevision(_first, MaxRevision);
        var cache = new InMemoryCatalogCache();
        cache.Write(new CatalogCacheEntry(
            stale, TestFixtures.Sha256(stale), MaxRevision, "\"old\"", Start, UntrustedSignature(variant, stale)));
        var signature = Sign(_first);
        var server = new Server { Catalog = () => StubResponses.Ok(_first, "\"new\""), Signature = () => StubResponses.Ok(signature) };
        using var harness = new Harness(server, cache, Trusted, requireSignature);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
        Assert.Equal(CatalogFailureKind.None, result.Failure);
        Assert.Equal(CatalogTrust.Signed, result.Trust);
        Assert.Equal(2, TestFixtures.Revision(_first));
        Assert.Equal(TestFixtures.Revision(_first), result.Snapshot!.Revision);
        Assert.Equal(_first, cache.Read()!.Document);
        Assert.Equal(signature, cache.Read()!.Signature);
        Assert.Equal("\"new\"", cache.Read()!.ETag);
        // A source that requires a signature discarded the copy (no ETag sent); another source kept it as unsigned.
        Assert.Equal(requireSignature ? null : "\"old\"", server.Handler.Requests[0].IfNoneMatch);
        harness.AssertLogsShowOnlyTheHost();
    }

    [Theory]
    [InlineData("impostor")]
    [InlineData("removed-key")]
    public async Task ACachedCopyWithAnUntrustedSignatureIsShownOnlyAsUnsignedOrNotAtAll(string variant)
    {
        foreach (var requireSignature in new[] { false, true })
        {
            var cache = new InMemoryCatalogCache();
            cache.Write(new CatalogCacheEntry(
                _first, TestFixtures.Sha256(_first), TestFixtures.Revision(_first), "\"old\"", Start, UntrustedSignature(variant, _first)));
            var server = new Server { Catalog = () => StubResponses.Status(503), Signature = () => StubResponses.Status(503) };
            using var harness = new Harness(server, cache, Trusted, requireSignature);

            var result = await harness.Service.LoadAsync(refresh: false, Token);

            Assert.False(result.Trust.GrantsInstallAuthority());
            if (requireSignature)
            {
                Assert.Equal(CatalogLoadStatus.Failed, result.Status);
                Assert.Null(result.Snapshot);
                Assert.Null(cache.Read());
            }
            else
            {
                Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
                Assert.Equal(CatalogTrust.Unsigned, result.Trust);
                Assert.Equal(_first, cache.Read()!.Document);
            }
        }
    }

    // A genuine signature that has only expired still marks a signed revision: an older signed catalog is a
    // rollback, although the expired copy itself grants no authority. (A not-yet-valid one no longer does;
    // see ACachedNotYetValidSignatureIsNoRollbackLimit.)
    [Theory]
    [InlineData("expired", true)]
    [InlineData("expired", false)]
    public async Task ACachedGenuineSignatureOutsideItsValidityPeriodIsStillARollbackLimit(string variant, bool requireSignature)
    {
        var five = TestFixtures.WithRevision(_first, 5);
        var three = TestFixtures.WithRevision(_first, 3);
        var stored = variant == "expired"
            ? Sign(five, expires: Start.AddDays(-1), issued: Start.AddDays(-30))
            : Sign(five, expires: Start.AddDays(60), issued: Start.AddDays(30));
        Assert.Equal(
            variant == "expired" ? CatalogSignatureStatus.Expired : CatalogSignatureStatus.NotYetValid,
            CatalogSignatures.Verify(five, 5, stored, Trusted, Start).Status);
        var cache = new InMemoryCatalogCache();
        cache.Write(new CatalogCacheEntry(five, TestFixtures.Sha256(five), 5, null, Start, stored));
        var server = new Server { Catalog = () => StubResponses.Ok(three), Signature = () => StubResponses.Ok(Sign(three)) };
        using var harness = new Harness(server, cache, Trusted, requireSignature);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogFailureKind.Rollback, result.Failure);
        Assert.Equal(5, result.Snapshot!.Revision);
        Assert.Equal(CatalogTrust.Unsigned, result.Trust);
        Assert.False(result.Trust.GrantsInstallAuthority());
        Assert.Equal(five, cache.Read()!.Document);
        Assert.Equal(stored, cache.Read()!.Signature);
    }

    // Security review 2026-12-07 follow-up (finding 2): a genuine signature that is not yet valid proves
    // nothing now, so the cached copy counts as unsigned: a signature-required source discards it, another
    // source keeps it as unsigned, and in both cases it does not limit a later validly signed catalog.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACachedNotYetValidSignatureIsNoRollbackLimit(bool requireSignature)
    {
        var five = TestFixtures.WithRevision(_first, 5);
        var three = TestFixtures.WithRevision(_first, 3);
        var stored = Sign(five, expires: Start.AddDays(60), issued: Start.AddDays(30));
        Assert.Equal(CatalogSignatureStatus.NotYetValid, CatalogSignatures.Verify(five, 5, stored, Trusted, Start).Status);
        var cache = new InMemoryCatalogCache();
        cache.Write(new CatalogCacheEntry(five, TestFixtures.Sha256(five), 5, null, Start, stored));
        var server = new Server { Catalog = () => StubResponses.Ok(three), Signature = () => StubResponses.Ok(Sign(three)) };
        using var harness = new Harness(server, cache, Trusted, requireSignature);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
        Assert.Equal(3, result.Snapshot!.Revision);
        Assert.Equal(CatalogTrust.Signed, result.Trust);
        Assert.Equal(three, cache.Read()!.Document);
    }

    // Security review q60 (Low 2): trust is re-evaluated whenever the loaded result is handed out, so a
    // launcher left open past the signature's expiry loses installation authority without a refresh.
    [Fact]
    public async Task AnExpiredSignatureLosesAuthorityWithoutARefresh()
    {
        var shortLived = Sign(_first, Start.AddDays(1));
        var server = new Server { Catalog = () => StubResponses.Ok(_first, "\"v1\""), Signature = () => StubResponses.Ok(shortLived) };
        using var harness = new Harness(server, null, Trusted);
        var loaded = await harness.Service.LoadAsync(refresh: false, Token);
        Assert.Equal(CatalogTrust.Signed, loaded.Trust);
        Assert.Equal(CatalogTrust.Signed, harness.Service.LoadedResult!.Trust);
        Assert.Equal(CatalogTrust.Signed, (await harness.Service.LoadAsync(refresh: false, Token)).Trust);

        harness.Time.Now = Start.AddDays(2);
        var cached = await harness.Service.LoadAsync(refresh: false, Token);
        var current = harness.Service.LoadedResult;

        Assert.Equal(CatalogLoadStatus.Loaded, cached.Status);
        Assert.Equal(CatalogTrust.Unsigned, cached.Trust);
        Assert.False(cached.Trust.GrantsInstallAuthority());
        Assert.Same(loaded.Snapshot, cached.Snapshot);
        Assert.NotNull(current);
        Assert.Equal(CatalogLoadStatus.Loaded, current.Status);
        Assert.Equal(CatalogTrust.Unsigned, current.Trust);
        Assert.False(current.Trust.GrantsInstallAuthority());
        // Nothing was requested again.
        Assert.Equal([CatalogUri, SignatureUri], server.Handler.Requests.Select(request => request.Uri));
    }

    // Security re-review q62 (L3): the signature is verified once when the document is accepted; reading
    // the loaded result, as the UI does for every mod, compares only its validity period with the clock.
    [Fact]
    public async Task ReadingTheLoadedResultDoesNotVerifyTheSignatureAgain()
    {
        var shortLived = Sign(_first, Start.AddDays(1));
        var server = new Server { Catalog = () => StubResponses.Ok(_first), Signature = () => StubResponses.Ok(shortLived) };
        using var harness = new Harness(server, null, Trusted);
        var loaded = await harness.Service.LoadAsync(refresh: false, Token);
        Assert.Equal(CatalogTrust.Signed, loaded.Trust);
        Assert.Equal(1, harness.Service.SignatureVerifications);

        for (var read = 0; read < 100; read++)
        {
            Assert.Equal(CatalogTrust.Signed, harness.Service.LoadedResult!.Trust);
        }

        Assert.Equal(CatalogTrust.Signed, (await harness.Service.LoadAsync(refresh: false, Token)).Trust);
        harness.Time.Now = Start.AddDays(2);
        for (var read = 0; read < 100; read++)
        {
            Assert.Equal(CatalogTrust.Unsigned, harness.Service.LoadedResult!.Trust);
        }

        Assert.Equal(CatalogTrust.Unsigned, (await harness.Service.LoadAsync(refresh: false, Token)).Trust);
        Assert.Equal(1, harness.Service.SignatureVerifications);
    }

    [Fact]
    public async Task ACachedSignatureIsVerifiedOnceAndItsPeriodStillDecidesTrust()
    {
        var stored = Sign(_first, expires: Start.AddDays(1));
        var cache = new InMemoryCatalogCache();
        cache.Write(new CatalogCacheEntry(_first, TestFixtures.Sha256(_first), TestFixtures.Revision(_first), null, Start, stored));
        var server = new Server { Catalog = () => StubResponses.Status(503), Signature = () => StubResponses.Status(503) };
        using var harness = new Harness(server, cache, Trusted);

        var fallback = await harness.Service.LoadAsync(refresh: false, Token);
        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, fallback.Status);
        Assert.Equal(CatalogTrust.Signed, fallback.Trust);
        Assert.Equal(CatalogTrust.Signed, harness.Service.LoadedResult!.Trust);

        // Not valid before its issue time minus the allowed clock skew, expired from its end on.
        harness.Time.Now = Start - CatalogSignatures.AllowedClockSkew - TimeSpan.FromSeconds(1);
        Assert.Equal(CatalogTrust.Unsigned, harness.Service.LoadedResult!.Trust);
        harness.Time.Now = Start.AddDays(1).AddSeconds(-1);
        Assert.Equal(CatalogTrust.Signed, harness.Service.LoadedResult!.Trust);
        harness.Time.Now = Start.AddDays(1);
        Assert.Equal(CatalogTrust.Unsigned, harness.Service.LoadedResult!.Trust);
        Assert.Equal(1, harness.Service.SignatureVerifications);
    }

    [Fact]
    public async Task AnExpiredSignatureOfAKeptCatalogLosesAuthorityWithoutARefresh()
    {
        var shortLived = Sign(_first, Start.AddDays(1));
        var server = new Server { Catalog = () => StubResponses.Ok(_first), Signature = () => StubResponses.Ok(shortLived) };
        using var harness = new Harness(server, null, Trusted);
        await harness.Service.LoadAsync(refresh: false, Token);
        server.Catalog = () => StubResponses.Status(503);
        var failed = await harness.Service.LoadAsync(refresh: true, Token);
        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, failed.Status);
        Assert.Equal(CatalogTrust.Signed, failed.Trust);

        harness.Time.Now = Start.AddDays(2);

        Assert.Equal(CatalogTrust.Unsigned, (await harness.Service.LoadAsync(refresh: false, Token)).Trust);
        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, harness.Service.LoadedResult!.Status);
        Assert.Equal(CatalogTrust.Unsigned, harness.Service.LoadedResult!.Trust);
    }

    // Security review q60 (Low 3): for an unchanged catalog (304), a signature the server reports as absent,
    // also after an HTTPS redirect, keeps the accepted signature of that same document; it never downgrades
    // a source that requires a signature to unsigned.
    [Fact]
    public async Task ASignatureRequiringSourceKeepsItsSignatureWhenAnUnchangedCatalogsSignatureRedirectsToNotFound()
    {
        var signature = Sign(_first);
        var server = new Server { Catalog = () => StubResponses.Ok(_first, "\"v1\""), Signature = () => StubResponses.Ok(signature) };
        using var harness = new Harness(server, null, Trusted, requireSignature: true);
        Assert.Equal(CatalogTrust.Signed, (await harness.Service.LoadAsync(refresh: false, Token)).Trust);
        var signatureRequests = 0;
        server.Catalog = () => StubResponses.NotModified("\"v1\"");
        server.Signature = () => ++signatureRequests == 1
            ? StubResponses.Redirect(302, "https://catalog.example.test/moved/catalog.json.sig")
            : StubResponses.Status(404);

        var result = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(2, signatureRequests);
        Assert.Equal(new Uri("https://catalog.example.test/moved/catalog.json.sig"), server.Handler.Requests[^1].Uri);
        Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
        Assert.Equal(CatalogTrust.Signed, result.Trust);
        Assert.Equal(_first, harness.Cache.Read()!.Document);
        Assert.Equal(signature, harness.Cache.Read()!.Signature);
        harness.AssertLogsShowOnlyTheHost();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASignatureServerErrorForAnUnchangedCatalogKeepsTheSignedCatalog(bool requireSignature)
    {
        var signature = Sign(_first);
        var server = new Server { Catalog = () => StubResponses.Ok(_first, "\"v1\""), Signature = () => StubResponses.Ok(signature) };
        using var harness = new Harness(server, null, Trusted, requireSignature);
        await harness.Service.LoadAsync(refresh: false, Token);
        server.Catalog = () => StubResponses.NotModified("\"v1\"");
        server.Signature = () => StubResponses.Status(500);

        var result = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogFailureKind.HttpStatus, result.Failure);
        Assert.Equal(CatalogTrust.Signed, result.Trust);
        Assert.Equal(_first, harness.Cache.Read()!.Document);
        Assert.Equal(signature, harness.Cache.Read()!.Signature);
    }

    [Fact]
    public async Task ASignatureRedirectToHttpForAnUnchangedCatalogIsAFailedRefresh()
    {
        var signature = Sign(_first);
        var server = new Server { Catalog = () => StubResponses.Ok(_first, "\"v1\""), Signature = () => StubResponses.Ok(signature) };
        using var harness = new Harness(server, null, Trusted, requireSignature: true);
        await harness.Service.LoadAsync(refresh: false, Token);
        server.Catalog = () => StubResponses.NotModified("\"v1\"");
        server.Signature = () => StubResponses.Redirect(302, "http://catalog.example.test/moved/catalog.json.sig");

        var result = await harness.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogFailureKind.RedirectRejected, result.Failure);
        Assert.Equal(CatalogTrust.Signed, result.Trust);
        Assert.Equal(signature, harness.Cache.Read()!.Signature);
    }

    private const long MaxRevision = 9007199254740991;

    private CatalogSigningKey[] Trusted => [new CatalogSigningKey(KeyId, _key.ExportSubjectPublicKeyInfo())];

    private static HttpResponseMessage SignatureFailure(string scenario) => scenario switch
    {
        "server-error" => StubResponses.Status(500),
        "forbidden" => StubResponses.Status(403),
        "rate-limited" => StubResponses.Status(429),
        "network" => throw new HttpRequestException("The network is unavailable."),
        "too-large" => StubResponses.Body(new ScriptedBodyStream([]), CatalogSignatures.MaxDocumentBytes + 1L),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null)
    };

    private byte[] Sign(byte[] catalog, DateTimeOffset? expires = null, DateTimeOffset? issued = null) =>
        CatalogSignatures.Sign(catalog, KeyId, _key, issued ?? Start, expires ?? Start.AddDays(90));

    private byte[] BadSignature(string variant, byte[] catalog) => variant switch
    {
        "impostor" => SignWithoutRevisionCap(catalog, KeyId, _impostor),
        "expired" => CatalogSignatures.Sign(catalog, KeyId, _key, Start.AddDays(-30), Start.AddDays(-1)),
        "other-catalog" => Sign(TestFixtures.WithRevision(catalog, 9)),
        "malformed" => "{}"u8.ToArray(),
        _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, null)
    };

    /// <summary>A signature that does not verify with the trusted keys; "removed-key" is genuine but by a key no longer trusted.</summary>
    private byte[] UntrustedSignature(string variant, byte[] catalog) => variant switch
    {
        "removed-key" => SignWithoutRevisionCap(catalog, "cryo-removed-1", _key),
        _ => BadSignature(variant, catalog)
    };

    /// <summary>
    /// A genuine ECDSA signature over any revision, also one above the issue time that
    /// <see cref="CatalogSignatures.Sign"/> refuses (security review 2026-12-07, M1): these tests need
    /// stale documents with the highest possible revision, signed by a key the launcher does not trust.
    /// </summary>
    private static byte[] SignWithoutRevisionCap(byte[] catalog, string keyId, ECDsa key)
    {
        var sha256 = TestFixtures.Sha256(catalog);
        var revision = TestFixtures.Revision(catalog);
        var message = CatalogSignatures.CreateMessage(keyId, sha256, revision, Start, Start.AddDays(90));
        var signature = key.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return CatalogSignatures.Serialize(new CatalogSignatureDocument(keyId, sha256, revision, Start, Start.AddDays(90), signature));
    }

    /// <summary>A revision store whose records cannot be read.</summary>
    private sealed class FailingStore : ICatalogRevisionStore
    {
        public Task<IDisposable> AcquireLockAsync(CancellationToken cancellationToken) =>
            new InMemoryCatalogRevisionStore().AcquireLockAsync(cancellationToken);

        public CatalogRevisionRecord? Read(string keyId) => throw new IOException("The record cannot be read now.");

        public bool Exists(string keyId) => throw new IOException("The record cannot be examined now.");

        public void Write(CatalogRevisionRecord record) => throw new IOException("The record cannot be written now.");
    }

    /// <summary>Answers catalog and signature requests separately; responses can change between loads.</summary>
    private sealed class Server
    {
        public Server() =>
            Handler = new StubHttpHandler((request, _) =>
                request.RequestUri!.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal) ? Signature!.Invoke() : Catalog!.Invoke());

        public required Func<HttpResponseMessage> Catalog { get; set; }

        public required Func<HttpResponseMessage> Signature { get; set; }

        public StubHttpHandler Handler { get; }
    }

    private sealed class Harness : IDisposable
    {
        public Harness(
            Server server,
            ICatalogCache? cache,
            IReadOnlyList<CatalogSigningKey> trustedKeys,
            bool requireSignature = false,
            ICatalogRevisionStore? store = null,
            Uri? catalogUri = null)
        {
            Http = new HttpClientHarness(server.Handler, timeProvider: Time);
            Cache = cache ?? new InMemoryCatalogCache();
            Store = store ?? new InMemoryCatalogRevisionStore();
            Service = new CatalogService(
                CatalogSourceConfiguration.Remote(
                    catalogUri ?? CatalogUri,
                    requireSignature ? CatalogSignaturePolicy.Required : CatalogSignaturePolicy.Optional,
                    trustedKeys),
                Http.Client,
                Cache,
                Logger,
                Time,
                Store);
        }

        public ICatalogRevisionStore Store { get; }

        public ManualTimeProvider Time { get; } = new(Start);

        public RecordingLogger<CatalogService> Logger { get; } = new();

        public HttpClientHarness Http { get; }

        public ICatalogCache Cache { get; }

        public CatalogService Service { get; }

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
}
