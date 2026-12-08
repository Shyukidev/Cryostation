namespace Launcher.App;

/// <summary>
/// The owner's published catalog, which the launcher reads when it is started without a catalog
/// option (owner decision 2026-12-06; ADR 0009, amendment of that date). The detached signature
/// is read from the same path with <c>.sig</c> appended.
/// </summary>
/// <remarks>
/// The address only says where the catalog comes from; it grants no trust. The catalog is loaded
/// exactly like a <c>--catalog-url</c> source: HTTPS only, the production trust roots
/// (<c>CatalogTrustRoots.Production</c>: keys <c>cryostation-prod-1</c> and the offline backup
/// <c>cryostation-backup-1</c>, which retires the production key once a catalog signed with it is
/// accepted; see <c>CatalogTrustRoots.Retirements</c>), signature and expiry
/// checks, rollback protection and the normal catalog cache. Only a current signed catalog grants
/// installation authority. Changing this address needs the owner's approval.
/// </remarks>
public static class ProductionCatalog
{
    /// <summary>
    /// The built-in catalog address, an absolute HTTPS URL. Defined beside the trust policy
    /// (<see cref="Launcher.Infrastructure.Catalog.CatalogSourceConfiguration.ProductionAddress"/>), which
    /// trusts the production keys for this address only.
    /// </summary>
    public const string Address = Launcher.Infrastructure.Catalog.CatalogSourceConfiguration.ProductionAddress;
}
