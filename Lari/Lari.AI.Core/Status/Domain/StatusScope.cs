namespace Lari.AI.Core.Status.Domain;

/// <summary>Who may see a figure: any administrator of the tenant, or only a caller that holds the platform permission.</summary>
public enum StatusScope
{
    /// <summary>The tenant's own data.</summary>
    Tenant,

    /// <summary>Install-wide data (every tenant, the host and its dependencies).</summary>
    Host
}
