using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Runtime.Shared;

/// <summary>
/// Whether background work may run for a tenant. A tenant with no catalog record (a host that never fills the catalog) is not an
/// inactive one; only a suspended or deleted tenant is.
/// </summary>
internal static class TenantActivity
{
    /// <summary>How long a queued job of an inactive tenant waits before it is looked at again.</summary>
    public static readonly TimeSpan DeferralDelay = TimeSpan.FromMinutes(15);

    public static async ValueTask<bool> IsInactiveAsync(ITenantStore? tenants, string tenantId, CancellationToken cancellationToken)
        => tenants is not null
            && await tenants.GetAsync(tenantId, cancellationToken) is { Status: not TenantStatus.Active };
}
