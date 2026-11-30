namespace Lari.AI.Extensions.Web;

/// <summary>Named authorization policies required by generic LARI Web endpoints.</summary>
public static class LariAuthorizationPolicyNames
{
    /// <summary>
    /// Tenant catalog administration (the tenant admin controller). The policy requires a <c>lari:permission</c> claim equal to the
    /// host-level <c>lari.tenants.manage</c> permission, so a tenant administrator without it is refused.
    /// </summary>
    public const string TenantCatalogManage = "TenantCatalogManage";

    /// <summary>
    /// Writing price overrides. A price override is host-wide (it changes the cost of every tenant), so it needs the
    /// host-level permission (<c>lari.tenants.manage</c>) on top of the Administrator role: a tenant administrator
    /// without it can read prices but cannot change what another tenant's usage costs.
    /// </summary>
    public const string HostPricingManage = "HostPricingManage";
}
