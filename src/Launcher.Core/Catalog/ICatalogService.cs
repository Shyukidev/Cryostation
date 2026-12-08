namespace Launcher.Core.Catalog;

/// <summary>
/// How much a catalog is trusted. <see cref="Signed"/> means a trusted key signed this exact
/// document and revision for the current time; it authenticates the publisher's key, not the
/// safety of every package. Only <see cref="Signed"/> grants installation authority.
/// </summary>
public enum CatalogTrust
{
    Unsigned,
    DevelopmentFixture,
    Signed
}

public static class CatalogTrustExtensions
{
    public static bool GrantsInstallAuthority(this CatalogTrust trust) =>
        trust == CatalogTrust.Signed;
}

public enum CatalogSourceKind
{
    NotConfigured,
    Remote,
    DevelopmentFixture
}

/// <summary>The configured catalog source; only the host is exposed, never the full URL.</summary>
public sealed record CatalogSourceInfo(CatalogSourceKind Kind, string? Host)
{
    public static CatalogSourceInfo NotConfigured { get; } = new(CatalogSourceKind.NotConfigured, null);

    public CatalogTrust Trust =>
        Kind == CatalogSourceKind.DevelopmentFixture ? CatalogTrust.DevelopmentFixture : CatalogTrust.Unsigned;
}

public enum CatalogLoadStatus
{
    NotConfigured,
    Loaded,
    CachedAfterFailure,
    Failed
}

public enum CatalogFailureKind
{
    None,
    Network,
    Timeout,
    HttpStatus,
    RateLimited,
    RedirectRejected,
    TooLarge,
    InvalidDocument,
    Rollback,
    /// <summary>The catalog has a signature that is malformed, unknown, wrong, or outside its validity period.</summary>
    SignatureInvalid,
    /// <summary>This source was signed before and the new document has no usable signature.</summary>
    SignatureRequired,
    /// <summary>
    /// The launcher's own catalog records (the cached copy, the signed-revision record or the lock that
    /// guards them) could not be read or written now; nothing was deleted and the next load tries again.
    /// </summary>
    Storage,
    /// <summary>
    /// The catalog is signed with a key that this launcher has retired: it has already accepted a catalog
    /// signed with a key that replaces it (the owner's backup key retires the production key), so it
    /// refuses the retired key from then on.
    /// </summary>
    SigningKeyRetired
}

/// <summary>
/// The outcome of a catalog load. Only the factories below create one and its properties are read-only,
/// so a caller cannot copy a result with a different <see cref="Trust"/> (for example turn an unsigned
/// document into a signed one). The catalog service re-rates trust through <see cref="WithTrust"/>.
/// </summary>
public sealed record CatalogLoadResult
{
    private CatalogLoadResult(
        CatalogLoadStatus status,
        CatalogSnapshot? snapshot,
        CatalogFailureKind failure,
        DateTimeOffset? retrievedAt,
        CatalogTrust trust)
    {
        Status = status;
        Snapshot = snapshot;
        Failure = failure;
        RetrievedAt = retrievedAt;
        Trust = trust;
    }

    public CatalogLoadStatus Status { get; }

    public CatalogSnapshot? Snapshot { get; }

    public CatalogFailureKind Failure { get; }

    public DateTimeOffset? RetrievedAt { get; }

    public CatalogTrust Trust { get; }

    /// <summary>The same result with the trust its signature has now; for the catalog service only.</summary>
    internal CatalogLoadResult WithTrust(CatalogTrust trust) =>
        new(Status, Snapshot, Failure, RetrievedAt, trust);

    public static CatalogLoadResult NotConfigured { get; } =
        new(CatalogLoadStatus.NotConfigured, null, CatalogFailureKind.None, null, CatalogTrust.Unsigned);

    public static CatalogLoadResult Loaded(CatalogSnapshot snapshot, DateTimeOffset retrievedAt, CatalogTrust trust) =>
        new(CatalogLoadStatus.Loaded, snapshot, CatalogFailureKind.None, retrievedAt, trust);

    public static CatalogLoadResult CachedAfterFailure(
        CatalogSnapshot snapshot,
        DateTimeOffset retrievedAt,
        CatalogFailureKind failure,
        CatalogTrust trust) =>
        new(CatalogLoadStatus.CachedAfterFailure, snapshot, failure, retrievedAt, trust);

    public static CatalogLoadResult Failed(CatalogFailureKind failure, CatalogTrust trust) =>
        new(CatalogLoadStatus.Failed, null, failure, null, trust);
}

public interface ICatalogService
{
    CatalogSourceInfo Source { get; }

    /// <summary>
    /// The result that this session has already loaded, or null when nothing was loaded yet.
    /// Reading it never contacts the source and never reads the cache. A service that does not
    /// keep one reports null, so a caller that may not use the network gets no catalog.
    /// </summary>
    CatalogLoadResult? LoadedResult => null;

    /// <summary>
    /// Returns the catalog. The first call, or a call with <paramref name="refresh"/>,
    /// contacts the source; later calls return the result already loaded this session.
    /// </summary>
    Task<CatalogLoadResult> LoadAsync(bool refresh, CancellationToken cancellationToken);
}
