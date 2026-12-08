using System.Security.Cryptography;
using Launcher.Catalog;
using Launcher.Core.Catalog;
using Launcher.Infrastructure.Catalog;
using Launcher.Infrastructure.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Launcher.Infrastructure.Tests;

/// <summary>
/// Security review 2026-12-07, M2 and L1: the highest accepted signed revision is a durable record per
/// signing key, shared by every catalog source of a data folder, written before the document cache,
/// only ever raised and never lost because the cache is damaged; record and cache are updated under an
/// inter-process lock; and only the signature-required production source trusts signing keys.
/// </summary>
public sealed class CatalogRevisionRecordTests : IDisposable
{
    private const string KeyId = "cryo-test-1";

    private static readonly Uri SourceA = new("https://catalog.example.test/private-path/catalog.json");
    private static readonly Uri SourceB = new("https://mirror.example.test/private-path/catalog.json");
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly TemporaryDirectory _temp = new();
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _revision2;
    private readonly byte[] _revision3;

    public CatalogRevisionRecordTests()
    {
        var fixture = TestFixtures.CatalogBytes();
        _revision2 = TestFixtures.WithRevision(fixture, 2);
        _revision3 = TestFixtures.WithRevision(fixture, 3);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string CacheRoot => Path.Combine(_temp.Path, "catalog");

    private CatalogSigningKey[] Trusted => [new CatalogSigningKey(KeyId, _key.ExportSubjectPublicKeyInfo())];

    public void Dispose()
    {
        _key.Dispose();
        _temp.Dispose();
    }

    [Fact]
    public async Task AnOlderSignedCatalogFromAnotherSourceIsARollback()
    {
        using (var a = Service(SourceA, _revision3))
        {
            Assert.Equal(CatalogTrust.Signed, (await a.Service.LoadAsync(refresh: false, Token)).Trust);
        }

        using var b = Service(SourceB, _revision2);
        var result = await b.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Failed, result.Status);
        Assert.Equal(CatalogFailureKind.Rollback, result.Failure);
        Assert.Null(result.Snapshot);
        Assert.Null(b.Cache.Read());
        Assert.Equal(new CatalogRevisionRecord(KeyId, 3, TestFixtures.Sha256(_revision3)), Store().Read(KeyId));
        b.AssertLogsShowOnlyHosts();
    }

    [Fact]
    public async Task TheSameRevisionWithOtherContentFromAnotherSourceIsARollback()
    {
        using (var a = Service(SourceA, _revision3))
        {
            await a.Service.LoadAsync(refresh: false, Token);
        }

        var changed = TestFixtures.WithLaterPublishedAt(_revision3);
        using var b = Service(SourceB, changed);
        var result = await b.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogFailureKind.Rollback, result.Failure);
        Assert.Null(b.Cache.Read());
    }

    [Fact]
    public async Task TheSameDocumentFromAnotherSourceIsAccepted()
    {
        using (var a = Service(SourceA, _revision3))
        {
            await a.Service.LoadAsync(refresh: false, Token);
        }

        using var b = Service(SourceB, _revision3);
        var result = await b.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
        Assert.Equal(CatalogTrust.Signed, result.Trust);
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("hash-mismatch")]
    [InlineData("malformed-state")]
    public async Task ADamagedOrDeletedCacheDoesNotResetTheRollbackLimit(string damage)
    {
        using (var first = Service(SourceA, _revision3))
        {
            await first.Service.LoadAsync(refresh: false, Token);
        }

        var cacheDirectory = FileCatalogCache.DirectoryFor(CacheRoot, SourceA);
        switch (damage)
        {
            case "deleted":
                Directory.Delete(cacheDirectory, recursive: true);
                break;
            case "hash-mismatch":
            {
                // The older document under the newer document's state.
                var path = Path.Combine(cacheDirectory, FileCatalogCache.EntryFileName);
                var entry = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
                entry["document"] = Convert.ToBase64String(_revision2);
                File.WriteAllText(path, entry.ToJsonString());
                break;
            }

            default:
                File.WriteAllText(Path.Combine(cacheDirectory, FileCatalogCache.EntryFileName), "not json");
                break;
        }

        using var restarted = Service(SourceA, _revision2);
        var result = await restarted.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Failed, result.Status);
        Assert.Equal(CatalogFailureKind.Rollback, result.Failure);
        Assert.Equal(3, Store().Read(KeyId)!.Revision);
        Assert.True(File.Exists(Path.Combine(CacheRoot, FileCatalogRevisionStore.RecordDirectoryName, KeyId + ".json")));
    }

    // Migration: a user who already has the live revision 3 cached by a build without records keeps
    // loading it, and the record is seeded from that cache.
    [Fact]
    public async Task AnExistingSignedCacheSeedsTheRecordAndKeepsLoading()
    {
        var cache = new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, SourceA));
        cache.Write(new CatalogCacheEntry(_revision3, TestFixtures.Sha256(_revision3), 3, "\"v3\"", Start, Sign(_revision3)));
        Assert.Null(Store().Read(KeyId));

        using (var offline = Service(SourceA, catalog: null))
        {
            var result = await offline.Service.LoadAsync(refresh: false, Token);

            Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
            Assert.Equal(3, result.Snapshot!.Revision);
            Assert.Equal(CatalogTrust.Signed, result.Trust);
            Assert.Equal(new CatalogRevisionRecord(KeyId, 3, TestFixtures.Sha256(_revision3)), Store().Read(KeyId));
        }

        using var older = Service(SourceA, _revision2);
        var rejected = await older.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, rejected.Status);
        Assert.Equal(CatalogFailureKind.Rollback, rejected.Failure);
        Assert.Equal(3, rejected.Snapshot!.Revision);
        Assert.Equal(_revision3, older.Cache.Read()!.Document);
    }

    [Fact]
    public async Task ACachedCopySupersededByTheRecordIsNotUsedAndNotDeleted()
    {
        var cache = new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, SourceA));
        cache.Write(new CatalogCacheEntry(_revision2, TestFixtures.Sha256(_revision2), 2, "\"v2\"", Start, Sign(_revision2)));
        Store().Write(new CatalogRevisionRecord(KeyId, 3, TestFixtures.Sha256(_revision3)));

        using var harness = Service(SourceA, catalog: null);
        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Failed, result.Status);
        Assert.Null(result.Snapshot);
        Assert.Null(harness.Handler.Requests[0].IfNoneMatch);
        Assert.Equal(_revision2, cache.Read()!.Document);
        Assert.Equal(3, Store().Read(KeyId)!.Revision);
    }

    [Fact]
    public async Task TheRecordIsWrittenBeforeTheCache()
    {
        var order = new List<string>();
        var store = new OrderedStore(new InMemoryCatalogRevisionStore(), order);
        var cache = new OrderedCache(new InMemoryCatalogCache(), order);
        using var harness = Service(SourceA, _revision3, cache, store);

        await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(["record", "cache"], order);
    }

    [Fact]
    public async Task ARecordThatCannotBeWrittenAcceptsNothingAndCachesNothing()
    {
        var store = new FaultyStore { WriteFailure = new IOException("The disk is full.") };
        var cache = new InMemoryCatalogCache();
        using var harness = Service(SourceA, _revision3, cache, store);

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Failed, result.Status);
        Assert.Equal(CatalogFailureKind.Storage, result.Failure);
        Assert.Null(cache.Read());
        Assert.DoesNotContain(harness.Logger.Entries, entry => entry.Contains("disk is full", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADamagedRecordRefusesSignedCatalogsInsteadOfBeingReplaced()
    {
        var path = Path.Combine(CacheRoot, FileCatalogRevisionStore.RecordDirectoryName, KeyId + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{\"version\":1,\"keyId\":\"cryo-test-1\",\"revision\":\"3\"}");

        using var harness = Service(SourceA, _revision3);
        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Failed, result.Status);
        Assert.Equal(CatalogFailureKind.Storage, result.Failure);
        Assert.Null(harness.Cache.Read());
        Assert.Equal("{\"version\":1,\"keyId\":\"cryo-test-1\",\"revision\":\"3\"}", File.ReadAllText(path));
        Assert.Contains(harness.Logger.Entries, entry => entry.Contains("damaged", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALockHeldByAnotherProcessFailsTheLoadWithoutChangingAnything()
    {
        Directory.CreateDirectory(CacheRoot);
        using var held = new FileStream(
            Path.Combine(CacheRoot, FileCatalogRevisionStore.LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var harness = Service(SourceA, _revision3, store: new FileCatalogRevisionStore(CacheRoot, TimeSpan.FromMilliseconds(200)));

        var result = await harness.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Failed, result.Status);
        Assert.Equal(CatalogFailureKind.Storage, result.Failure);
        Assert.Empty(harness.Handler.Requests);
        Assert.Null(Store().Read(KeyId));
    }

    [Fact]
    public async Task TheLockIsExclusiveAcrossStoresAndReleasedOnDispose()
    {
        var first = new FileCatalogRevisionStore(CacheRoot, TimeSpan.FromMilliseconds(150));
        var second = new FileCatalogRevisionStore(CacheRoot, TimeSpan.FromMilliseconds(150));

        using (await first.AcquireLockAsync(Token))
        {
            await Assert.ThrowsAsync<IOException>(() => second.AcquireLockAsync(Token));
        }

        using (await second.AcquireLockAsync(Token))
        {
        }
    }

    [Fact]
    public void TheStoreRoundTripsAndRejectsMalformedRecords()
    {
        var store = Store();
        var record = new CatalogRevisionRecord(KeyId, 3, TestFixtures.Sha256(_revision3));

        store.Write(record);
        Assert.Equal(record, store.Read(KeyId));
        Assert.Null(store.Read("cryo-other-1"));

        var path = Path.Combine(CacheRoot, FileCatalogRevisionStore.RecordDirectoryName, KeyId + ".json");
        foreach (var malformed in new[]
                 {
                     "not json",
                     "[]",
                     "{\"version\":1,\"keyId\":\"cryo-other-1\",\"revision\":3,\"sha256\":\"" + record.Sha256 + "\"}",
                     "{\"version\":2,\"keyId\":\"cryo-test-1\",\"revision\":3,\"sha256\":\"" + record.Sha256 + "\"}",
                     "{\"version\":1,\"keyId\":\"cryo-test-1\",\"revision\":0,\"sha256\":\"" + record.Sha256 + "\"}",
                     "{\"version\":1,\"keyId\":\"cryo-test-1\",\"revision\":3,\"sha256\":\"" + record.Sha256.ToUpperInvariant() + "\"}",
                     "{\"version\":1,\"keyId\":\"cryo-test-1\",\"revision\":3,\"sha256\":\"" + record.Sha256 + "\",\"extra\":1}",
                     "{\"version\":1,\"keyId\":\"cryo-test-1\",\"revision\":3,\"revision\":3,\"sha256\":\"" + record.Sha256 + "\"}",
                     new string(' ', FileCatalogRevisionStore.MaxRecordBytes + 1)
                 })
        {
            File.WriteAllText(path, malformed);
            Assert.Throws<InvalidDataException>(() => store.Read(KeyId));
        }

        Assert.Throws<ArgumentException>(() => store.Write(record with { KeyId = "Upper" }));
        Assert.Throws<ArgumentException>(() => store.Write(record with { Revision = 0 }));
        Assert.Throws<ArgumentException>(() => store.Write(record with { Sha256 = "00" }));
        Assert.Throws<ArgumentException>(() => store.Read("..\\escape"));
    }

    // M2: only a source that carries trusted keys (the production address, or a test source given its own
    // keys) checks signatures. A signed catalog from any other --catalog-url address is read unsigned, never
    // grants installation authority, never fetches a signature and never touches the shared revision record.
    [Fact]
    public async Task OnlyASourceWithTrustedKeysChecksSignaturesWhenComposed()
    {
        var signature = Sign(_revision3);
        HttpResponseMessage Respond(HttpRequestMessage request) =>
            request.RequestUri!.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal)
                ? StubResponses.Ok(signature)
                : StubResponses.Ok(_revision3);

        await using (var other = Compose(CatalogSourceConfiguration.ForAddress(SourceB), Respond, out var otherHandler))
        {
            var result = await other.GetRequiredService<ICatalogService>().LoadAsync(refresh: false, Token);

            Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
            Assert.Equal(CatalogTrust.Unsigned, result.Trust);
            Assert.False(result.Trust.GrantsInstallAuthority());
            Assert.DoesNotContain(otherHandler.Requests, request => request.Uri.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal));
            Assert.Null(Store().Read(KeyId));
        }

        await using var production = Compose(CatalogSourceConfiguration.Remote(SourceA, CatalogSignaturePolicy.Required, Trusted), Respond, out _);
        var signed = await production.GetRequiredService<ICatalogService>().LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogTrust.Signed, signed.Trust);
        Assert.IsType<FileCatalogRevisionStore>(production.GetRequiredService<ICatalogRevisionStore>());
        Assert.Equal(3, Store().Read(KeyId)!.Revision);
    }

    // Sharp-edges M1: the trust policy is part of the source, so it holds for a direct construction too.
    [Fact]
    public void OnlyTheProductionAddressTrustsTheProductionKeys()
    {
        var production = CatalogSourceConfiguration.ForAddress(new Uri(CatalogSourceConfiguration.ProductionAddress));
        Assert.True(production.RequiresSignature);
        Assert.Equal(
            CatalogTrustRoots.Production.Select(key => key.KeyId),
            production.TrustedKeys.Select(key => key.KeyId));
        Assert.Empty(CatalogSourceConfiguration.ForAddress(SourceB).TrustedKeys);
        Assert.False(CatalogSourceConfiguration.ForAddress(SourceB).RequiresSignature);
        Assert.Empty(CatalogSourceConfiguration.DevelopmentFixture(TestFixtures.FixtureDirectory).TrustedKeys);

        // The production keys for another address are refused, by key ID or by public key, whatever the policy.
        var root = CatalogTrustRoots.Production[0];
        var renamed = new CatalogSigningKey("renamed-key", [.. root.SubjectPublicKeyInfo]);
        var sameId = new CatalogSigningKey(root.KeyId, _key.ExportSubjectPublicKeyInfo());
        foreach (var policy in new[] { CatalogSignaturePolicy.Required, CatalogSignaturePolicy.Optional })
        {
            Assert.Throws<ArgumentException>(() => CatalogSourceConfiguration.Remote(SourceB, policy, CatalogTrustRoots.Production));
            Assert.Throws<ArgumentException>(() => CatalogSourceConfiguration.Remote(SourceB, policy, [renamed]));
            Assert.Throws<ArgumentException>(() => CatalogSourceConfiguration.Remote(SourceB, policy, [sameId]));
        }

        // The production address always requires a signature.
        Assert.Throws<ArgumentException>(() => CatalogSourceConfiguration.Remote(
            new Uri(CatalogSourceConfiguration.ProductionAddress), CatalogSignaturePolicy.Optional, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => CatalogSourceConfiguration.Remote(SourceB, (CatalogSignaturePolicy)7, []));
    }

    // Sharp-edges M1: a service that trusts the production keys keeps its rollback record durably; an
    // in-memory store (lost at every restart) is refused, and no store at all is refused for any source.
    [Fact]
    public void TheProductionKeysNeedADurableRevisionStore()
    {
        using var http = new HttpClientHarness(StubHttpHandler.Always(() => StubResponses.Status(503)));
        var production = CatalogSourceConfiguration.ForAddress(new Uri(CatalogSourceConfiguration.ProductionAddress));
        var logger = new RecordingLogger<CatalogService>();
        var time = new ManualTimeProvider(Start);

        Assert.Throws<ArgumentException>(() => new CatalogService(
            production, http.Client, new InMemoryCatalogCache(), logger, time, new InMemoryCatalogRevisionStore()));
        Assert.Throws<ArgumentNullException>(() => new CatalogService(
            production, http.Client, new InMemoryCatalogCache(), logger, time, null!));
        using var durable = new CatalogService(production, http.Client, new InMemoryCatalogCache(), logger, time, Store());
        Assert.Equal(CatalogSourceConfiguration.ProductionAddress, production.CatalogUri!.AbsoluteUri);
    }

    // M1: a stolen key signs revision 2^53-1. The launcher rejects that signature (revision above its
    // issue time), so it never reaches the record, and the genuine revision 3 is still accepted.
    [Fact]
    public async Task ASignedRevisionAboveItsIssueTimeIsRejectedAndNeverBecomesTheLimit()
    {
        var stolen = TestFixtures.WithRevision(TestFixtures.CatalogBytes(), CatalogLimits.MaxRevision);
        var sha256 = TestFixtures.Sha256(stolen);
        var message = CatalogSignatures.CreateMessage(KeyId, sha256, CatalogLimits.MaxRevision, Start, Start.AddDays(90));
        var raw = _key.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var signature = CatalogSignatures.Serialize(
            new CatalogSignatureDocument(KeyId, sha256, CatalogLimits.MaxRevision, Start, Start.AddDays(90), raw));
        var handler = new StubHttpHandler((request, _) =>
            request.RequestUri!.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal) ? StubResponses.Ok(signature) : StubResponses.Ok(stolen));
        using (var attacked = new Harness(SourceA, handler, new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, SourceA)), Store(), Trusted))
        {
            var rejected = await attacked.Service.LoadAsync(refresh: false, Token);

            Assert.Equal(CatalogLoadStatus.Failed, rejected.Status);
            Assert.Equal(CatalogFailureKind.SignatureInvalid, rejected.Failure);
            Assert.Null(attacked.Cache.Read());
            Assert.Null(Store().Read(KeyId));
            Assert.Contains(attacked.Logger.Entries, entry => entry.Contains(nameof(CatalogSignatureStatus.RevisionAboveIssueTime), StringComparison.Ordinal));
        }

        using var genuine = Service(SourceA, _revision3);
        var accepted = await genuine.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, accepted.Status);
        Assert.Equal(CatalogTrust.Signed, accepted.Trust);
        Assert.Equal(3, Store().Read(KeyId)!.Revision);
    }

    // Follow-up review, finding 2: a cached copy whose genuine signature is issued a year in the future is
    // not yet valid. It proves nothing now, so it neither seeds nor raises the record (which would then lie
    // above every genuine later revision); the signature-required source discards it as unsigned.
    [Fact]
    public async Task ACachedCopySignedForTheFutureNeverSeedsTheRecord()
    {
        var now = Start.AddDays(1);
        var issued = now.AddYears(1);
        var future = TestFixtures.WithRevision(TestFixtures.CatalogBytes(), issued.ToUnixTimeSeconds());
        var signature = CatalogSignatures.Sign(future, KeyId, _key, issued, issued.AddDays(90));
        var cache = new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, SourceA));
        cache.Write(new CatalogCacheEntry(future, TestFixtures.Sha256(future), issued.ToUnixTimeSeconds(), "\"future\"", now, signature));

        using (var offline = Service(SourceA, catalog: null))
        {
            var result = await offline.Service.LoadAsync(refresh: false, Token);

            Assert.Equal(CatalogLoadStatus.Failed, result.Status);
            Assert.Null(result.Snapshot);
            Assert.Null(Store().Read(KeyId));
            Assert.Null(cache.Read());
            Assert.Contains(offline.Logger.Entries, entry => entry.Contains(nameof(CatalogSignatureStatus.NotYetValid), StringComparison.Ordinal));
        }

        using var genuine = Service(SourceA, _revision3);
        var accepted = await genuine.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, accepted.Status);
        Assert.Equal(CatalogTrust.Signed, accepted.Trust);
        Assert.Equal(3, Store().Read(KeyId)!.Revision);
    }

    // Follow-up review, finding 3: after a key rotation both keys are trusted for a while. A document
    // signed with the old key cannot go below what the new key has already published (and the other way
    // round), the same document re-signed with the other key is accepted, and a record of a key that is
    // no longer trusted limits nothing.
    [Fact]
    public async Task ASignedRevisionBelowTheRecordOfAnyTrustedKeyIsARollback()
    {
        using var newKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        const string NewKeyId = "cryo-test-2";
        CatalogSigningKey[] both =
        [
            new CatalogSigningKey(KeyId, _key.ExportSubjectPublicKeyInfo()),
            new CatalogSigningKey(NewKeyId, newKey.ExportSubjectPublicKeyInfo())
        ];
        Store().Write(new CatalogRevisionRecord("cryo-removed-1", 900, TestFixtures.Sha256(_revision2)));

        using (var rotated = SignedWith(SourceA, _revision3, newKey, NewKeyId, both))
        {
            var result = await rotated.Service.LoadAsync(refresh: false, Token);

            Assert.Equal(CatalogTrust.Signed, result.Trust);
            Assert.Equal(3, Store().Read(NewKeyId)!.Revision);
            Assert.Null(Store().Read(KeyId));
        }

        using (var replay = SignedWith(SourceB, _revision2, _key, KeyId, both))
        {
            var result = await replay.Service.LoadAsync(refresh: false, Token);

            Assert.Equal(CatalogLoadStatus.Failed, result.Status);
            Assert.Equal(CatalogFailureKind.Rollback, result.Failure);
            Assert.Null(replay.Cache.Read());
            Assert.Null(Store().Read(KeyId));
        }

        using (var otherContent = SignedWith(SourceB, TestFixtures.WithLaterPublishedAt(_revision3), _key, KeyId, both))
        {
            Assert.Equal(CatalogFailureKind.Rollback, (await otherContent.Service.LoadAsync(refresh: false, Token)).Failure);
        }

        using (var resigned = SignedWith(SourceB, _revision3, _key, KeyId, both))
        {
            var result = await resigned.Service.LoadAsync(refresh: false, Token);

            Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
            Assert.Equal(CatalogTrust.Signed, result.Trust);
            Assert.Equal(3, Store().Read(KeyId)!.Revision);
        }

        // The removed key's record (revision 900) is ignored because that key is no longer trusted.
        Assert.Equal(900, Store().Read("cryo-removed-1")!.Revision);
    }

    // Follow-up review, finding 4: a signature-required source whose cache cannot be read now still loads,
    // relying on the record for rollback protection; the record still refuses an older document.
    [Fact]
    public async Task AnUnreadableCacheOfASignatureRequiringSourceStillLoadsAgainstTheRecord()
    {
        var cache = new UnreadableCache();
        using (var harness = Service(SourceA, _revision3, cache))
        {
            var result = await harness.Service.LoadAsync(refresh: false, Token);

            Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
            Assert.Equal(CatalogTrust.Signed, result.Trust);
            Assert.Equal(3, Store().Read(KeyId)!.Revision);
            Assert.Equal(_revision3, cache.Written!.Document);
            harness.AssertLogsShowOnlyHosts();
        }

        using var older = Service(SourceA, _revision2, new UnreadableCache());
        var rejected = await older.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Failed, rejected.Status);
        Assert.Equal(CatalogFailureKind.Rollback, rejected.Failure);
    }

    // A source that may be unsigned is held to the cached revision alone, so it still fails the load.
    [Fact]
    public async Task AnUnreadableCacheOfAnUnsignedSourceStillFailsTheLoad()
    {
        var handler = new StubHttpHandler((request, _) => StubResponses.Ok(_revision3));
        using var http = new HttpClientHarness(handler, options => options with { MaxAttempts = 1 });
        using var service = new CatalogService(
            CatalogSourceConfiguration.Remote(SourceB, CatalogSignaturePolicy.Optional, Trusted),
            http.Client,
            new UnreadableCache(),
            new RecordingLogger<CatalogService>(),
            new ManualTimeProvider(Start.AddDays(1)),
            Store());

        var result = await service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Failed, result.Status);
        Assert.Equal(CatalogFailureKind.Storage, result.Failure);
        Assert.Empty(handler.Requests);
    }

    // Follow-up review, findings 4 and 6: access denied on the lock file is retried within the timeout like a
    // sharing violation (here a read-only attribute, removed while the store waits), and still fails, with
    // a message that the lock needs repair, once the timeout has passed.
    [Fact]
    public async Task AccessDeniedOnTheLockIsRetriedWithinTheTimeout()
    {
        Directory.CreateDirectory(CacheRoot);
        var lockPath = Path.Combine(CacheRoot, FileCatalogRevisionStore.LockFileName);
        File.WriteAllBytes(lockPath, []);
        File.SetAttributes(lockPath, FileAttributes.ReadOnly);
        try
        {
            var shortWait = new FileCatalogRevisionStore(CacheRoot, TimeSpan.FromMilliseconds(150));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => shortWait.AcquireLockAsync(Token));

            using (var denied = Service(SourceA, _revision3, store: shortWait))
            {
                var result = await denied.Service.LoadAsync(refresh: false, Token);

                Assert.Equal(CatalogFailureKind.Storage, result.Failure);
                Assert.Empty(denied.Handler.Requests);
                Assert.Contains(denied.Logger.Entries, entry => entry.Contains("needs repair", StringComparison.Ordinal));
                denied.AssertLogsShowOnlyHosts();
            }

            var waiting = new FileCatalogRevisionStore(CacheRoot, TimeSpan.FromSeconds(30));
            var acquire = waiting.AcquireLockAsync(Token);
            await Task.Delay(100, Token);
            Assert.False(acquire.IsCompleted);
            File.SetAttributes(lockPath, FileAttributes.Normal);
            using (await acquire.WaitAsync(TimeSpan.FromSeconds(10), Token))
            {
            }
        }
        finally
        {
            File.SetAttributes(lockPath, FileAttributes.Normal);
        }
    }

    // Follow-up review, finding 5, and the 304 path against the record: two launcher windows share one data
    // folder. After the second accepts revision 3, the first's conditional refresh gets 304 for its revision
    // 2. The record refuses to commit it, so the older copy is shown without installation authority (also
    // when re-read later), and the next refresh reads the newer cached copy again.
    [Fact]
    public async Task ANotModifiedAnswerForACopySupersededByTheRecordLosesAuthority()
    {
        var cache = new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, SourceA));
        var signature2 = Sign(_revision2);
        var first = new StubHttpHandler((request, _) =>
            request.RequestUri!.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal) ? StubResponses.Ok(signature2)
            : request.Headers.IfNoneMatch.ToString() == "\"v2\"" ? StubResponses.NotModified("\"v2\"")
            : StubResponses.Ok(_revision2, "\"v2\""));
        using var window1 = new Harness(SourceA, first, cache, Store(), Trusted);
        var loaded = await window1.Service.LoadAsync(refresh: false, Token);
        Assert.Equal(CatalogTrust.Signed, loaded.Trust);
        Assert.Equal(2, Store().Read(KeyId)!.Revision);

        // A normal 304 keeps the accepted copy and its authority.
        var unchanged = await window1.Service.LoadAsync(refresh: true, Token);
        Assert.Equal(CatalogLoadStatus.Loaded, unchanged.Status);
        Assert.Equal(CatalogTrust.Signed, unchanged.Trust);
        Assert.Equal("\"v2\"", window1.Handler.Requests[^2].IfNoneMatch);

        using (var window2 = Service(SourceA, _revision3, cache))
        {
            Assert.Equal(CatalogTrust.Signed, (await window2.Service.LoadAsync(refresh: false, Token)).Trust);
        }

        Assert.Equal(3, Store().Read(KeyId)!.Revision);
        var superseded = await window1.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, superseded.Status);
        Assert.Equal(CatalogFailureKind.Rollback, superseded.Failure);
        Assert.Equal(2, superseded.Snapshot!.Revision);
        Assert.Equal(CatalogTrust.Unsigned, superseded.Trust);
        Assert.False(superseded.Trust.GrantsInstallAuthority());
        Assert.Equal(CatalogTrust.Unsigned, window1.Service.LoadedResult!.Trust);
        Assert.Equal(3, Store().Read(KeyId)!.Revision);
        Assert.Equal(_revision3, cache.Read()!.Document);

        // The next refresh reads the newer cached copy; the server's older revision is a rollback against it.
        var reloaded = await window1.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, reloaded.Status);
        Assert.Equal(CatalogFailureKind.Rollback, reloaded.Failure);
        Assert.Equal(3, reloaded.Snapshot!.Revision);
        Assert.Equal(CatalogTrust.Signed, reloaded.Trust);
        window1.AssertLogsShowOnlyHosts();
    }

    private Harness SignedWith(Uri source, byte[] catalog, ECDsa key, string keyId, IReadOnlyList<CatalogSigningKey> trusted)
    {
        var signature = CatalogSignatures.Sign(catalog, keyId, key, Start, Start.AddDays(90));
        var handler = new StubHttpHandler((request, _) =>
            request.RequestUri!.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal) ? StubResponses.Ok(signature) : StubResponses.Ok(catalog));
        return new Harness(source, handler, new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, source)), Store(), trusted);
    }

    private FileCatalogRevisionStore Store() => new(CacheRoot);

    private byte[] Sign(byte[] catalog) => CatalogSignatures.Sign(catalog, KeyId, _key, Start, Start.AddDays(90));

    /// <summary>A service for <paramref name="source"/> whose server serves <paramref name="catalog"/> (null: 503) signed.</summary>
    private Harness Service(Uri source, byte[]? catalog, ICatalogCache? cache = null, ICatalogRevisionStore? store = null)
    {
        var signature = catalog is null ? null : Sign(catalog);
        var handler = new StubHttpHandler((request, _) =>
            catalog is null ? StubResponses.Status(503)
            : request.RequestUri!.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal) ? StubResponses.Ok(signature!)
            : StubResponses.Ok(catalog));
        return new Harness(
            source,
            handler,
            cache ?? new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, source)),
            store ?? Store(),
            Trusted);
    }

    private ServiceProvider Compose(
        CatalogSourceConfiguration source,
        Func<HttpRequestMessage, HttpResponseMessage> respond,
        out StubHttpHandler handler)
    {
        var stub = handler = new StubHttpHandler((request, _) => respond(request));
        var services = new ServiceCollection().AddLogging().AddSingleton<TimeProvider>(new ManualTimeProvider(Start.AddDays(1)));
        services.AddLauncherCatalog(new LauncherCatalogOptions
        {
            Source = source,
            CatalogCacheRoot = CacheRoot,
            DownloadsDirectory = Path.Combine(_temp.Path, "downloads")
        });

        // The production handler is replaced by the stub, so nothing here uses the network.
        services.AddSingleton(provider => new SecureHttpClient(
            stub,
            HttpTransferOptions.Default with { MaxAttempts = 1 },
            new RecordingLogger<SecureHttpClient>(),
            provider.GetRequiredService<TimeProvider>()));
        return services.BuildServiceProvider();
    }

    private sealed class Harness : IDisposable
    {
        public Harness(Uri source, StubHttpHandler handler, ICatalogCache cache, ICatalogRevisionStore store, IReadOnlyList<CatalogSigningKey> keys)
        {
            Handler = handler;
            Cache = cache;
            Http = new HttpClientHarness(handler, options => options with { MaxAttempts = 1 }, Time);
            Service = new CatalogService(
                CatalogSourceConfiguration.Remote(source, CatalogSignaturePolicy.Required, keys), Http.Client, cache, Logger, Time, store);
        }

        public ManualTimeProvider Time { get; } = new(Start.AddDays(1));

        public RecordingLogger<CatalogService> Logger { get; } = new();

        public StubHttpHandler Handler { get; }

        public HttpClientHarness Http { get; }

        public ICatalogCache Cache { get; }

        public CatalogService Service { get; }

        public void AssertLogsShowOnlyHosts()
        {
            Logger.AssertNoEntryContains("private-path", "cryo-test-1.json");
            Http.Logger.AssertNoEntryContains("private-path");
        }

        public void Dispose()
        {
            Service.Dispose();
            Http.Dispose();
        }
    }

    private sealed class OrderedStore(ICatalogRevisionStore inner, List<string> order) : ICatalogRevisionStore
    {
        public Task<IDisposable> AcquireLockAsync(CancellationToken cancellationToken) => inner.AcquireLockAsync(cancellationToken);

        public CatalogRevisionRecord? Read(string keyId) => inner.Read(keyId);

        public bool Exists(string keyId) => inner.Exists(keyId);

        public void Write(CatalogRevisionRecord record)
        {
            order.Add("record");
            inner.Write(record);
        }
    }

    private sealed class OrderedCache(ICatalogCache inner, List<string> order) : ICatalogCache
    {
        public CatalogCacheEntry? Read() => inner.Read();

        public void Write(CatalogCacheEntry entry)
        {
            order.Add("cache");
            inner.Write(entry);
        }

        public void Delete() => inner.Delete();
    }

    /// <summary>A cache whose file cannot be read now (for example locked by a scanner); writes are kept.</summary>
    private sealed class UnreadableCache : ICatalogCache
    {
        public CatalogCacheEntry? Written { get; private set; }

        public CatalogCacheEntry? Read() => throw new IOException("The cache file is in use by another process.");

        public void Write(CatalogCacheEntry entry) => Written = entry;

        public void Delete() => throw new InvalidOperationException("An unreadable cache must not be deleted.");
    }

    private sealed class FaultyStore : ICatalogRevisionStore
    {
        public Exception? WriteFailure { get; init; }

        public Task<IDisposable> AcquireLockAsync(CancellationToken cancellationToken) =>
            new InMemoryCatalogRevisionStore().AcquireLockAsync(cancellationToken);

        public CatalogRevisionRecord? Read(string keyId) => null;

        public bool Exists(string keyId) => false;

        public void Write(CatalogRevisionRecord record) => throw WriteFailure!;
    }
}
