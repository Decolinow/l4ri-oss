using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>Stores budgets.</summary>
public interface IBudgetStore
{
    /// <summary>Returns the budget, or <c>null</c> when the tenant has none with that id.</summary>
    ValueTask<LariBudget?> GetAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the budgets of the tenant.</summary>
    ValueTask<IReadOnlyList<LariBudget>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces a budget.</summary>
    ValueTask UpsertAsync(
        LariBudget budget,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the budget; <c>false</c> when there was none.</summary>
    ValueTask<bool> DeleteAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);
}
