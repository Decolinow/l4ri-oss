using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;

namespace Lari.AI.Runtime.Plans.InMemory;

/// <summary>
/// Process-local <see cref="IWorkPlanStore"/> for development and tests: the same contract as a durable store, lost on restart.
/// </summary>
public sealed class InMemoryWorkPlanStore : IWorkPlanStore
{
    private sealed class Entry(WorkPlan plan)
    {
        public WorkPlan Plan { get; set; } = plan;
        public List<PlanEvent> Events { get; } = [];
        public string? LeaseOwner { get; set; }
        public DateTimeOffset LeaseExpiresAt { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _plans = new(StringComparer.Ordinal);

    private Entry? Find(string tenantId, string planId)
        => _plans.TryGetValue(planId, out var entry) && string.Equals(entry.Plan.TenantId, tenantId, StringComparison.Ordinal) ? entry : null;

    private IEnumerable<Entry> OfTenant(string tenantId)
        => _plans.Values.Where(e => string.Equals(e.Plan.TenantId, tenantId, StringComparison.Ordinal));

    /// <inheritdoc />
    public ValueTask<WorkPlan> CreateAsync(WorkPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_plans.ContainsKey(plan.Id)) throw new InvalidOperationException($"A plan {plan.Id} already exists.");
            var stored = plan with { Version = 1, Tasks = [.. plan.Tasks] };
            _plans[stored.Id] = new Entry(stored);
            return ValueTask.FromResult(stored);
        }
    }

    /// <inheritdoc />
    public ValueTask<WorkPlan?> GetAsync(string tenantId, string planId, CancellationToken cancellationToken = default)
    {
        lock (_gate) return ValueTask.FromResult(Find(tenantId, planId)?.Plan);
    }

    private IEnumerable<WorkPlan> Matching(WorkPlanQuery query)
    {
        var plans = OfTenant(query.TenantId).Select(e => e.Plan);
        if (query.OwnerUserId is not null) plans = plans.Where(p => string.Equals(p.OwnerUserId, query.OwnerUserId, StringComparison.Ordinal));
        if (query.Statuses is { Count: > 0 } statuses) plans = plans.Where(p => statuses.Contains(p.Status));
        return plans;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<WorkPlan>> ListAsync(WorkPlanQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        lock (_gate)
        {
            IReadOnlyList<WorkPlan> page = Matching(query)
                .OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id, StringComparer.Ordinal)
                .Skip(Math.Max(0, query.Offset)).Take(query.EffectiveLimit).ToList();
            return ValueTask.FromResult(page);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> CountAsync(WorkPlanQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        lock (_gate) return ValueTask.FromResult(Matching(query).Count());
    }

    /// <inheritdoc />
    public ValueTask<WorkPlan?> TryUpdateAsync(WorkPlan next, long expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (Find(next.TenantId, next.Id) is not { } entry || entry.Plan.Version != expectedVersion)
            {
                return ValueTask.FromResult<WorkPlan?>(null);
            }

            entry.Plan = next with { Version = expectedVersion + 1, Tasks = [.. next.Tasks] };
            return ValueTask.FromResult<WorkPlan?>(entry.Plan);
        }
    }

    /// <inheritdoc />
    public ValueTask<PlanTaskRun?> FindByRunAsync(string tenantId, Guid runId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var found = OfTenant(tenantId)
                .SelectMany(e => e.Plan.Tasks.Select(t => new PlanTaskRun(e.Plan, t)))
                .FirstOrDefault(r => r.Task.Attempts.Any(a => a.RunIds.Contains(runId)));
            return ValueTask.FromResult(found);
        }
    }

    /// <inheritdoc />
    public ValueTask<PlanEvent?> AppendEventAsync(PlanEvent planEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(planEvent);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (Find(planEvent.TenantId, planEvent.PlanId) is not { } entry) return ValueTask.FromResult<PlanEvent?>(null);
            var stored = planEvent with { Sequence = entry.Events.Count + 1 };
            entry.Events.Add(stored);
            return ValueTask.FromResult<PlanEvent?>(stored);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<PlanEvent>> ListEventsAsync(
        string tenantId, string planId, long afterSequence = 0, int limit = PlanConstants.MaxEventPage, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<PlanEvent> events = Find(tenantId, planId)?.Events
                .Where(e => e.Sequence > afterSequence)
                .Take(Math.Clamp(limit, 1, PlanConstants.MaxEventPage))
                .ToList() ?? new List<PlanEvent>();
            return ValueTask.FromResult(events);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> TryAcquireLeaseAsync(string tenantId, string planId, string owner, TimeSpan lease, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (Find(tenantId, planId) is not { } entry || (entry.LeaseOwner is not null && entry.LeaseOwner != owner && entry.LeaseExpiresAt > now))
            {
                return ValueTask.FromResult(false);
            }

            entry.LeaseOwner = owner;
            entry.LeaseExpiresAt = now + lease;
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> RenewLeaseAsync(string tenantId, string planId, string owner, TimeSpan lease, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (Find(tenantId, planId) is not { } entry || entry.LeaseOwner != owner) return ValueTask.FromResult(false);
            entry.LeaseExpiresAt = now + lease;
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask ReleaseLeaseAsync(string tenantId, string planId, string owner, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (Find(tenantId, planId) is { } entry && entry.LeaseOwner == owner) entry.LeaseOwner = null;
            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<WorkPlanRef>> ListRunnableAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<WorkPlanRef> runnable = _plans.Values
                .Where(e => e.Plan.NeedsScheduling && (e.LeaseOwner is null || e.LeaseExpiresAt <= now))
                .OrderBy(e => e.Plan.UpdatedAt).ThenBy(e => e.Plan.Id, StringComparer.Ordinal)
                .Take(Math.Max(1, limit))
                .Select(e => new WorkPlanRef(e.Plan.TenantId, e.Plan.Id))
                .ToList();
            return ValueTask.FromResult(runnable);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteFinishedBeforeAsync(string tenantId, DateTimeOffset cutoff, int limit, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var ids = OfTenant(tenantId)
                .Where(e => e.Plan.IsTerminal && e.Plan.FinishedAt < cutoff)
                .OrderBy(e => e.Plan.FinishedAt)
                .Take(Math.Max(1, limit))
                .Select(e => e.Plan.Id)
                .ToList();
            foreach (var id in ids) _plans.Remove(id);
            return ValueTask.FromResult(ids.Count);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> AnonymizeUserAsync(string tenantId, string userId, string replacement, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var changedPlans = 0;
            string Swap(string value) => value == userId ? replacement : value;
            foreach (var entry in OfTenant(tenantId).ToList())
            {
                var plan = entry.Plan;
                var owned = plan.OwnerUserId == userId;
                var touched = owned || plan.ApprovedBy == userId || entry.Events.Any(e => e.Actor == userId)
                    || plan.Tasks.Any(t => t.ManualCompletion?.By == userId || t.Attempts.Any(a => a.HumanDecision?.By == userId));
                if (!touched) continue;

                entry.Plan = plan with
                {
                    OwnerUserId = Swap(plan.OwnerUserId),
                    ApprovedBy = plan.ApprovedBy is null ? null : Swap(plan.ApprovedBy),
                    Version = plan.Version + 1,
                    Tasks =
                    [
                        .. plan.Tasks.Select(t => t with
                        {
                            Notes = owned ? [] : t.Notes,
                            ManualCompletion = t.ManualCompletion is { } m ? m with { By = Swap(m.By) } : null,
                            Attempts = [.. t.Attempts.Select(a => a.HumanDecision is { } d ? a with { HumanDecision = d with { By = Swap(d.By) } } : a)]
                        })
                    ]
                };
                for (var i = 0; i < entry.Events.Count; i++)
                {
                    if (entry.Events[i].Actor == userId) entry.Events[i] = entry.Events[i] with { Actor = replacement };
                }

                changedPlans++;
            }

            return ValueTask.FromResult(changedPlans);
        }
    }
}
