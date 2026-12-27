namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// Decides, before a run pinned to a brand spends on a model, whether a spend ceiling of that brand is already used up. A host that
/// keeps brand ceilings registers one; without it only the budgets apply.
/// </summary>
public interface IRunSpendGate
{
    /// <summary>The reason to refuse the run, or null when it may start.</summary>
    ValueTask<string?> RefusalAsync(string tenantId, string brandId, CancellationToken cancellationToken = default);
}
