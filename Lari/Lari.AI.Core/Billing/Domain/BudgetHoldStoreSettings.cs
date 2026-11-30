namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// The limits a durable <c>IBudgetReservationStore</c> applies (<c>Lari:Billing:Holds</c>): the most live holds one tenant keeps. Beyond it a
/// call is refused as budget exceeded with a clear message instead of growing the tenant's hold document or rows without bound.
/// </summary>
public sealed record BudgetHoldStoreSettings(int MaxPerTenant = 5_000)
{
    /// <summary>The default settings: at most 5000 live holds per tenant.</summary>
    public static BudgetHoldStoreSettings Default { get; } = new();
}
