namespace Lari.AI.Core.Identity.Domain;

/// <summary>Controls how the active tenant is resolved during authentication.</summary>
public enum TenantMode
{
    /// <summary>One tenant serves the installation.</summary>
    SingleTenant = 0,
    /// <summary>Several tenants share the installation.</summary>
    MultiTenant = 1
}

/// <summary>Lifecycle state of a tenant.</summary>
public enum TenantStatus
{
    /// <summary>The tenant is in use.</summary>
    Active = 0,
    /// <summary>The tenant is blocked but its data is kept.</summary>
    Suspended = 1,
    /// <summary>The tenant is deleted (soft delete).</summary>
    Deleted = 2
}
