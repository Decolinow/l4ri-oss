using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Billing.Infrastructure.InMemory;

/// <summary>
/// A budget store that keeps budgets in memory, for a single process. They are lost on restart.
/// </summary>
public sealed class InMemoryBudgetStore : IBudgetStore
{
    private readonly ConcurrentDictionary<Guid, LariBudget> _budgets = new();

    /// <inheritdoc />
    public ValueTask<LariBudget?> GetAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _budgets.TryGetValue(id, out var budget);
        return ValueTask.FromResult(
            budget?.TenantId?.Equals(
                tenantId,
                StringComparison.OrdinalIgnoreCase) == true
                ? budget
                : null);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<LariBudget>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var budgets = _budgets.Values
            .Where(budget =>
                budget.TenantId?.Equals(
                    tenantId,
                    StringComparison.OrdinalIgnoreCase) == true)
            .OrderBy(budget => budget.UserId)
            .ThenBy(budget => budget.LimitType)
            .ToArray();
        return ValueTask.FromResult<IReadOnlyList<LariBudget>>(budgets);
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(
        LariBudget budget,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _budgets[budget.Id] = budget;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_budgets.TryGetValue(id, out var budget)
            || budget.TenantId?.Equals(
                tenantId,
                StringComparison.OrdinalIgnoreCase) != true)
        {
            return ValueTask.FromResult(false);
        }

        return ValueTask.FromResult(_budgets.TryRemove(id, out _));
    }
}
