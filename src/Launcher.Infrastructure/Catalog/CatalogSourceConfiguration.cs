using Launcher.Catalog;
using Launcher.Core.Catalog;
using Launcher.Infrastructure.Http;

namespace Launcher.Infrastructure.Catalog;

/// <summary>Whether a remote catalog source must deliver a valid detached signature with every document.</summary>
public enum CatalogSignaturePolicy
{
    /// <summary>
    /// A document is accepted unsigned when the server reports no signature. A signature is checked only
    /// when the source trusts signing keys, and an invalid one still rejects the document.
    /// </summary>
    Optional,

    /// <summary>Every new document needs a valid signature from a trusted key (the production catalog).</summary>
    Required
}

/// <summary>
/// Where the catalog comes from and which signing keys it trusts. Exactly one source is active per
/// session. Security review 2026-12-07 (sharp-edges M1): the trust policy lives in this type, not in
/// the composition, so a direct construction cannot widen it. The built-in production keys
/// (<see cref="CatalogTrustRoots.Production"/>) are trusted only by the production address
/// (<see cref="ProductionAddress"/>), and that address always requires a signature: a signed catalog at
/// any other address could only be a copy, for example an older revision replayed from another host.
/// </summary>
public sealed class CatalogSourceConfiguration
{
    /// <summary>The owner's published catalog (owner decision 2026-12-06; ADR 0009 amendment).</summary>
    public const string ProductionAddress = "https://shyukidev.github.io/cryostation-catalog/catalog.json";

    private CatalogSourceConfiguration(
        CatalogSourceKind kind,
        Uri? catalogUri,
        string? fixtureDirectory,
        bool requiresSignature,
        IReadOnlyList<CatalogSigningKey> trustedKeys)
    {
        Kind = kind;
        CatalogUri = catalogUri;
        FixtureDirectory = fixtureDirectory;
        RequiresSignature = requiresSignature;
        TrustedKeys = trustedKeys;
        Retirements = CatalogKeyRetirement.Among(trustedKeys, CatalogTrustRoots.Retirements);
    }

    public static CatalogSourceConfiguration NotConfigured { get; } = new(CatalogSourceKind.NotConfigured, null, null, false, []);

    /// <summary>
    /// True when this remote source must deliver a valid detached signature with every new document.
    /// A document without one, or whose signature cannot be fetched, is refused and never cached, and
    /// an unsigned cached copy is discarded. Always set for the production address.
    /// </summary>
    public bool RequiresSignature { get; }

    /// <summary>
    /// The signing keys this source trusts (a read-only copy). Empty for every source except the
    /// production address and test sources given their own keys, so such a source never grants
    /// installation authority.
    /// </summary>
    public IReadOnlyList<CatalogSigningKey> TrustedKeys { get; }

    /// <summary>
    /// The declared key retirements (<see cref="CatalogTrustRoots.Retirements"/>) between keys this source
    /// trusts, matched by key ID. Production key IDs are trusted only by the production address, so for
    /// every other source this is empty; tests that give the production address throwaway keys under the
    /// production key IDs get the production relation.
    /// </summary>
    public IReadOnlyList<CatalogKeyRetirement> Retirements { get; }

    public CatalogSourceKind Kind { get; }

    public Uri? CatalogUri { get; }

    /// <summary>The fully qualified fixture directory in development-fixture mode.</summary>
    public string? FixtureDirectory { get; }

    public CatalogSourceInfo Info =>
        CatalogUri is null ? CatalogSourceInfo.NotConfigured : new CatalogSourceInfo(Kind, CatalogUri.IdnHost);

    /// <summary>
    /// Whether <paramref name="uri"/> requests the same resource as <see cref="ProductionAddress"/>: host
    /// and path compared without case, the default port implied, and the query compared too, so a
    /// trailing slash, a query, another port or host is another source.
    /// </summary>
    public static bool IsProductionAddress(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return uri.IsAbsoluteUri
            && Uri.Compare(uri, new Uri(ProductionAddress), UriComponents.HttpRequestUrl, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0;
    }

    /// <summary>
    /// The source for an address given on the command line (or the built-in default): the production
    /// address requires a signature and trusts the built-in production keys; any other address trusts no
    /// key, so it can be browsed and downloaded from but never grants installation authority.
    /// </summary>
    public static CatalogSourceConfiguration ForAddress(Uri catalogUri)
    {
        ArgumentNullException.ThrowIfNull(catalogUri);
        return IsProductionAddress(catalogUri)
            ? Remote(catalogUri, CatalogSignaturePolicy.Required, CatalogTrustRoots.Production)
            : Remote(catalogUri, CatalogSignaturePolicy.Optional, []);
    }

    /// <summary>
    /// A published catalog: an absolute HTTPS URL without user information or a fragment, with an explicit
    /// signature policy and the keys it trusts. Refused: a production trust root (by key ID or by public
    /// key) for any other address, and the production address without
    /// <see cref="CatalogSignaturePolicy.Required"/> (it shares its cache with the built-in default, so an
    /// unsigned copy accepted one way must never reach the other).
    /// </summary>
    public static CatalogSourceConfiguration Remote(
        Uri catalogUri,
        CatalogSignaturePolicy signaturePolicy,
        IReadOnlyList<CatalogSigningKey> trustedKeys)
    {
        ArgumentNullException.ThrowIfNull(catalogUri);
        ArgumentNullException.ThrowIfNull(trustedKeys);
        if (!Enum.IsDefined(signaturePolicy))
        {
            throw new ArgumentOutOfRangeException(nameof(signaturePolicy));
        }

        if (!SecureHttpClient.IsAllowed(catalogUri)
            || catalogUri.Fragment.Length != 0
            || catalogUri.AbsoluteUri.Length > CatalogLimits.MaxUrlLength
            || FixtureCatalogHandler.IsFixtureHost(catalogUri))
        {
            throw new ArgumentException(
                "The catalog URL must be an absolute HTTPS URL without user information or a fragment.",
                nameof(catalogUri));
        }

        var keys = trustedKeys.ToArray();
        if (keys.Any(key => key is null))
        {
            throw new ArgumentException("A trusted key is missing.", nameof(trustedKeys));
        }

        var production = IsProductionAddress(catalogUri);
        if (production && signaturePolicy != CatalogSignaturePolicy.Required)
        {
            throw new ArgumentException("The production catalog address always requires a signature.", nameof(signaturePolicy));
        }

        if (!production && keys.Any(IsProductionTrustRoot))
        {
            throw new ArgumentException(
                "The production signing keys are trusted only for the production catalog address.",
                nameof(trustedKeys));
        }

        return new CatalogSourceConfiguration(
            CatalogSourceKind.Remote,
            catalogUri,
            null,
            signaturePolicy == CatalogSignaturePolicy.Required,
            Array.AsReadOnly(keys));
    }

    /// <summary>A local development fixture directory, served by <see cref="FixtureCatalogHandler"/>; it trusts no key.</summary>
    public static CatalogSourceConfiguration DevelopmentFixture(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Path.IsPathFullyQualified(directory))
        {
            throw new ArgumentException("The fixture directory must be a fully qualified path.", nameof(directory));
        }

        return new CatalogSourceConfiguration(
            CatalogSourceKind.DevelopmentFixture,
            FixtureCatalogHandler.CatalogUri,
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)),
            false,
            []);
    }

    /// <summary>Whether this source trusts a production signing key (matched by key ID or public key).</summary>
    internal bool TrustsProductionKey => TrustedKeys.Any(IsProductionTrustRoot);

    private static bool IsProductionTrustRoot(CatalogSigningKey key) =>
        CatalogTrustRoots.Production.Any(root =>
            string.Equals(root.KeyId, key.KeyId, StringComparison.Ordinal)
            || root.SubjectPublicKeyInfo.SequenceEqual(key.SubjectPublicKeyInfo));
}
