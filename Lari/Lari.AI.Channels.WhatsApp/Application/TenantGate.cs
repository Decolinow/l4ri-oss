using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Channels.WhatsApp.Application;

/// <summary>Whether the channel serves a tenant: a tenant with no catalog record does, a suspended or deleted one does not.</summary>
internal static class TenantGate
{
    public static async ValueTask<bool> IsInactiveAsync(ITenantStore? tenants, string tenantId, CancellationToken cancellationToken)
        => tenants is not null
            && await tenants.GetAsync(tenantId, cancellationToken) is { Status: not TenantStatus.Active };
}
