using Lari.AI.Core.Billing.Ports;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>The cache stand-in of a host whose pricing service keeps no copy of the overrides: invalidating it does nothing.</summary>
internal sealed class NoPricingOverrideCache : IPricingOverrideCache
{
    public static NoPricingOverrideCache Instance { get; } = new();

    public void Invalidate()
    {
    }
}
