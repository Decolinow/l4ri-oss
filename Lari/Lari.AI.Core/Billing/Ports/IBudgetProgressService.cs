using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// Computes the admin budget-progress report: spend vs limit for every active
/// budget of a tenant, using the same period/scope/embedding semantics as
/// budget enforcement so the admin view never diverges from what the runtime
/// actually enforces.
/// </summary>
public interface IBudgetProgressService
{
    /// <summary>Builds the spend-versus-limit report of the active budgets of the tenant.</summary>
    Task<BudgetProgressReport> GetReportAsync(string tenantId, CancellationToken cancellationToken = default);
}
