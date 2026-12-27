namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// The in-memory copy of the host's price overrides that the pricing service reads from. A writer of the override store calls
/// <see cref="Invalidate"/> after a change so this process reads the new prices at once; other processes see them when their copy expires.
/// </summary>
public interface IPricingOverrideCache
{
    /// <summary>Drops the cached overrides; the next price resolution reads the store.</summary>
    void Invalidate();
}
