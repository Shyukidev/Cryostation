using System.Security.Cryptography;
using Launcher.Catalog;
using Launcher.Core.Catalog;
using Launcher.Infrastructure.Catalog;

namespace Launcher.Infrastructure.Tests;

/// <summary>
/// Owner decision 2026-12-08, "backup retires prod key": once a launcher has accepted one valid catalog
/// signed with <c>cryostation-backup-1</c>, it refuses <c>cryostation-prod-1</c> for good, so a thief holding
/// a stolen production key cannot outbid the owner's backup-signed catalogs. Throwaway keys stand in for the
/// production keys under their IDs at the production address, the only source that may trust those IDs.
/// </summary>
public sealed class CatalogKeyRetirementTests : IDisposable
{
    private const string ProdId = "cryostation-prod-1";
    private const string BackupId = "cryostation-backup-1";

    private static readonly Uri Production = new(CatalogSourceConfiguration.ProductionAddress);
    private static readonly Uri SourceB = new("https://mirror.example.test/private-path/catalog.json");
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly TemporaryDirectory _temp = new();
    private readonly ECDsa _prod = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ECDsa _backup = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _fixture = TestFixtures.CatalogBytes();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string CacheRoot => Path.Combine(_temp.Path, "catalog");

    private string RecordDirectory => Path.Combine(CacheRoot, FileCatalogRevisionStore.RecordDirectoryName);

    private CatalogSigningKey[] Trusted =>
    [
        new CatalogSigningKey(ProdId, _prod.ExportSubjectPublicKeyInfo()),
        new CatalogSigningKey(BackupId, _backup.ExportSubjectPublicKeyInfo())
    ];

    public void Dispose()
    {
        _prod.Dispose();
        _backup.Dispose();
        _temp.Dispose();
    }

    [Fact]
    public void TheProductionRelationAppliesOnlyBetweenKeysASourceTrusts()
    {
        var source = Source();
        var retirement = Assert.Single(source.Retirements);
        Assert.Equal(BackupId, retirement.RetiringKeyId);
        Assert.Equal(ProdId, retirement.RetiredKeyId);

        var production = CatalogSourceConfiguration.ForAddress(Production);
        Assert.Single(production.Retirements);

        // Only one of the two keys trusted: no relation.
        Assert.Empty(CatalogSourceConfiguration.Remote(Production, CatalogSignaturePolicy.Required, [Trusted[0]]).Retirements);
        Assert.Empty(CatalogSourceConfiguration.ForAddress(SourceB).Retirements);
    }

    [Fact]
    public void TheBackupKeyAloneIsRefusedForAnyOtherAddress()
    {
        var backup = CatalogTrustRoots.Production[1];
        Assert.Equal(BackupId, backup.KeyId);
        var renamed = new CatalogSigningKey("renamed-backup", [.. backup.SubjectPublicKeyInfo]);
        var sameId = new CatalogSigningKey(BackupId, _backup.ExportSubjectPublicKeyInfo());
        foreach (var policy in new[] { CatalogSignaturePolicy.Required, CatalogSignaturePolicy.Optional })
        {
            Assert.Throws<ArgumentException>(() => CatalogSourceConfiguration.Remote(SourceB, policy, [backup]));
            Assert.Throws<ArgumentException>(() => CatalogSourceConfiguration.Remote(SourceB, policy, [renamed]));
            Assert.Throws<ArgumentException>(() => CatalogSourceConfiguration.Remote(SourceB, policy, [sameId]));
        }
    }

    [Fact]
    public void RetirementRelationsAreValidated()
    {
        Assert.Throws<ArgumentException>(() => new CatalogKeyRetirement("key-a", "key-a"));
        Assert.Throws<ArgumentException>(() => new CatalogKeyRetirement("Key-A", "key-b"));
        Assert.Throws<ArgumentException>(() => new CatalogKeyRetirement("key-a", ""));

        CatalogSigningKey[] keys =
        [
            new("key-a", _prod.ExportSubjectPublicKeyInfo()),
            new("key-b", _backup.ExportSubjectPublicKeyInfo()),
            new("key-c", _backup.ExportSubjectPublicKeyInfo())
        ];
        Assert.Throws<ArgumentException>(() => CatalogKeyRetirement.Among(
            keys, [new CatalogKeyRetirement("key-a", "key-b"), new CatalogKeyRetirement("key-b", "key-c"), new CatalogKeyRetirement("key-c", "key-a")]));
        Assert.Throws<ArgumentException>(() => CatalogKeyRetirement.Among(
            keys, [new CatalogKeyRetirement("key-a", "key-b"), new CatalogKeyRetirement("key-a", "key-b")]));

        // A chain is allowed; a relation naming an untrusted key is dropped.
        var chain = CatalogKeyRetirement.Among(
            keys, [new CatalogKeyRetirement("key-c", "key-b"), new CatalogKeyRetirement("key-b", "key-a"), new CatalogKeyRetirement("key-z", "key-a")]);
        Assert.Equal(2, chain.Count);
    }

    // The core scenario: prod-1 accepted revision 3; the owner's backup catalog at revision 2 is still accepted
    // (it retires prod-1), and from then on prod-1 is refused at any revision, also above.
    [Fact]
    public async Task TheFirstBackupCatalogIsAcceptedBelowTheProductionRecordAndRetiresTheProductionKey()
    {
        var prod3 = Revision(3);
        var backup2 = Revision(2);
        using (var first = Service(prod3, _prod, ProdId))
        {
            var result = await first.Service.LoadAsync(refresh: false, Token);
            Assert.Equal(CatalogTrust.Signed, result.Trust);
            Assert.Equal(3, Store().Read(ProdId)!.Revision);
        }

        using (var backup = Service(backup2, _backup, BackupId))
        {
            var result = await backup.Service.LoadAsync(refresh: false, Token);

            Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
            Assert.Equal(CatalogTrust.Signed, result.Trust);
            Assert.Equal(2, result.Snapshot!.Revision);
            Assert.Equal(new CatalogRevisionRecord(BackupId, 2, TestFixtures.Sha256(backup2)), Store().Read(BackupId));
            Assert.Equal(backup2, backup.Cache.Read()!.Document);
            Assert.Contains(backup.Logger.Entries, entry => entry.Contains("now refuses the retired signing key", StringComparison.Ordinal));
            backup.AssertLogsShowOnlyHosts();
        }

        foreach (var revision in new long[] { 1, 3, 9 })
        {
            using var thief = Service(Revision(revision), _prod, ProdId);
            var result = await thief.Service.LoadAsync(refresh: false, Token);

            // The backup catalog stays in use with its authority; the thief's catalog is refused as retired.
            Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
            Assert.Equal(CatalogFailureKind.SigningKeyRetired, result.Failure);
            Assert.Equal(2, result.Snapshot!.Revision);
            Assert.Equal(CatalogTrust.Signed, result.Trust);
            Assert.Contains(thief.Logger.Entries, entry => entry.Contains(nameof(CatalogSignatureStatus.KeyRetired), StringComparison.Ordinal));
            Assert.Equal(backup2, thief.Cache.Read()!.Document);
            Assert.Equal(3, Store().Read(ProdId)!.Revision);
        }

        // Later backup catalogs are held to the backup record as usual.
        using (var older = Service(Revision(1), _backup, BackupId))
        {
            Assert.Equal(CatalogFailureKind.Rollback, (await older.Service.LoadAsync(refresh: false, Token)).Failure);
        }

        using var newer = Service(Revision(4), _backup, BackupId);
        var accepted = await newer.Service.LoadAsync(refresh: false, Token);
        Assert.Equal(CatalogLoadStatus.Loaded, accepted.Status);
        Assert.Equal(CatalogTrust.Signed, accepted.Trust);
        Assert.Equal(4, Store().Read(BackupId)!.Revision);
    }

    // Before any backup catalog, prod-1 works exactly as before: the same revision with other content is a
    // rollback, identical bytes are accepted; the same document re-signed with the backup key is accepted.
    [Fact]
    public async Task BeforeAnyBackupCatalogTheProductionKeyWorksAsBefore()
    {
        var prod3 = Revision(3);
        using (var first = Service(prod3, _prod, ProdId))
        {
            Assert.Equal(CatalogTrust.Signed, (await first.Service.LoadAsync(refresh: false, Token)).Trust);
        }

        using (var changed = Service(TestFixtures.WithLaterPublishedAt(prod3), _prod, ProdId))
        {
            var result = await changed.Service.LoadAsync(refresh: false, Token);
            Assert.Equal(CatalogFailureKind.Rollback, result.Failure);
            Assert.Equal(prod3, changed.Cache.Read()!.Document);
        }

        Directory.Delete(FileCatalogCache.DirectoryFor(CacheRoot, Production), recursive: true);
        using (var changedWithoutCache = Service(TestFixtures.WithLaterPublishedAt(prod3), _prod, ProdId))
        {
            // The record alone refuses it too.
            Assert.Equal(CatalogFailureKind.Rollback, (await changedWithoutCache.Service.LoadAsync(refresh: false, Token)).Failure);
        }

        using (var same = Service(prod3, _prod, ProdId))
        {
            var result = await same.Service.LoadAsync(refresh: false, Token);
            Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
            Assert.Equal(CatalogTrust.Signed, result.Trust);
        }

        using (var lower = Service(Revision(2), _prod, ProdId))
        {
            Assert.Equal(CatalogFailureKind.Rollback, (await lower.Service.LoadAsync(refresh: false, Token)).Failure);
        }

        Assert.Null(Store().Read(BackupId));

        using var resigned = Service(prod3, _backup, BackupId);
        var accepted = await resigned.Service.LoadAsync(refresh: false, Token);
        Assert.Equal(CatalogLoadStatus.Loaded, accepted.Status);
        Assert.Equal(CatalogTrust.Signed, accepted.Trust);
        Assert.Equal(3, Store().Read(BackupId)!.Revision);
    }

    // A window that still shows the prod-1 catalog loses its authority once another window has retired prod-1:
    // the thief's newer prod-1 catalog is refused, the shown copy is rated unsigned, and the next refresh
    // accepts the backup catalog again.
    [Fact]
    public async Task ASessionCopySignedWithTheRetiredKeyStopsGrantingAuthority()
    {
        var cache = new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, Production));
        var server = new Server(Revision(3), _prod, ProdId);
        using var window1 = new Harness(server.Handler, cache, Store(), Source());
        Assert.Equal(CatalogTrust.Signed, (await window1.Service.LoadAsync(refresh: false, Token)).Trust);

        using (var window2 = Service(Revision(2), _backup, BackupId))
        {
            Assert.Equal(CatalogTrust.Signed, (await window2.Service.LoadAsync(refresh: false, Token)).Trust);
        }

        server.Serve(Revision(5), _prod, ProdId);
        var refused = await window1.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, refused.Status);
        Assert.Equal(CatalogFailureKind.SigningKeyRetired, refused.Failure);
        Assert.Equal(3, refused.Snapshot!.Revision);
        Assert.Equal(CatalogTrust.Unsigned, refused.Trust);
        Assert.False(refused.Trust.GrantsInstallAuthority());
        Assert.Equal(CatalogTrust.Unsigned, window1.Service.LoadedResult!.Trust);
        Assert.Equal(3, Store().Read(ProdId)!.Revision);

        // The next refresh reads the backup catalog that window 2 cached; the server now serves the backup again.
        server.Serve(Revision(2), _backup, BackupId);
        var reloaded = await window1.Service.LoadAsync(refresh: true, Token);
        Assert.Equal(CatalogLoadStatus.Loaded, reloaded.Status);
        Assert.Equal(2, reloaded.Snapshot!.Revision);
        Assert.Equal(CatalogTrust.Signed, reloaded.Trust);
        window1.AssertLogsShowOnlyHosts();
    }

    // Security review 2026-12-08, M1: once another window has retired prod-1, the open window's loaded result (read
    // by the install gates) is unsigned at once, with no refresh and no request.
    [Fact]
    public async Task TheLoadedResultLosesAuthorityAsSoonAsAnotherWindowRetiresTheKey()
    {
        var cache = new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, Production));
        var server = new Server(Revision(3), _prod, ProdId);
        using var window1 = new Harness(server.Handler, cache, Store(), Source());
        Assert.Equal(CatalogTrust.Signed, (await window1.Service.LoadAsync(refresh: false, Token)).Trust);
        Assert.Equal(CatalogTrust.Signed, window1.Service.LoadedResult!.Trust);
        var requests = server.Handler.Requests.Count;

        using (var window2 = Service(Revision(2), _backup, BackupId))
        {
            Assert.Equal(CatalogTrust.Signed, (await window2.Service.LoadAsync(refresh: false, Token)).Trust);
        }

        var loaded = window1.Service.LoadedResult!;
        Assert.Equal(CatalogTrust.Unsigned, loaded.Trust);
        Assert.False(loaded.Trust.GrantsInstallAuthority());
        Assert.Equal(3, loaded.Snapshot!.Revision);

        // A load without refresh re-reads the retirement under the lock and agrees.
        Assert.Equal(CatalogTrust.Unsigned, (await window1.Service.LoadAsync(refresh: false, Token)).Trust);
        Assert.Equal(requests, server.Handler.Requests.Count);
    }

    // M1: a refresh whose catalog or signature request fails after another window retired prod-1 falls back to the
    // shown prod-1 copy without authority.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AFailedRefreshAfterAnotherWindowRetiredTheKeyFallsBackWithoutAuthority(bool catalogFails, bool signatureFails)
    {
        var cache = new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, Production));
        var server = new Server(Revision(3), _prod, ProdId);
        using var window1 = new Harness(server.Handler, cache, Store(), Source());
        Assert.Equal(CatalogTrust.Signed, (await window1.Service.LoadAsync(refresh: false, Token)).Trust);

        using (var window2 = Service(Revision(2), _backup, BackupId))
        {
            Assert.Equal(CatalogTrust.Signed, (await window2.Service.LoadAsync(refresh: false, Token)).Trust);
        }

        server.Unavailable(catalogFails, signatureFails);
        var result = await window1.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogFailureKind.HttpStatus, result.Failure);
        Assert.Equal(3, result.Snapshot!.Revision);
        Assert.Equal(CatalogTrust.Unsigned, result.Trust);
        Assert.Equal(CatalogTrust.Unsigned, window1.Service.LoadedResult!.Trust);
        window1.AssertLogsShowOnlyHosts();
    }

    // A 304 for the copy shown so far, after another window retired its key, takes its authority away too.
    [Fact]
    public async Task ANotModifiedAnswerForACopySignedWithTheRetiredKeyLosesAuthority()
    {
        var cache = new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, Production));
        var prod3 = Revision(3);
        var signature = Sign(prod3, _prod, ProdId);
        var handler = new StubHttpHandler((request, _) =>
            request.RequestUri!.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal) ? StubResponses.Ok(signature)
            : request.Headers.IfNoneMatch.ToString() == "\"v3\"" ? StubResponses.NotModified("\"v3\"")
            : StubResponses.Ok(prod3, "\"v3\""));
        using var window1 = new Harness(handler, cache, Store(), Source());
        Assert.Equal(CatalogTrust.Signed, (await window1.Service.LoadAsync(refresh: false, Token)).Trust);

        Store().Write(new CatalogRevisionRecord(BackupId, 2, TestFixtures.Sha256(Revision(2))));
        var result = await window1.Service.LoadAsync(refresh: true, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogFailureKind.SigningKeyRetired, result.Failure);
        Assert.Equal(CatalogTrust.Unsigned, result.Trust);
        Assert.Equal(CatalogTrust.Unsigned, window1.Service.LoadedResult!.Trust);
    }

    // Crash after the backup record was written but before the cache: the cached prod-1 copy no longer counts
    // as signed, so the signature-required source discards it; offline nothing is shown, online the backup
    // catalog is accepted again against its own record.
    [Fact]
    public async Task ACachedCopySignedWithTheRetiredKeyIsDiscardedAndTheBackupCatalogIsAcceptedAgain()
    {
        var prod3 = Revision(3);
        var backup2 = Revision(2);
        var cache = new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, Production));
        cache.Write(new CatalogCacheEntry(prod3, TestFixtures.Sha256(prod3), 3, "\"v3\"", Start, Sign(prod3, _prod, ProdId)));
        Store().Write(new CatalogRevisionRecord(ProdId, 3, TestFixtures.Sha256(prod3)));
        Store().Write(new CatalogRevisionRecord(BackupId, 2, TestFixtures.Sha256(backup2)));

        using (var offline = new Harness(StubHttpHandler.Always(() => StubResponses.Status(503)), cache, Store(), Source()))
        {
            var result = await offline.Service.LoadAsync(refresh: false, Token);

            Assert.Equal(CatalogLoadStatus.Failed, result.Status);
            Assert.Null(result.Snapshot);
            Assert.Null(cache.Read());
            Assert.Contains(offline.Logger.Entries, entry => entry.Contains(nameof(CatalogSignatureStatus.KeyRetired), StringComparison.Ordinal));
        }

        using var online = Service(backup2, _backup, BackupId);
        var accepted = await online.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Loaded, accepted.Status);
        Assert.Equal(CatalogTrust.Signed, accepted.Trust);
        Assert.Equal(2, Store().Read(BackupId)!.Revision);
    }

    // The order is: verify the backup signature, raise (write) the backup record, which retires prod-1, and
    // only then accept and cache the document.
    [Fact]
    public async Task TheBackupRecordIsWrittenBeforeTheDocumentIsCached()
    {
        using (var first = Service(Revision(3), _prod, ProdId))
        {
            await first.Service.LoadAsync(refresh: false, Token);
        }

        var order = new List<string>();
        var backup2 = Revision(2);
        var signature = Sign(backup2, _backup, BackupId);
        var handler = new StubHttpHandler((request, _) =>
            request.RequestUri!.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal) ? StubResponses.Ok(signature) : StubResponses.Ok(backup2));
        var cache = new OrderedCache(new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, Production)), order);
        using var harness = new Harness(handler, cache, new OrderedStore(Store(), order), Source());

        Assert.Equal(CatalogTrust.Signed, (await harness.Service.LoadAsync(refresh: false, Token)).Trust);
        Assert.Equal(["record:" + BackupId, "cache"], order);
    }

    // The backup record cannot be written (for example the disk is full): nothing is accepted and prod-1 is not
    // retired; the previous catalog stays in use with its authority.
    [Fact]
    public async Task ABackupRecordThatCannotBeWrittenRetiresNothingAndAcceptsNothing()
    {
        using (var first = Service(Revision(3), _prod, ProdId))
        {
            await first.Service.LoadAsync(refresh: false, Token);
        }

        var backup2 = Revision(2);
        var signature = Sign(backup2, _backup, BackupId);
        var handler = new StubHttpHandler((request, _) =>
            request.RequestUri!.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal) ? StubResponses.Ok(signature) : StubResponses.Ok(backup2));
        var cache = new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, Production));
        using (var failing = new Harness(handler, cache, new FailingWriteStore(Store()), Source()))
        {
            var result = await failing.Service.LoadAsync(refresh: false, Token);

            Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
            Assert.Equal(CatalogFailureKind.Storage, result.Failure);
            Assert.Equal(3, result.Snapshot!.Revision);
            Assert.Equal(CatalogTrust.Signed, result.Trust);
        }

        Assert.Null(Store().Read(BackupId));

        // A record half-written by a crash (the temporary file before the atomic replace) retires nothing either.
        Directory.CreateDirectory(RecordDirectory);
        File.WriteAllText(Path.Combine(RecordDirectory, BackupId + ".json.tmp"), "{\"version\":1,");
        using var prod4 = Service(Revision(4), _prod, ProdId);
        var accepted = await prod4.Service.LoadAsync(refresh: false, Token);
        Assert.Equal(CatalogLoadStatus.Loaded, accepted.Status);
        Assert.Equal(CatalogTrust.Signed, accepted.Trust);
    }

    // The retirement survives a restart: the durable backup record alone (no cache) keeps prod-1 refused.
    [Fact]
    public async Task TheBackupRecordKeepsTheProductionKeyRetiredAfterARestart()
    {
        using (var backup = Service(Revision(2), _backup, BackupId))
        {
            Assert.Equal(CatalogTrust.Signed, (await backup.Service.LoadAsync(refresh: false, Token)).Trust);
        }

        Directory.Delete(FileCatalogCache.DirectoryFor(CacheRoot, Production), recursive: true);
        using var restarted = Service(Revision(10), _prod, ProdId);
        var result = await restarted.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.Failed, result.Status);
        Assert.Equal(CatalogFailureKind.SigningKeyRetired, result.Failure);
        Assert.Null(restarted.Cache.Read());
        Assert.Null(Store().Read(ProdId));
    }

    // Security review 2026-12-08, L2: a damaged backup record never un-retires prod-1. A prod-1 catalog is refused
    // as retired, and the next valid backup catalog replaces the damaged record (prod-1 stays retired throughout).
    [Fact]
    public async Task ADamagedBackupRecordKeepsTheProductionKeyRetiredAndIsReplacedByTheNextBackupCatalog()
    {
        using (var first = Service(Revision(3), _prod, ProdId))
        {
            Assert.Equal(CatalogTrust.Signed, (await first.Service.LoadAsync(refresh: false, Token)).Trust);
        }

        Directory.CreateDirectory(RecordDirectory);
        File.WriteAllText(Path.Combine(RecordDirectory, BackupId + ".json"), "not json");

        // The damaged record was last written before the backup catalog below was signed (follow-up review, L1).
        File.SetLastWriteTimeUtc(Path.Combine(RecordDirectory, BackupId + ".json"), Start.AddHours(-1).UtcDateTime);

        using (var prod = Service(Revision(4), _prod, ProdId))
        {
            var result = await prod.Service.LoadAsync(refresh: false, Token);

            // The cached prod-1 copy counts as unsigned and is discarded by the signature-required source.
            Assert.Equal(CatalogLoadStatus.Failed, result.Status);
            Assert.Equal(CatalogFailureKind.SigningKeyRetired, result.Failure);
            Assert.Null(result.Snapshot);
            Assert.Equal(3, Store().Read(ProdId)!.Revision);

            // The storage notice says to keep a record the log says to keep; this log says so, with the key ID only.
            Assert.Contains(prod.Logger.Entries, entry => entry.Contains(BackupId, StringComparison.Ordinal)
                && entry.Contains("Keep this record", StringComparison.Ordinal));
            prod.AssertLogsShowOnlyHosts();
        }

        Assert.Throws<InvalidDataException>(() => Store().Read(BackupId));
        using (var backup = Service(Revision(2), _backup, BackupId))
        {
            var result = await backup.Service.LoadAsync(refresh: false, Token);

            Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
            Assert.Equal(CatalogTrust.Signed, result.Trust);
            Assert.Contains(backup.Logger.Entries, entry => entry.Contains("damaged catalog revision record", StringComparison.Ordinal));
        }

        Assert.Equal(2, Store().Read(BackupId)!.Revision);
        using var thief = Service(Revision(9), _prod, ProdId);
        Assert.Equal(CatalogFailureKind.SigningKeyRetired, (await thief.Service.LoadAsync(refresh: false, Token)).Failure);
    }

    // Security review 2026-12-08, L1: a backup record path that is a folder is not "no record". A prod-1 load fails
    // with a storage notice instead of being accepted, and an open prod-1 window loses its authority.
    [Fact]
    public async Task ABackupRecordPathThatIsAFolderIsAStorageFailureNotAnAbsentRecord()
    {
        var cache = new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, Production));
        var server = new Server(Revision(3), _prod, ProdId);
        using var window1 = new Harness(server.Handler, cache, Store(), Source());
        Assert.Equal(CatalogTrust.Signed, (await window1.Service.LoadAsync(refresh: false, Token)).Trust);

        Directory.CreateDirectory(Path.Combine(RecordDirectory, BackupId + ".json"));
        Assert.Throws<IOException>(() => Store().Read(BackupId));
        Assert.True(Store().Exists(BackupId));
        Assert.Equal(CatalogTrust.Unsigned, window1.Service.LoadedResult!.Trust);

        using (var prod = Service(Revision(4), _prod, ProdId))
        {
            var result = await prod.Service.LoadAsync(refresh: false, Token);

            Assert.Equal(CatalogLoadStatus.Failed, result.Status);
            Assert.Equal(CatalogFailureKind.Storage, result.Failure);
            // Follow-up review, L2: the unreadable record's log gives a way out (remove the folder or fix the
            // permissions; moving it aside is safe once a backup catalog was shown), with the key ID only.
            Assert.Contains(prod.Logger.Entries, entry => entry.Contains(BackupId, StringComparison.Ordinal)
                && entry.Contains("could not be read", StringComparison.Ordinal)
                && entry.Contains("If a folder is in the record's place, remove that folder", StringComparison.Ordinal)
                && entry.Contains("fix the record file's permissions", StringComparison.Ordinal)
                && entry.Contains("moved aside once Cryostation has shown a catalog signed with that key", StringComparison.Ordinal));
            Assert.DoesNotContain(prod.Logger.Entries, entry => entry.Contains("could not be read", StringComparison.Ordinal)
                && entry.Contains("Keep this record", StringComparison.Ordinal));
            prod.AssertLogsShowOnlyHosts();
        }

        Assert.Equal(3, Store().Read(ProdId)!.Revision);
        server.Serve(Revision(4), _prod, ProdId);
        var refreshed = await window1.Service.LoadAsync(refresh: true, Token);
        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, refreshed.Status);
        Assert.Equal(CatalogFailureKind.Storage, refreshed.Failure);
        Assert.Equal(CatalogTrust.Unsigned, refreshed.Trust);
    }

    // The storage notice now asks to move aside only the one damaged record file (security review 2026-12-08, L2),
    // but if the whole folder is moved anyway, the cached backup catalog seeds the backup record again on the next
    // load, before anything is fetched, so prod-1 stays retired.
    [Fact]
    public async Task MovingTheRecordsAsideKeepsTheRetirementWhileTheBackupCatalogIsCached()
    {
        using (var backup = Service(Revision(2), _backup, BackupId))
        {
            await backup.Service.LoadAsync(refresh: false, Token);
        }

        Directory.Move(RecordDirectory, Path.Combine(_temp.Path, "signed-revisions-backup"));
        using var thief = Service(Revision(10), _prod, ProdId);
        var result = await thief.Service.LoadAsync(refresh: false, Token);

        Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
        Assert.Equal(CatalogFailureKind.SigningKeyRetired, result.Failure);
        Assert.Equal(2, result.Snapshot!.Revision);
        Assert.Equal(CatalogTrust.Signed, result.Trust);
        Assert.Equal(2, Store().Read(BackupId)!.Revision);
        Assert.Null(Store().Read(ProdId));
    }

    // Follow-up review, L1: the repair of a damaged backup record is bounded. The record was at revision 5; with the
    // cache gone, an older but still unexpired backup catalog (revision 2, signed before the record was last
    // written) is refused and the record stays damaged, so it cannot become the new floor. A backup catalog signed
    // after the record was last written repairs it.
    [Fact]
    public async Task ADamagedBackupRecordIsNotRepairedByAnOlderBackupCatalogWithoutTheCache()
    {
        using (var backup5 = Service(Revision(5), _backup, BackupId))
        {
            Assert.Equal(CatalogTrust.Signed, (await backup5.Service.LoadAsync(refresh: false, Token)).Trust);
        }

        var recordPath = Path.Combine(RecordDirectory, BackupId + ".json");
        File.WriteAllText(recordPath, "not json");
        File.SetLastWriteTimeUtc(recordPath, Start.AddHours(12).UtcDateTime);
        Directory.Delete(FileCatalogCache.DirectoryFor(CacheRoot, Production), recursive: true);

        var server = new Server(Revision(2), _backup, BackupId, Start.AddDays(-5));
        using (var replay = new Harness(server.Handler, new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, Production)), Store(), Source()))
        {
            var result = await replay.Service.LoadAsync(refresh: false, Token);

            Assert.Equal(CatalogLoadStatus.Failed, result.Status);
            Assert.Equal(CatalogFailureKind.Storage, result.Failure);
            Assert.Null(replay.Cache.Read());
            Assert.Contains(replay.Logger.Entries, entry => entry.Contains("is not replaced by catalog revision", StringComparison.Ordinal));
            replay.AssertLogsShowOnlyHosts();
        }

        Assert.Throws<InvalidDataException>(() => Store().Read(BackupId));
        Assert.Equal("not json", File.ReadAllText(recordPath));

        // prod-1 stays retired by the damaged record.
        using (var thief = Service(Revision(9), _prod, ProdId))
        {
            Assert.Equal(CatalogFailureKind.SigningKeyRetired, (await thief.Service.LoadAsync(refresh: false, Token)).Failure);
        }

        // A backup catalog signed after the record was last written repairs it.
        server.Serve(Revision(6), _backup, BackupId, Start.AddHours(20));
        using (var newer = new Harness(server.Handler, new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, Production)), Store(), Source()))
        {
            var result = await newer.Service.LoadAsync(refresh: false, Token);

            Assert.Equal(CatalogLoadStatus.Loaded, result.Status);
            Assert.Equal(CatalogTrust.Signed, result.Trust);
            Assert.Contains(newer.Logger.Entries, entry => entry.Contains("damaged catalog revision record", StringComparison.Ordinal)
                && entry.Contains("is replaced", StringComparison.Ordinal));
        }

        Assert.Equal(6, Store().Read(BackupId)!.Revision);
    }

    // L1, the other bound: a signed cached backup copy read by this load holds the repair back. The record is repaired
    // from the cached revision 5 (signed before the record was last written), and an older backup catalog is then a
    // rollback against it.
    [Fact]
    public async Task ADamagedBackupRecordIsRepairedFromTheSignedCachedBackupCopy()
    {
        using (var backup5 = Service(Revision(5), _backup, BackupId))
        {
            Assert.Equal(CatalogTrust.Signed, (await backup5.Service.LoadAsync(refresh: false, Token)).Trust);
        }

        var recordPath = Path.Combine(RecordDirectory, BackupId + ".json");
        File.WriteAllText(recordPath, "not json");
        File.SetLastWriteTimeUtc(recordPath, Start.AddHours(12).UtcDateTime);

        var server = new Server(Revision(2), _backup, BackupId, Start.AddDays(-5));
        using (var replay = new Harness(server.Handler, new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, Production)), Store(), Source()))
        {
            var result = await replay.Service.LoadAsync(refresh: false, Token);

            Assert.Equal(CatalogLoadStatus.CachedAfterFailure, result.Status);
            Assert.Equal(CatalogFailureKind.Rollback, result.Failure);
            Assert.Equal(5, result.Snapshot!.Revision);
            Assert.Equal(CatalogTrust.Signed, result.Trust);
        }

        Assert.Equal(5, Store().Read(BackupId)!.Revision);
    }

    // Follow-up review, L3: a dangling link (a junction, or a file symbolic link where permitted) at the backup record
    // path is not "no record". Read throws IOException and Exists agrees that something is there, so prod-1 stays
    // retired: a prod-1 load fails with a storage notice and writes nothing.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADanglingLinkAtTheBackupRecordPathKeepsTheProductionKeyRetired(bool fileSymbolicLink)
    {
        using (var backup = Service(Revision(2), _backup, BackupId))
        {
            Assert.Equal(CatalogTrust.Signed, (await backup.Service.LoadAsync(refresh: false, Token)).Trust);
        }

        var recordPath = Path.Combine(RecordDirectory, BackupId + ".json");
        File.Delete(recordPath);
        Directory.Delete(FileCatalogCache.DirectoryFor(CacheRoot, Production), recursive: true);
        var missingTarget = Path.Combine(_temp.Path, "missing-target");
        if (fileSymbolicLink)
        {
            Assert.SkipUnless(FileSystemLinks.TryCreateFileLink(recordPath, missingTarget), "File symbolic links need Developer Mode or elevation.");
        }
        else
        {
            Assert.True(FileSystemLinks.TryCreateDirectoryLink(recordPath, missingTarget), "A junction could not be created here.");
        }

        Assert.False(Path.Exists(missingTarget));
        Assert.Throws<IOException>(() => Store().Read(BackupId));
        Assert.True(Store().Exists(BackupId));

        using (var thief = Service(Revision(9), _prod, ProdId))
        {
            var result = await thief.Service.LoadAsync(refresh: false, Token);

            Assert.Equal(CatalogLoadStatus.Failed, result.Status);
            Assert.Equal(CatalogFailureKind.Storage, result.Failure);
            Assert.NotEqual(CatalogTrust.Signed, result.Trust);
            Assert.Null(thief.Cache.Read());
            thief.AssertLogsShowOnlyHosts();
        }

        Assert.Null(Store().Read(ProdId));
    }

    // L3: a link at the record path is refused even when its target is a valid record file.
    [Fact]
    public void ALinkAtTheRecordPathIsRefusedEvenWhenItsTargetIsAValidRecord()
    {
        var elsewhere = Path.Combine(_temp.Path, "elsewhere");
        new FileCatalogRevisionStore(elsewhere).Write(new CatalogRevisionRecord(BackupId, 2, TestFixtures.Sha256(Revision(2))));
        Directory.CreateDirectory(RecordDirectory);
        Assert.SkipUnless(
            FileSystemLinks.TryCreateFileLink(
                Path.Combine(RecordDirectory, BackupId + ".json"),
                Path.Combine(elsewhere, FileCatalogRevisionStore.RecordDirectoryName, BackupId + ".json")),
            "File symbolic links need Developer Mode or elevation.");

        Assert.Throws<IOException>(() => Store().Read(BackupId));
        Assert.True(Store().Exists(BackupId));
    }

    // Two launcher windows commit at the same time under the inter-process lock: whichever order they take,
    // the backup catalog is accepted, prod-1 ends retired, and a later prod-1 catalog is refused.
    [Fact]
    public async Task ConcurrentWindowsAlwaysEndWithTheProductionKeyRetired()
    {
        for (var round = 0; round < 4; round++)
        {
            var root = Path.Combine(_temp.Path, "round-" + round);
            var prodCache = new FileCatalogCache(FileCatalogCache.DirectoryFor(root, Production));
            var backupCache = new FileCatalogCache(Path.Combine(root, "other-window-cache"));
            using var prodWindow = new Harness(new Server(Revision(5), _prod, ProdId).Handler, prodCache, new FileCatalogRevisionStore(root), Source());
            using var backupWindow = new Harness(new Server(Revision(2), _backup, BackupId).Handler, backupCache, new FileCatalogRevisionStore(root), Source());

            var results = await Task.WhenAll(
                Task.Run(() => prodWindow.Service.LoadAsync(refresh: false, Token), Token),
                Task.Run(() => backupWindow.Service.LoadAsync(refresh: false, Token), Token));

            Assert.Equal(CatalogLoadStatus.Loaded, results[1].Status);
            Assert.Equal(CatalogTrust.Signed, results[1].Trust);
            Assert.True(
                results[0] is { Status: CatalogLoadStatus.Loaded }
                || results[0] is { Status: CatalogLoadStatus.Failed, Failure: CatalogFailureKind.SigningKeyRetired });
            Assert.Equal(2, new FileCatalogRevisionStore(root).Read(BackupId)!.Revision);

            using var later = new Harness(new Server(Revision(6), _prod, ProdId).Handler, prodCache, new FileCatalogRevisionStore(root), Source());
            var refused = await later.Service.LoadAsync(refresh: false, Token);
            Assert.Equal(CatalogFailureKind.SigningKeyRetired, refused.Failure);
            Assert.NotEqual(CatalogTrust.Signed, refused.Trust);
        }
    }

    private CatalogSourceConfiguration Source() => CatalogSourceConfiguration.Remote(Production, CatalogSignaturePolicy.Required, Trusted);

    private FileCatalogRevisionStore Store() => new(CacheRoot);

    private byte[] Revision(long revision) => TestFixtures.WithRevision(_fixture, revision);

    private static byte[] Sign(byte[] catalog, ECDsa key, string keyId) => Sign(catalog, key, keyId, Start);

    private static byte[] Sign(byte[] catalog, ECDsa key, string keyId, DateTimeOffset issuedAt) =>
        CatalogSignatures.Sign(catalog, keyId, key, issuedAt, issuedAt.AddDays(90));

    /// <summary>A service for the production address whose server serves <paramref name="catalog"/> signed with <paramref name="key"/>.</summary>
    private Harness Service(byte[] catalog, ECDsa key, string keyId) =>
        new(
            new Server(catalog, key, keyId).Handler,
            new FileCatalogCache(FileCatalogCache.DirectoryFor(CacheRoot, Production)),
            Store(),
            Source());

    /// <summary>A catalog server whose document and signature can be replaced between loads.</summary>
    private sealed class Server
    {
        private readonly Lock _sync = new();
        private byte[] _catalog = [];
        private byte[] _signature = [];
        private bool _catalogUnavailable;
        private bool _signatureUnavailable;

        public Server(byte[] catalog, ECDsa key, string keyId)
            : this(catalog, key, keyId, Start)
        {
        }

        public Server(byte[] catalog, ECDsa key, string keyId, DateTimeOffset issuedAt)
        {
            Serve(catalog, key, keyId, issuedAt);
            Handler = new StubHttpHandler((request, _) =>
            {
                lock (_sync)
                {
                    var isSignature = request.RequestUri!.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal);
                    return isSignature
                        ? _signatureUnavailable ? StubResponses.Status(503) : StubResponses.Ok(_signature)
                        : _catalogUnavailable ? StubResponses.Status(503) : StubResponses.Ok(_catalog);
                }
            });
        }

        public StubHttpHandler Handler { get; }

        /// <summary>Makes the catalog or the signature request answer 503 from now on.</summary>
        public void Unavailable(bool catalog, bool signature)
        {
            lock (_sync)
            {
                _catalogUnavailable = catalog;
                _signatureUnavailable = signature;
            }
        }

        public void Serve(byte[] catalog, ECDsa key, string keyId) => Serve(catalog, key, keyId, Start);

        public void Serve(byte[] catalog, ECDsa key, string keyId, DateTimeOffset issuedAt)
        {
            var signature = Sign(catalog, key, keyId, issuedAt);
            lock (_sync)
            {
                _catalog = catalog;
                _signature = signature;
            }
        }
    }

    private sealed class Harness : IDisposable
    {
        public Harness(StubHttpHandler handler, ICatalogCache cache, ICatalogRevisionStore store, CatalogSourceConfiguration source)
        {
            Cache = cache;
            Http = new HttpClientHarness(handler, options => options with { MaxAttempts = 1 }, Time);
            Service = new CatalogService(source, Http.Client, cache, Logger, Time, store);
        }

        public ManualTimeProvider Time { get; } = new(Start.AddDays(1));

        public RecordingLogger<CatalogService> Logger { get; } = new();

        public HttpClientHarness Http { get; }

        public ICatalogCache Cache { get; }

        public CatalogService Service { get; }

        public void AssertLogsShowOnlyHosts()
        {
            Logger.AssertNoEntryContains("private-path", ".json", @":\");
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
            order.Add("record:" + record.KeyId);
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

    private sealed class FailingWriteStore(ICatalogRevisionStore inner) : ICatalogRevisionStore
    {
        public Task<IDisposable> AcquireLockAsync(CancellationToken cancellationToken) => inner.AcquireLockAsync(cancellationToken);

        public CatalogRevisionRecord? Read(string keyId) => inner.Read(keyId);

        public bool Exists(string keyId) => inner.Exists(keyId);

        public void Write(CatalogRevisionRecord record) => throw new IOException("There is not enough space on the disk.");
    }
}
