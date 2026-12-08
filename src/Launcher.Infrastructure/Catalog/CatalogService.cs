using System.Net.Http.Headers;
using System.Security.Cryptography;
using Launcher.Catalog;
using Launcher.Core.Catalog;
using Launcher.Infrastructure.Http;
using Launcher.Infrastructure.Logging;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Catalog;

/// <summary>
/// Loads the configured catalog, validates it completely, and keeps the last accepted
/// document as an offline fallback and as a rollback high-water mark: a different document
/// must have a higher revision. When the launcher trusts at least one signing key, a remote
/// catalog's detached signature (<c>&lt;catalog URL path&gt;.sig</c>) is fetched and checked
/// before the rollback check: a signature the server reports as absent (404/410) leaves the
/// catalog unsigned, one that cannot be fetched fails the load, an invalid one rejects the
/// document, and once a trusted key has signed any catalog of the data folder (its durable revision
/// record exists), an unsigned new document is refused by every source that trusts that key, whatever
/// its URL (security review 2026-12-07, variant V11). The trusted keys come from the source
/// (<see cref="CatalogSourceConfiguration.TrustedKeys"/>), which allows the production keys only for the
/// production address, and the revision store is required (sharp-edges M1). A source with
/// <see cref="CatalogSourceConfiguration.RequiresSignature"/> (the built-in production catalog)
/// never accepts or caches an unsigned document. Here "signed" means that the signature verifies
/// with a key the launcher trusts now; a cached signature that no longer does (its key was removed,
/// or it is malformed, wrong, for another document or not yet valid) counts as no signature, while one
/// that has only expired still counts. An unsigned document never limits the revision of a
/// later signed one. Only a currently valid signature grants installation authority, and trust is
/// re-evaluated each time a loaded result is returned, so an expired signature loses it without a
/// refresh; the local development fixture never has it. A signature is verified (hash and ECDSA)
/// once, when its document is accepted or the cache is loaded; the trusted keys are fixed for the
/// service's lifetime, so re-evaluating trust compares only its validity period with the clock.
/// Besides the per-URL cache, every document signed with a trusted key is held to durable records of
/// the highest revision (and its SHA-256) accepted with each trusted key from any source of the data folder
/// (<see cref="ICatalogRevisionStore"/>): it must not go below the record of any currently trusted key, so
/// a key rotation cannot replay older catalogs. The record is written before the cache, only ever raised
/// (never above the current time), only from a valid or expired signature, and never deleted because the
/// cache is damaged; the record and the cache are read and written under an inter-process lock. A
/// signature-required source whose cache cannot be read now continues without it and relies on the record.
/// A cache that cannot be read now (including access denied, which Windows also reports for a file pending
/// deletion) is kept; only a cache whose content is invalid is discarded (variant V9).
/// Key retirement (owner decision 2026-12-08): the source declares which trusted key retires which
/// (<see cref="CatalogSourceConfiguration.Retirements"/>). A key is retired once the durable record of a key
/// that retires it exists (that key signed an accepted catalog of this data folder). A retired key's
/// signatures are refused (<see cref="CatalogFailureKind.SigningKeyRetired"/>), its record no longer limits
/// revisions, and a cached or session copy signed with it counts as unsigned, like a copy signed with a
/// removed key. The first catalog signed with the retiring key is held only to the records of keys it does
/// not retire, so it is accepted even below the retired key's record; its record is raised before the
/// document is accepted, and that write is what retires the old key. A retiring key's record that is
/// damaged or cannot be read still retires (fail closed; security review 2026-12-08, L2). Retirement is per
/// data folder and can happen in another launcher process at any time, so every load re-reads it under the
/// lock before anything else, and every returned trust (also <see cref="LoadedResult"/> and fallbacks)
/// checks again, lock-free, whether a retiring record is present now (M1).
/// </summary>
public sealed class CatalogService : ICatalogService, IDisposable
{
    private readonly CatalogSourceConfiguration _source;
    private readonly SecureHttpClient _http;
    private readonly ICatalogCache _cache;
    private readonly ILogger<CatalogService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly IReadOnlyList<CatalogSigningKey> _trustedKeys;
    private readonly ICatalogRevisionStore _revisions;
    private readonly IReadOnlyList<CatalogKeyRetirement> _retirements;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlySet<string> _retired = new HashSet<string>(StringComparer.Ordinal);
    private bool _cacheLoaded;
    private Accepted? _accepted;
    private Session? _current;
    private int _signatureVerifications;

    public CatalogService(
        CatalogSourceConfiguration source,
        SecureHttpClient http,
        ICatalogCache cache,
        ILogger<CatalogService> logger,
        TimeProvider timeProvider,
        ICatalogRevisionStore revisions)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(revisions);
        if (source.TrustsProductionKey && revisions is InMemoryCatalogRevisionStore)
        {
            // The production keys protect real installations: their rollback record must outlive the session.
            throw new ArgumentException("A source that trusts the production keys needs a durable revision store.", nameof(revisions));
        }

        _source = source;
        _http = http;
        _cache = cache;
        _logger = logger;
        _timeProvider = timeProvider;
        _trustedKeys = source.TrustedKeys;
        _retirements = source.Retirements;
        _revisions = revisions;
    }

    public CatalogSourceInfo Source => _source.Info;

    /// <summary>How many signature checks (hash and ECDSA) this service has made; for tests.</summary>
    internal int SignatureVerifications => Volatile.Read(ref _signatureVerifications);

    /// <summary>
    /// What the last <see cref="LoadAsync"/> of this session returned, with its trust re-evaluated
    /// at the current time (an expired signature no longer grants authority); reading it requests nothing.
    /// </summary>
    public CatalogLoadResult? LoadedResult =>
        Volatile.Read(ref _current) is { } current ? Current(current, _timeProvider.GetUtcNow()) : null;

    public async Task<CatalogLoadResult> LoadAsync(bool refresh, CancellationToken cancellationToken)
    {
        if (_source.CatalogUri is not { } catalogUri)
        {
            return CatalogLoadResult.NotConfigured;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = _current;
            if (refresh || current is null)
            {
                var result = await FetchAsync(catalogUri, cancellationToken).ConfigureAwait(false);

                // A result with a snapshot always shows the accepted document (a fallback shows the
                // previous one, which is still the accepted one), so its trust can be re-evaluated later.
                current = new Session(result, result.Snapshot is null ? null : _accepted);
                Volatile.Write(ref _current, current);
            }
            else
            {
                // Another window or process may have retired a key since (security review 2026-12-08, M1). A
                // failure leaves every retirable key retired in memory, so the result below fails closed.
                await RefreshRetirementAsync(cancellationToken).ConfigureAwait(false);
            }

            return Current(current, _timeProvider.GetUtcNow());
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    /// <summary>The detached signature's address: the catalog URL with <c>.sig</c> appended to its path.</summary>
    public static Uri SignatureUriFor(Uri catalogUri)
    {
        ArgumentNullException.ThrowIfNull(catalogUri);
        return new Uri(catalogUri.GetLeftPart(UriPartial.Path) + ".sig" + catalogUri.Query);
    }

    private bool ChecksSignatures => _source.Kind == CatalogSourceKind.Remote && _trustedKeys.Count > 0;

    private static string Hash(byte[] document) => Convert.ToHexStringLower(SHA256.HashData(document));

    private static EntityTagHeaderValue? ParseETag(string? text) =>
        text is { Length: > 0 and <= FileCatalogCache.MaxETagLength }
        && EntityTagHeaderValue.TryParse(text, out var etag)
            ? etag
            : null;

    private static string? ETagText(EntityTagHeaderValue? etag)
    {
        var text = etag?.ToString();
        return ParseETag(text) is null ? null : text;
    }

    private static CatalogFailureKind Map(TransferFailure failure) => failure switch
    {
        TransferFailure.Timeout => CatalogFailureKind.Timeout,
        TransferFailure.HttpStatus => CatalogFailureKind.HttpStatus,
        TransferFailure.RateLimited => CatalogFailureKind.RateLimited,
        TransferFailure.RedirectRejected => CatalogFailureKind.RedirectRejected,
        TransferFailure.TooLarge => CatalogFailureKind.TooLarge,
        _ => CatalogFailureKind.Network
    };

    private async Task<CatalogLoadResult> FetchAsync(Uri catalogUri, CancellationToken cancellationToken)
    {
        if (_cacheLoaded && !await RefreshRetirementAsync(cancellationToken).ConfigureAwait(false))
        {
            // The retirement state is re-read under the lock before anything else, also before a fallback, so
            // a copy signed with a key another process has retired since is never shown as signed (M1). It
            // could not be read: nothing is fetched, and the copy shown is rated with every retirable key
            // retired.
            return Fallback(_accepted, CatalogFailureKind.Storage, _timeProvider.GetUtcNow());
        }

        var (previous, storageFailed) = await LoadCacheOnceAsync(cancellationToken).ConfigureAwait(false);
        if (storageFailed)
        {
            // Nothing was deleted; the next load reads the cache and the revision record again.
            return CatalogLoadResult.Failed(CatalogFailureKind.Storage, _source.Info.Trust);
        }

        var fetch = await GetAsync(catalogUri, ParseETag(previous?.Entry.ETag), CatalogLimits.MaxDocumentBytes, cancellationToken)
            .ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();
        switch (fetch.Status)
        {
            case HttpFetchStatus.NotModified when previous is not null:
                return await AcceptUnchangedAsync(catalogUri, fetch.ETag, previous, now, cancellationToken).ConfigureAwait(false);

            case HttpFetchStatus.Ok when fetch.Body is { } body:
                return await AcceptDocumentAsync(catalogUri, body, fetch.ETag, previous, now, cancellationToken).ConfigureAwait(false);

            case HttpFetchStatus.Failed:
                return Fallback(previous, Map(fetch.Failure), now);

            default:
                _logger.LogWarning("The catalog server {Host} answered an unconditional request with 304", catalogUri.IdnHost);
                return Fallback(previous, CatalogFailureKind.HttpStatus, now);
        }
    }

    private async Task<CatalogLoadResult> AcceptUnchangedAsync(
        Uri catalogUri,
        EntityTagHeaderValue? etag,
        Accepted previous,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var entry = previous.Entry with { RetrievedAt = now, ETag = ETagText(etag) ?? previous.Entry.ETag };
        var validity = previous.Proof;
        if (ChecksSignatures)
        {
            var fetched = await GetSignatureAsync(catalogUri, cancellationToken).ConfigureAwait(false);
            if (fetched.Failure != TransferFailure.None)
            {
                return Fallback(previous, Map(fetched.Failure), now);
            }

            if (fetched.Signature is { } signature)
            {
                // The document is unchanged, but a re-signed signature can extend its validity.
                var verification = Verify(previous.Entry.Document, previous.Snapshot.Revision, signature, now);
                if (!verification.IsValid)
                {
                    return RejectSignature(catalogUri, verification.Status, previous, now);
                }

                if (IsRetired(verification.Signature!.KeyId))
                {
                    return RejectSignature(catalogUri, CatalogSignatureStatus.KeyRetired, previous, now);
                }

                entry = entry with { Signature = signature };
                validity = verification.Signature;
            }
        }

        var accepted = previous with { Entry = entry, Proof = validity };
        var committed = await CommitAsync(catalogUri, accepted, previous, newDocument: false, cancellationToken).ConfigureAwait(false);
        if (SupersedesPrevious(committed, previous))
        {
            return Superseded(previous, committed);
        }

        if (committed != CatalogFailureKind.None)
        {
            return Fallback(previous, committed, now);
        }

        _logger.LogInformation("The catalog from {Host} is unchanged", catalogUri.IdnHost);
        return CatalogLoadResult.Loaded(previous.Snapshot, now, TrustOf(accepted, now));
    }

    /// <summary>
    /// Fetches the detached signature. Only a 404 or 410 answer means the catalog has no signature;
    /// any other failure (network, timeout, other HTTP status, oversized, rejected redirect) is
    /// returned as a failure, because a signature that could not be read is not proof of absence.
    /// </summary>
    private async Task<SignatureFetch> GetSignatureAsync(Uri catalogUri, CancellationToken cancellationToken)
    {
        var fetch = await GetAsync(SignatureUriFor(catalogUri), null, CatalogSignatures.MaxDocumentBytes, cancellationToken)
            .ConfigureAwait(false);
        if (fetch is { Status: HttpFetchStatus.Ok, Body: { } body })
        {
            return new SignatureFetch(body, TransferFailure.None);
        }

        if (fetch is { Status: HttpFetchStatus.Failed, NotFound: true })
        {
            _logger.LogInformation("The catalog server {Host} has no catalog signature", catalogUri.IdnHost);
            return new SignatureFetch(null, TransferFailure.None);
        }

        var failure = fetch.Failure == TransferFailure.None ? TransferFailure.HttpStatus : fetch.Failure;
        _logger.LogWarning("The catalog signature from {Host} could not be read: {Failure}", catalogUri.IdnHost, failure);
        return new SignatureFetch(null, failure);
    }

    /// <summary>
    /// Verifies a signature completely. The result carries a proof (<see cref="VerifiedCatalogSignature"/>)
    /// only when the signature was made with a trusted key for this document and is valid or expired, so
    /// trust can later be re-evaluated from the clock alone. A signature that is not yet valid (issued in
    /// the future, or with an empty or over-long period) carries none: it proves nothing now, so it can
    /// neither seed nor raise a revision record (security review 2026-12-07 follow-up: a cached copy signed
    /// far in the future would otherwise have raised the record above every genuine later revision).
    /// </summary>
    private CatalogSignatureVerification Verify(byte[] document, long revision, byte[] signature, DateTimeOffset now)
    {
        Interlocked.Increment(ref _signatureVerifications);
        return CatalogSignatures.Verify(document, revision, signature, _trustedKeys, now);
    }

    /// <summary>A loaded result with the trust of its accepted document at <paramref name="now"/>.</summary>
    private CatalogLoadResult Current(Session session, DateTimeOffset now) =>
        session.Accepted is { } accepted && TrustOf(accepted, now) is var trust && trust != session.Result.Trust
            ? session.Result.WithTrust(trust)
            : session.Result;

    /// <summary>
    /// The trust of an accepted document at <paramref name="now"/>. Its signature was proven when it
    /// was accepted (<see cref="Accepted.Proof"/>), and the trusted keys never change for this
    /// service, so only the proof's validity period is compared with <paramref name="now"/>, and whether its
    /// key has been retired since: <see cref="RetiredOnDisk"/> checks that again on every call, without the
    /// lock, so a result returned by <see cref="LoadedResult"/> (install gates) or by a fallback never stays
    /// signed after another process retired the key (security review 2026-12-08, M1).
    /// </summary>
    private CatalogTrust TrustOf(Accepted accepted, DateTimeOffset now) =>
        _source.Kind == CatalogSourceKind.DevelopmentFixture ? CatalogTrust.DevelopmentFixture
        : ChecksSignatures && IsSigned(accepted) && !RetiredOnDisk(accepted.Proof!.KeyId) && accepted.Proof.IsCurrentAt(now)
            ? CatalogTrust.Signed
            : CatalogTrust.Unsigned;

    /// <summary>
    /// Whether the record of a key that retires <paramref name="keyId"/> is present now (valid or damaged: a
    /// damaged record never un-retires a key). Cheap: one attribute probe per retiring key, none for a key
    /// nothing retires. Lock-free, which is safe because records are replaced by an atomic rename, only raised,
    /// and never removed by the launcher. Fails closed: a record whose presence cannot be determined counts as
    /// present.
    /// </summary>
    private bool RetiredOnDisk(string keyId)
    {
        foreach (var retirement in _retirements)
        {
            if (!string.Equals(retirement.RetiredKeyId, keyId, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                if (_revisions.Exists(retirement.RetiringKeyId))
                {
                    return true;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether <paramref name="accepted"/> counts as signed: its signature was proven with a trusted key, and
    /// that key was not retired when this service last read the revision records (under the lock).
    /// </summary>
    private bool IsSigned(Accepted accepted) => accepted.Proof is { } proof && !IsRetired(proof.KeyId);

    /// <summary>Whether <paramref name="keyId"/> was retired at the last read of the revision records.</summary>
    private bool IsRetired(string keyId) => Volatile.Read(ref _retired).Contains(keyId);

    /// <summary>Whether a catalog signed with <paramref name="retiringKeyId"/> retires <paramref name="keyId"/>.</summary>
    private bool Retires(string retiringKeyId, string keyId) =>
        _retirements.Any(retirement =>
            string.Equals(retirement.RetiringKeyId, retiringKeyId, StringComparison.Ordinal)
            && string.Equals(retirement.RetiredKeyId, keyId, StringComparison.Ordinal));

    private CatalogLoadResult RejectSignature(Uri catalogUri, CatalogSignatureStatus status, Accepted? previous, DateTimeOffset now)
    {
        _logger.LogWarning("Rejected the catalog from {Host}: its signature is {Status}", catalogUri.IdnHost, status);
        return Fallback(
            previous,
            status == CatalogSignatureStatus.KeyRetired ? CatalogFailureKind.SigningKeyRetired : CatalogFailureKind.SignatureInvalid,
            now);
    }

    private async Task<HttpFetchResult> GetAsync(
        Uri uri,
        EntityTagHeaderValue? ifNoneMatch,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var total = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        total.CancelAfter(_http.Options.CatalogTotalTimeout);
        try
        {
            return await _http
                .GetBytesAsync(uri, ifNoneMatch, maxBytes, total.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Loading the catalog from {Host} exceeded {Limit}",
                uri.IdnHost,
                _http.Options.CatalogTotalTimeout);
            return new HttpFetchResult(HttpFetchStatus.Failed, null, null, TransferFailure.Timeout);
        }
    }

    private async Task<CatalogLoadResult> AcceptDocumentAsync(
        Uri catalogUri,
        byte[] body,
        EntityTagHeaderValue? etag,
        Accepted? previous,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!CatalogDocumentReader.TryRead(body, out var snapshot, out var error))
        {
            _logger.LogWarning("The catalog from {Host} is invalid: {Reason}", catalogUri.IdnHost, error!.Message);
            return Fallback(previous, CatalogFailureKind.InvalidDocument, now);
        }

        var sha256 = Hash(body);

        // The signature is settled before the rollback check, so that an unsigned document can never
        // set the revision limit a signed document is held to (see RollbackLimitApplies).
        byte[]? signature = null;
        VerifiedCatalogSignature? validity = null;
        if (ChecksSignatures)
        {
            var fetched = await GetSignatureAsync(catalogUri, cancellationToken).ConfigureAwait(false);
            if (fetched.Failure != TransferFailure.None)
            {
                return Fallback(previous, Map(fetched.Failure), now);
            }

            signature = fetched.Signature;
            if (signature is null && previous is { Entry.Signature: { } kept } && IsSigned(previous))
            {
                if (previous.Entry.Sha256 != sha256)
                {
                    _logger.LogWarning(
                        "Rejected the catalog from {Host}: this source was signed before and the new document is not",
                        catalogUri.IdnHost);
                    return Fallback(previous, CatalogFailureKind.SignatureRequired, now);
                }

                // The same document again: its accepted signature still applies.
                signature = kept;
            }

            if (signature is not null)
            {
                var verification = Verify(body, snapshot!.Revision, signature, now);
                if (!verification.IsValid)
                {
                    return RejectSignature(catalogUri, verification.Status, previous, now);
                }

                if (IsRetired(verification.Signature!.KeyId))
                {
                    // Known retired already; the commit below checks it again against the records.
                    return RejectSignature(catalogUri, CatalogSignatureStatus.KeyRetired, previous, now);
                }

                validity = verification.Signature;
            }
        }

        if (signature is null && _source.RequiresSignature)
        {
            _logger.LogWarning("Rejected the catalog from {Host}: this source requires a signature and none was provided", catalogUri.IdnHost);
            return Fallback(previous, CatalogFailureKind.SignatureRequired, now);
        }

        if (previous is not null
            && RollbackLimitApplies(previous, signature is null ? null : validity)
            && (snapshot!.Revision < previous.Snapshot.Revision
                || (snapshot.Revision == previous.Snapshot.Revision && sha256 != previous.Entry.Sha256)))
        {
            _logger.LogWarning(
                "Rejected the catalog from {Host}: revision {Revision} does not supersede accepted revision {AcceptedRevision}",
                catalogUri.IdnHost,
                snapshot.Revision,
                previous.Snapshot.Revision);
            return Fallback(previous, CatalogFailureKind.Rollback, now);
        }

        // A signature is present here only when it was verified as valid with a trusted key above.
        var accepted = new Accepted(
            new CatalogCacheEntry(body, sha256, snapshot!.Revision, ETagText(etag), now, signature),
            snapshot,
            signature is null ? null : validity);
        var committed = await CommitAsync(catalogUri, accepted, previous, newDocument: true, cancellationToken).ConfigureAwait(false);
        if (SupersedesPrevious(committed, previous))
        {
            return Superseded(previous, committed);
        }

        if (committed != CatalogFailureKind.None)
        {
            return Fallback(previous, committed, now);
        }

        var trust = TrustOf(accepted, now);
        _logger.LogInformation(
            "Loaded catalog revision {Revision} from {Host} with {ModCount} mods ({Trust})",
            snapshot.Revision,
            catalogUri.IdnHost,
            snapshot.Mods.Count,
            trust);
        return CatalogLoadResult.Loaded(snapshot, now, trust);
    }

    /// <summary>
    /// Whether <paramref name="previous"/>'s revision limits a new document whose proven signature is
    /// <paramref name="proof"/> (null: unsigned). An unsigned document is held to any accepted revision. A
    /// signed document is held only to a previously signed one, that is one whose signature verifies with
    /// a currently trusted key that is not retired (<see cref="IsSigned"/>): an unsigned document, or one
    /// whose signature no longer verifies, grants nothing, so its revision must not block a later genuine
    /// signed catalog (an unsigned revision 9007199254740991, or one signed with a since-removed key, would
    /// otherwise lock the source forever). A document signed with a key that retires the previous one's
    /// key is not held to it either: accepting it retires that key.
    /// </summary>
    private bool RollbackLimitApplies(Accepted previous, VerifiedCatalogSignature? proof) =>
        proof is null
        || (IsSigned(previous) && !Retires(proof.KeyId, previous.Proof!.KeyId));

    /// <summary>
    /// Whether a commit failure shows that <paramref name="previous"/> itself no longer counts as the newest
    /// signed catalog: the record refused the commit as a rollback (so it is at least as new as the previous
    /// copy too), or as signed with a retired key while the previous copy's key is retired as well.
    /// </summary>
    private bool SupersedesPrevious(CatalogFailureKind committed, Accepted? previous) =>
        committed == CatalogFailureKind.Rollback
        || (committed == CatalogFailureKind.SigningKeyRetired
            && (previous is null || (previous.Proof is { } proof && IsRetired(proof.KeyId))));

    private CatalogLoadResult Fallback(Accepted? previous, CatalogFailureKind failure, DateTimeOffset now) =>
        previous is null
            ? CatalogLoadResult.Failed(failure, _source.Info.Trust)
            : CatalogLoadResult.CachedAfterFailure(previous.Snapshot, previous.Entry.RetrievedAt, failure, TrustOf(previous, now));

    /// <summary>
    /// The revision records refused a document while committing it (<paramref name="failure"/>): another
    /// source or launcher window (or another trusted key) has already accepted a newer signed catalog, or a
    /// catalog signed with a key that retires the previous copy's key. The previous copy is then no longer
    /// the newest signed catalog: it is still shown, but without installation authority, and it stops
    /// being the accepted document, so the next load reads the cache (which that newer catalog may have
    /// replaced) and checks it against the records again.
    /// </summary>
    private CatalogLoadResult Superseded(Accepted? previous, CatalogFailureKind failure)
    {
        _accepted = null;
        _cacheLoaded = false;
        return previous is null
            ? CatalogLoadResult.Failed(failure, _source.Info.Trust)
            : CatalogLoadResult.CachedAfterFailure(
                previous.Snapshot,
                previous.Entry.RetrievedAt,
                failure,
                _source.Kind == CatalogSourceKind.DevelopmentFixture ? CatalogTrust.DevelopmentFixture : CatalogTrust.Unsigned);
    }

    /// <summary>
    /// Reads the cache once per service, under the inter-process lock. A cache that cannot be read now
    /// (<see cref="IOException"/>) is kept and read again by the next load; for a signature-required
    /// source this load continues without it, otherwise <c>StorageFailed</c> asks the caller to fail this
    /// load. Only a cache whose content is invalid is discarded. A signed
    /// copy seeds its key's revision record when that record is missing or lower (a cache written by a
    /// build without records), and is not used when the record already holds a higher revision or the
    /// same revision with other content.
    /// </summary>
    private async Task<(Accepted? Previous, bool StorageFailed)> LoadCacheOnceAsync(CancellationToken cancellationToken)
    {
        if (_cacheLoaded)
        {
            return (_accepted, false);
        }

        var held = await LockAsync(cancellationToken).ConfigureAwait(false);
        if (held is null)
        {
            return (null, true);
        }

        using (held)
        {
            // The retirement state first, under the lock, before anything is used or a fallback is returned.
            var retirement = ReadRetiredKeys();
            if (!retirement.Readable)
            {
                return (null, true);
            }

            CatalogCacheEntry? entry;
            try
            {
                entry = _cache.Read();
            }
            catch (IOException exception) when (_source.RequiresSignature)
            {
                // Every document of this source is signed and held to the revision record, so the copy is
                // not needed for rollback protection: this load continues without an offline copy, and the
                // next one reads it again (unless this one accepts a newer document first).
                _logger.LogWarning(
                    "The cached catalog could not be read now; it is kept, this load continues without it and relies on the signed-revision record: {Error}",
                    ExceptionSummary.Describe(exception));
                return (null, false);
            }
            catch (IOException exception)
            {
                // An unsigned document is held only to the cached revision, so this load fails instead.
                _logger.LogWarning(
                    "The cached catalog could not be read now; it is kept and read again by the next load: {Error}",
                    ExceptionSummary.Describe(exception));
                return (null, true);
            }
            catch (UnauthorizedAccessException exception) when (_source.RequiresSignature)
            {
                // Access denied can be transient (Windows reports it for a file pending deletion, for example
                // while a scanner holds it), like an IOException: kept, and read again later (variant V9).
                _logger.LogWarning(
                    "The cached catalog could not be read now; it is kept, this load continues without it and relies on the signed-revision record: {Error}",
                    ExceptionSummary.Describe(exception));
                return (null, false);
            }
            catch (UnauthorizedAccessException exception)
            {
                _logger.LogWarning(
                    "The cached catalog could not be read now; it is kept and read again by the next load: {Error}",
                    ExceptionSummary.Describe(exception));
                return (null, true);
            }
            catch (InvalidDataException exception)
            {
                _logger.LogWarning(
                    "The cached catalog could not be read and will be discarded: {Error}",
                    ExceptionSummary.Describe(exception));
                DeleteCache();
                _cacheLoaded = true;
                return (null, false);
            }

            if (entry is null)
            {
                _cacheLoaded = true;
                return (null, false);
            }

            if (Hash(entry.Document) != entry.Sha256
                || !CatalogDocumentReader.TryRead(entry.Document, out var snapshot, out _)
                || snapshot!.Revision != entry.Revision)
            {
                _logger.LogWarning("The cached catalog is invalid and will be discarded");
                DeleteCache();
                _cacheLoaded = true;
                return (null, false);
            }

            VerifiedCatalogSignature? validity = null;
            if (ChecksSignatures && entry.Signature is { } stored)
            {
                var verification = Verify(entry.Document, entry.Revision, stored, _timeProvider.GetUtcNow());
                if (verification.Signature is { } verified)
                {
                    if (retirement.Retired.Contains(verified.KeyId))
                    {
                        // Signed with a key that a later accepted catalog has retired: like a removed key, the
                        // stored signature grants nothing and sets no limit, so the copy counts as unsigned.
                        _logger.LogWarning(
                            "The cached catalog's signature is {Status}; the copy is treated as unsigned",
                            CatalogSignatureStatus.KeyRetired);
                        entry = entry with { Signature = null };
                    }
                    else
                    {
                        // Made with a trusted key for this document: a genuine signed rollback limit, even when
                        // it has expired (it then grants no authority, see TrustOf).
                        validity = verified;
                    }
                }
                else
                {
                    // Malformed, an unknown (for example since removed) key, a wrong signature, one for
                    // another document, a revision above its issue time, or not yet valid: the stored
                    // signature proves nothing, so the copy counts as unsigned.
                    _logger.LogWarning("The cached catalog's signature is {Status}; the copy is treated as unsigned", verification.Status);
                    entry = entry with { Signature = null };
                }
            }

            if (_source.RequiresSignature && validity is null)
            {
                // An unsigned copy (for example one cached before this source required signatures, or one
                // whose signing key is no longer trusted or retired) is neither shown nor used as a rollback
                // limit for a source that must be signed.
                _logger.LogWarning("The cached catalog is unsigned, but its source requires a signature; it will be discarded");
                DeleteCache();
                _cacheLoaded = true;
                return (null, false);
            }

            if (validity is { } signed)
            {
                // The cached copy itself: a signed cached copy of this key bounds the repair of its damaged record (L1).
                var recorded = RaiseRecord(signed.KeyId, entry.Revision, entry.Sha256, signed.IssuedAt, boundedByCache: true);
                if (recorded == CatalogFailureKind.Storage)
                {
                    return (null, true);
                }

                if (recorded != CatalogFailureKind.None)
                {
                    // Another source or launcher window already accepted a newer signed catalog (with this or
                    // another trusted key), or the revision lies in the future: this copy is not used. It is
                    // not deleted (the next accepted document replaces it).
                    _logger.LogWarning(
                        "The cached catalog revision {Revision} is not used: {Reason}",
                        entry.Revision,
                        recorded);
                    _cacheLoaded = true;
                    return (null, false);
                }
            }

            _accepted = new Accepted(entry, snapshot, validity);
            _cacheLoaded = true;
            return (_accepted, false);
        }
    }

    /// <summary>
    /// Makes <paramref name="accepted"/> the accepted document. Under the inter-process lock, a document
    /// signed with a trusted key is first checked against and recorded in its key's revision record;
    /// only then is the cache written. <see cref="CatalogFailureKind.Rollback"/>: the record holds a higher
    /// revision, or the same revision with other content. <see cref="CatalogFailureKind.SignatureRequired"/>:
    /// a <paramref name="newDocument"/> without a signature, for a source that checks signatures, while a
    /// key it trusts already has a revision record (it signed a catalog of this data folder before, from
    /// any URL). <see cref="CatalogFailureKind.Storage"/>: the lock, or a record, could not be read or
    /// written; nothing was accepted. <see cref="CatalogFailureKind.SigningKeyRetired"/>: the document's key is
    /// retired. A cache that cannot be written only loses the offline copy. A document signed with a key
    /// that retires another is recorded (which retires that key) before it is accepted and cached, so a
    /// crash in between leaves the old key retired and the cached copy signed with it unused; the next
    /// load discards that copy and accepts the retiring catalog again against its own record.
    /// </summary>
    private async Task<CatalogFailureKind> CommitAsync(
        Uri catalogUri,
        Accepted accepted,
        Accepted? previous,
        bool newDocument,
        CancellationToken cancellationToken)
    {
        var held = await LockAsync(cancellationToken).ConfigureAwait(false);
        if (held is null)
        {
            return CatalogFailureKind.Storage;
        }

        using (held)
        {
            if (accepted.Proof is null && newDocument && ChecksSignatures)
            {
                var signedBefore = SignedBefore();
                if (signedBefore != CatalogFailureKind.None)
                {
                    if (signedBefore == CatalogFailureKind.SignatureRequired)
                    {
                        _logger.LogWarning(
                            "Rejected the catalog from {Host}: a trusted key has signed a catalog before and the new document is not signed",
                            catalogUri.IdnHost);
                    }

                    return signedBefore;
                }
            }

            if (accepted.Proof is { } signed)
            {
                var recorded = RaiseRecord(
                    signed.KeyId,
                    accepted.Entry.Revision,
                    accepted.Entry.Sha256,
                    signed.IssuedAt,
                    boundedByCache: HeldBackBy(previous, signed));
                if (recorded == CatalogFailureKind.Rollback)
                {
                    _logger.LogWarning(
                        "Rejected the catalog from {Host}: revision {Revision} does not supersede the newest signed catalog accepted with a trusted key",
                        catalogUri.IdnHost,
                        accepted.Entry.Revision);
                }
                else if (recorded == CatalogFailureKind.SigningKeyRetired)
                {
                    _logger.LogWarning(
                        "Rejected the catalog from {Host}: its signature is {Status}",
                        catalogUri.IdnHost,
                        CatalogSignatureStatus.KeyRetired);
                }

                if (recorded != CatalogFailureKind.None)
                {
                    return recorded;
                }
            }

            _accepted = accepted;
            _cacheLoaded = true;
            try
            {
                _cache.Write(accepted.Entry);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The catalog stays usable for this session; only the offline copy is missing.
                _logger.LogWarning("The catalog could not be cached: {Error}", ExceptionSummary.Describe(exception));
            }

            return CatalogFailureKind.None;
        }
    }

    /// <summary>
    /// Checks a signed document against the revision records of every currently trusted key and raises
    /// its own key's record to it when it is newer. A document is a rollback when any of those records
    /// holds a higher revision, or the same revision with other content: after a key rotation, a document
    /// signed with the old key cannot go below what the new key has already published, nor the other way
    /// round. A revision above the current time (Unix seconds plus the allowed clock skew) is never
    /// recorded (<see cref="CatalogFailureKind.SignatureInvalid"/>): no valid signature can carry one, and
    /// a genuine later catalog could never exceed it. The record is never lowered or removed. A record that
    /// cannot be read, or is damaged, is not replaced: signed documents are refused
    /// (<see cref="CatalogFailureKind.Storage"/>) rather than risk a rollback, until it is repaired.
    /// Retirement: a document signed with a retired key is refused
    /// (<see cref="CatalogFailureKind.SigningKeyRetired"/>); the records of retired keys, and of the keys
    /// this document's key retires, set no limit and are not read. Writing the record of a retiring key
    /// retires its keys (security review 2026-12-08, L2). It is replaced by a valid document signed with that key
    /// only when the repair is bounded (follow-up review, L1), because the damaged record's revision is lost and
    /// an unbounded repair would let a network attacker replay the oldest unexpired catalog of that key and make
    /// it the new floor. Bounded means either <paramref name="boundedByCache"/> (this load read a signed cached
    /// copy of the same key, which holds the document back to at least that copy's revision, or the document is
    /// that cached copy), or a signature issued no earlier than the damaged record file was last written, minus the
    /// allowed clock skew (<paramref name="issuedAt"/>; so it was signed after the lost revision was recorded).
    /// Otherwise the record stays damaged and unrepaired, and the document is refused
    /// (<see cref="CatalogFailureKind.Storage"/>). A repaired record may still be lower than the lost one: the
    /// floor then is the cached copy, or a catalog signed after the record was last written, never an older one.
    /// The alternative, a manual repair, would un-retire the old key until a retiring catalog is loaded again.
    /// </summary>
    private CatalogFailureKind RaiseRecord(string keyId, long revision, string sha256, DateTimeOffset issuedAt, bool boundedByCache)
    {
        var latest = (_timeProvider.GetUtcNow() + CatalogSignatures.AllowedClockSkew).ToUnixTimeSeconds();
        if (revision > latest)
        {
            _logger.LogWarning(
                "The signed catalog revision {Revision} lies in the future and is not recorded",
                revision);
            return CatalogFailureKind.SignatureInvalid;
        }

        var retirement = ReadRetiredKeys();
        var retired = retirement.Retired;
        if (retired.Contains(keyId))
        {
            // Also when another retiring record could not be read: this key is refused either way.
            return CatalogFailureKind.SigningKeyRetired;
        }

        if (!retirement.Readable)
        {
            return CatalogFailureKind.Storage;
        }

        CatalogRevisionRecord? own = null;
        foreach (var trustedKeyId in _trustedKeys.Select(key => key.KeyId).Append(keyId).Distinct(StringComparer.Ordinal))
        {
            // A retired key's record limits nothing, like the record of a removed key.
            var limits = !retired.Contains(trustedKeyId) && !Retires(keyId, trustedKeyId);
            var isOwn = string.Equals(trustedKeyId, keyId, StringComparison.Ordinal);
            if (!limits && !isOwn)
            {
                continue;
            }

            var record = ReadRecord(trustedKeyId, out var state, out var damagedWrittenAt);
            if (state == RecordState.Damaged && isOwn && IsRetiringKey(keyId))
            {
                // L2: a retiring key's damaged record keeps its keys retired. L1: this verified document replaces it
                // only when it is provably not older than the lost record.
                var signedAfterRecord = damagedWrittenAt is { } writtenAt
                    && issuedAt >= writtenAt - CatalogSignatures.AllowedClockSkew;
                if (!boundedByCache && !signedAfterRecord)
                {
                    _logger.LogWarning(
                        "The damaged catalog revision record of signing key {KeyId} is not replaced by catalog revision {Revision}: it was signed before the record was last written and no signed cached copy of that key holds it back, so it could be older than the lost record",
                        keyId,
                        revision);
                    return CatalogFailureKind.Storage;
                }

                _logger.LogWarning(
                    "The damaged catalog revision record of signing key {KeyId} is replaced by this verified catalog's revision {Revision}",
                    keyId,
                    revision);
                record = null;
            }
            else if (state is RecordState.Damaged or RecordState.Unreadable)
            {
                return CatalogFailureKind.Storage;
            }

            if (limits
                && record is not null
                && (revision < record.Revision || (revision == record.Revision && sha256 != record.Sha256)))
            {
                return CatalogFailureKind.Rollback;
            }

            if (string.Equals(trustedKeyId, keyId, StringComparison.Ordinal))
            {
                own = record;
            }
        }

        if (own is null || revision > own.Revision)
        {
            try
            {
                _revisions.Write(new CatalogRevisionRecord(keyId, revision, sha256));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(
                    "The catalog revision record of signing key {KeyId} could not be written: {Error}",
                    keyId,
                    ExceptionSummary.Describe(exception));
                return CatalogFailureKind.Storage;
            }
        }

        // This key's record now exists, so every key it retires is retired from here on.
        var newlyRetired = _retirements
            .Where(retirement => string.Equals(retirement.RetiringKeyId, keyId, StringComparison.Ordinal))
            .Select(retirement => retirement.RetiredKeyId)
            .Where(id => !retired.Contains(id))
            .ToArray();
        if (newlyRetired.Length > 0)
        {
            _logger.LogWarning(
                "A catalog signed with key {KeyId} was accepted; this launcher now refuses the retired signing key {RetiredKeyIds}",
                keyId,
                string.Join(", ", newlyRetired));
            Volatile.Write(ref _retired, retired.Union(newlyRetired, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal));
        }

        return CatalogFailureKind.None;
    }

    /// <summary>
    /// The keys that are retired now: those retired by a key whose revision record is present, valid or
    /// damaged (security review 2026-12-08, L2: a damaged record never un-retires a key), or cannot be read
    /// (fail closed). Also remembers them for <see cref="IsRetired"/>. <c>Readable</c> is false when a retiring
    /// key's record could not be read: a storage failure, nothing is accepted. Called under the lock.
    /// </summary>
    private RetirementState ReadRetiredKeys()
    {
        var retired = new HashSet<string>(StringComparer.Ordinal);
        var readable = true;
        foreach (var retiringKeyId in _retirements.Select(retirement => retirement.RetiringKeyId).Distinct(StringComparer.Ordinal))
        {
            ReadRecord(retiringKeyId, out var state);
            if (state == RecordState.Unreadable)
            {
                readable = false;
            }

            if (state != RecordState.Absent)
            {
                retired.UnionWith(RetiredBy(retiringKeyId));
            }
        }

        Volatile.Write(ref _retired, retired);
        return new RetirementState(retired, readable);
    }

    /// <summary>
    /// Re-reads the retirement state under the lock (security review 2026-12-08, M1). When the lock cannot be
    /// taken or a retiring record cannot be read, every retirable key is treated as retired in memory (fail
    /// closed) and false is returned.
    /// </summary>
    private async Task<bool> RefreshRetirementAsync(CancellationToken cancellationToken)
    {
        if (_retirements.Count == 0)
        {
            return true;
        }

        var held = await LockAsync(cancellationToken).ConfigureAwait(false);
        if (held is null)
        {
            Volatile.Write(ref _retired, _retirements.Select(retirement => retirement.RetiredKeyId).ToHashSet(StringComparer.Ordinal));
            return false;
        }

        using (held)
        {
            return ReadRetiredKeys().Readable;
        }
    }

    private IEnumerable<string> RetiredBy(string retiringKeyId) =>
        _retirements
            .Where(retirement => string.Equals(retirement.RetiringKeyId, retiringKeyId, StringComparison.Ordinal))
            .Select(retirement => retirement.RetiredKeyId);

    /// <summary>
    /// Whether <paramref name="previous"/> (the copy this load read from the cache, or the document this session
    /// accepted and cached) is signed with <paramref name="proof"/>'s key and still counts as signed: the document
    /// was then held to at least <paramref name="previous"/>'s revision (the rollback check in
    /// <see cref="AcceptDocumentAsync"/>, or it is that very document after a 304).
    /// </summary>
    private bool HeldBackBy(Accepted? previous, VerifiedCatalogSignature proof) =>
        previous is { Proof: { } kept }
        && IsSigned(previous)
        && string.Equals(kept.KeyId, proof.KeyId, StringComparison.Ordinal);

    private bool IsRetiringKey(string keyId) =>
        _retirements.Any(retirement => string.Equals(retirement.RetiringKeyId, keyId, StringComparison.Ordinal));

    /// <summary>
    /// Whether any currently trusted key has a revision record (it signed a catalog of this data folder
    /// before): <see cref="CatalogFailureKind.SignatureRequired"/>, <see cref="CatalogFailureKind.Storage"/>
    /// when a record cannot be read, otherwise <see cref="CatalogFailureKind.None"/>. Called under the lock.
    /// </summary>
    private CatalogFailureKind SignedBefore()
    {
        foreach (var key in _trustedKeys)
        {
            var record = ReadRecord(key.KeyId, out var state);
            if (state is RecordState.Damaged or RecordState.Unreadable)
            {
                return CatalogFailureKind.Storage;
            }

            if (record is not null)
            {
                return CatalogFailureKind.SignatureRequired;
            }
        }

        return CatalogFailureKind.None;
    }

    /// <summary>Reads one key's revision record; <paramref name="state"/> tells absent, valid, damaged or unreadable.</summary>
    private CatalogRevisionRecord? ReadRecord(string keyId, out RecordState state) => ReadRecord(keyId, out state, out _);

    /// <summary>
    /// Reads one key's revision record. <paramref name="damagedWrittenAt"/>: for a damaged record, when its file was
    /// last written, if the store knows (<see cref="DamagedCatalogRevisionRecord"/>); otherwise null.
    /// </summary>
    private CatalogRevisionRecord? ReadRecord(string keyId, out RecordState state, out DateTimeOffset? damagedWrittenAt)
    {
        damagedWrittenAt = null;
        try
        {
            var record = _revisions.Read(keyId);
            state = record is null ? RecordState.Absent : RecordState.Valid;
            return record;
        }
        catch (InvalidDataException exception)
        {
            damagedWrittenAt = DamagedCatalogRevisionRecord.LastWriteTimeOf(exception);
            if (IsRetiringKey(keyId))
            {
                _logger.LogError(
                    "The catalog revision record of signing key {KeyId} in catalog\\signed-revisions is damaged; the signing keys it retires stay retired, and a valid catalog signed with that key replaces the record only when it is provably not older than the record (signed after the record was last written, or held back by a signed cached copy of that key). Keep this record: moving it aside would accept the retired keys again: {Error}",
                    keyId,
                    ExceptionSummary.Describe(exception));
            }
            else
            {
                _logger.LogError(
                    "The catalog revision record of signing key {KeyId} in catalog\\signed-revisions is damaged and needs repair; no signed catalog is accepted until it is repaired or that one record file is moved aside: {Error}",
                    keyId,
                    ExceptionSummary.Describe(exception));
            }

            state = RecordState.Damaged;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (IsRetiringKey(keyId))
            {
                _logger.LogError(
                    "The catalog revision record of signing key {KeyId} in catalog\\signed-revisions could not be read; the signing keys it retires stay retired and no signed catalog is accepted until it can be read. If a folder is in the record's place, remove that folder; otherwise fix the record file's permissions. The record may be moved aside once Cryostation has shown a catalog signed with that key: the cached copy of that catalog re-creates the record and keeps the retired keys retired. Before that, moving it aside would accept the retired keys again: {Error}",
                    keyId,
                    ExceptionSummary.Describe(exception));
            }
            else
            {
                _logger.LogError(
                    "The catalog revision record of signing key {KeyId} in catalog\\signed-revisions could not be read; no signed catalog is accepted until it can be read, and if this persists that record file needs repair: {Error}",
                    keyId,
                    ExceptionSummary.Describe(exception));
            }

            state = RecordState.Unreadable;
        }

        return null;
    }

    /// <summary>The inter-process catalog lock, or <see langword="null"/> when it cannot be taken now.</summary>
    private async Task<IDisposable?> LockAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _revisions.AcquireLockAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(
                "The catalog lock could not be taken, so the catalog records were not read or changed; if this persists the lock file in the catalog data folder needs repair: {Error}",
                ExceptionSummary.Describe(exception));
            return null;
        }
    }

    private void DeleteCache()
    {
        try
        {
            _cache.Delete();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The cached catalog could not be deleted: {Error}", ExceptionSummary.Describe(exception));
        }
    }

    /// <summary>
    /// An accepted document. <see cref="Proof"/>: its proven signature, present only when that signature
    /// was verified with a trusted key for this document, valid or expired. Only such a document whose key
    /// is not retired (<see cref="IsSigned"/>) sets the revision limit for signed ones.
    /// Invariant: the <c>Entry.Document</c> and <c>Entry.Signature</c> byte arrays are never mutated after
    /// acceptance, because the stored <see cref="Proof"/> was verified for exactly those bytes and
    /// stays bound to them.
    /// </summary>
    private sealed record Accepted(CatalogCacheEntry Entry, CatalogSnapshot Snapshot, VerifiedCatalogSignature? Proof);

    /// <summary>A load result and the accepted document it shows (null when it shows none).</summary>
    private sealed record Session(CatalogLoadResult Result, Accepted? Accepted);

    private enum RecordState
    {
        Absent,
        Valid,
        Damaged,
        Unreadable
    }

    /// <summary>The retired keys at a read of the records, and whether every retiring key's record could be read.</summary>
    private readonly record struct RetirementState(IReadOnlySet<string> Retired, bool Readable);

    /// <summary>A fetched signature, none (404/410: <see cref="Signature"/> null, no failure), or a failure.</summary>
    private readonly record struct SignatureFetch(byte[]? Signature, TransferFailure Failure);
}
