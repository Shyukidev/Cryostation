namespace Launcher.Catalog;

/// <summary>
/// The catalog signing keys this build trusts. A catalog signed by any other key is rejected.
/// The private keys never enter the repository; the owner generates and keeps them offline
/// with the catalog signing tool (<c>tools/CatalogSigner</c>).
/// </summary>
/// <remarks>
/// Rotation: ship a launcher update that lists the new key next to the old one, wait until
/// players have updated, then sign with the new key and remove the old key in a later update.
/// Revocation of a compromised key also needs a launcher update that removes it. A remote
/// catalog can grant installation authority only when its signature matches a key listed here.
/// </remarks>
public static class CatalogTrustRoots
{
    public static IReadOnlyList<CatalogSigningKey> Production { get; } =
    [
        CatalogSigningKey.FromBase64(
            "cryostation-prod-1",
            "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAErEWPz3af+fioKZ6C/fecrrpVuDo+wDeVcr+6DAke6M4SJV7zJun2Xl0FpMxEMnbRkxOLYJXA1xWzdcHDHXMrCg==")
    ];
}
