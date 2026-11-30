using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Runtime.Billing.Infrastructure.InMemory;

/// <summary>
/// <see cref="IBudgetReservationStore"/> that keeps the holds of one process, one lock per tenant. It is the default when no shared store
/// exists (<c>Lari:Billing:Holds:Mode=local</c>, the memory provider) and the process-local fallback behind a failing shared store.
/// Replicas do not see each other's holds here, so a host that runs several replicas must use a durable store.
/// </summary>
public sealed class InMemoryBudgetReservationStore : IBudgetReservationStore
{
    private readonly Dictionary<string, TenantHolds> _tenants = new(StringComparer.Ordinal);
    private readonly object _tenantsGate = new();
    private readonly TimeProvider _clock;
    private readonly int _maxPerTenant;

    /// <summary>
    /// Creates the store; each tenant may hold at most <paramref name="maxPerTenant"/> reservations.
    /// </summary>
    public InMemoryBudgetReservationStore(TimeProvider? clock = null, int maxPerTenant = 5_000)
    {
        _clock = clock ?? TimeProvider.System;
        _maxPerTenant = maxPerTenant;
    }

    private sealed class TenantHolds
    {
        public readonly object Gate = new();
        public readonly Dictionary<Guid, BudgetHold> Holds = new();
    }

    private TenantHolds Tenant(string tenantId)
    {
        lock (_tenantsGate)
        {
            if (!_tenants.TryGetValue(tenantId, out var holds))
            {
                holds = new TenantHolds();
                _tenants[tenantId] = holds;
            }

            return holds;
        }
    }

    private static void DropExpired(TenantHolds tenant, DateTimeOffset now)
    {
        List<Guid>? expired = null;
        foreach (var pair in tenant.Holds)
        {
            if (pair.Value.ExpiresAt <= now)
            {
                (expired ??= []).Add(pair.Key);
            }
        }

        if (expired is not null)
        {
            foreach (var id in expired)
            {
                tenant.Holds.Remove(id);
            }
        }
    }

    /// <inheritdoc />
    public ValueTask<BudgetHoldResult> TryHoldAsync(
        BudgetHold hold,
        IReadOnlyList<BudgetHoldConstraint> constraints,
        BudgetHoldMode mode,
        decimal minimum,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hold);
        ArgumentNullException.ThrowIfNull(constraints);
        var normalized = hold with { Currency = BudgetHoldEvaluator.NormalizeCurrency(hold.Unit, hold.Currency) };
        var tenant = Tenant(normalized.TenantId);
        lock (tenant.Gate)
        {
            DropExpired(tenant, _clock.GetUtcNow());
            var result = BudgetHoldEvaluator.Evaluate(tenant.Holds.Values, normalized, constraints, mode, minimum);
            if (!result.Accepted)
            {
                return ValueTask.FromResult(result);
            }

            if (tenant.Holds.Count >= _maxPerTenant)
            {
                throw new LariException(
                    LariErrorCategory.BudgetExceeded,
                    $"Too many model calls are in flight for this tenant ({_maxPerTenant} holds); the call is not sent. Try again when running calls finish.");
            }

            tenant.Holds[normalized.Id] = normalized with { Amount = result.Granted };
            return ValueTask.FromResult(result);
        }
    }

    /// <inheritdoc />
    public ValueTask ReleaseAsync(string tenantId, Guid holdId, CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(tenantId);
        lock (tenant.Gate)
        {
            tenant.Holds.Remove(holdId);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask ExtendAsync(string tenantId, Guid holdId, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(tenantId);
        lock (tenant.Gate)
        {
            if (tenant.Holds.TryGetValue(holdId, out var hold) && expiresAt > hold.ExpiresAt)
            {
                tenant.Holds[holdId] = hold with { ExpiresAt = expiresAt };
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<decimal> SumLiveAsync(
        string tenantId,
        string? userId,
        string? agentId,
        BudgetHoldUnit unit,
        string currency,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var normalized = BudgetHoldEvaluator.NormalizeCurrency(unit, currency);
        var tenant = Tenant(tenantId);
        lock (tenant.Gate)
        {
            var total = 0m;
            foreach (var hold in tenant.Holds.Values)
            {
                if (hold.ExpiresAt > now
                    && hold.Unit == unit
                    && string.Equals(hold.Currency, normalized, StringComparison.Ordinal)
                    && BudgetHoldEvaluator.Counts(userId, agentId, hold.UserId, hold.AgentId))
                {
                    total += hold.Amount;
                }
            }

            return ValueTask.FromResult(total);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<BudgetHold>> ListLiveAsync(string tenantId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var tenant = Tenant(tenantId);
        lock (tenant.Gate)
        {
            return ValueTask.FromResult<IReadOnlyList<BudgetHold>>(tenant.Holds.Values.Where(hold => hold.ExpiresAt > now).ToList());
        }
    }
}
