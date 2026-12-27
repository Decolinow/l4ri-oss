using Lari.AI.Core.Plans.Domain;

namespace Lari.AI.Core.Plans.Ports;

/// <summary>A tenant-scoped listing of plans, newest first (creation time, then id, both descending).</summary>
/// <param name="TenantId">The tenant; required.</param>
public sealed record WorkPlanQuery(string TenantId)
{
    /// <summary>The largest page size.</summary>
    public const int MaxLimit = 200;
    /// <summary>Only plans of this user.</summary>
    public string? OwnerUserId { get; init; }
    /// <summary>Only plans in one of these states; null or empty does not filter.</summary>
    public IReadOnlyList<WorkPlanStatus>? Statuses { get; init; }
    /// <summary>Items to skip.</summary>
    public int Offset { get; init; }
    /// <summary>The page size; the default is 25.</summary>
    public int Limit { get; init; } = 25;
    /// <summary><see cref="Limit"/> clamped to 1 through <see cref="MaxLimit"/>.</summary>
    public int EffectiveLimit => Math.Clamp(Limit, 1, MaxLimit);
}

/// <summary>A plan the scheduler may take.</summary>
/// <param name="TenantId">The tenant.</param>
/// <param name="PlanId">The plan.</param>
public sealed record WorkPlanRef(string TenantId, string PlanId);

/// <summary>The task a run works on.</summary>
/// <param name="Plan">The plan.</param>
/// <param name="Task">The task.</param>
public sealed record PlanTaskRun(WorkPlan Plan, PlanTask Task);

/// <summary>
/// Durable storage of work plans and their journal. Writes of a plan are a compare-and-set on <see cref="WorkPlan.Version"/>. The
/// scheduler lease is kept beside the plan and never changes its version, so a heartbeat does not conflict with a person's edit.
/// Reads that take a tenant return nothing of another tenant.
/// </summary>
public interface IWorkPlanStore
{
    /// <summary>Stores a new plan with version 1. Throws <see cref="InvalidOperationException"/> when the id is taken.</summary>
    ValueTask<WorkPlan> CreateAsync(WorkPlan plan, CancellationToken cancellationToken = default);

    /// <summary>The plan, or <c>null</c>.</summary>
    ValueTask<WorkPlan?> GetAsync(string tenantId, string planId, CancellationToken cancellationToken = default);

    /// <summary>A newest-first page.</summary>
    ValueTask<IReadOnlyList<WorkPlan>> ListAsync(WorkPlanQuery query, CancellationToken cancellationToken = default);

    /// <summary>How many plans match the query, ignoring offset and limit.</summary>
    ValueTask<int> CountAsync(WorkPlanQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores <paramref name="next"/> with version <paramref name="expectedVersion"/> + 1 when the stored version is
    /// <paramref name="expectedVersion"/>; otherwise returns <c>null</c> and writes nothing.
    /// </summary>
    ValueTask<WorkPlan?> TryUpdateAsync(WorkPlan next, long expectedVersion, CancellationToken cancellationToken = default);

    /// <summary>The plan and task whose attempts list this run, or <c>null</c>.</summary>
    ValueTask<PlanTaskRun?> FindByRunAsync(string tenantId, Guid runId, CancellationToken cancellationToken = default);

    /// <summary>Appends to the journal and returns the event with its sequence; <c>null</c> when the tenant has no such plan.</summary>
    ValueTask<PlanEvent?> AppendEventAsync(PlanEvent planEvent, CancellationToken cancellationToken = default);

    /// <summary>Events after <paramref name="afterSequence"/>, oldest first, at most <see cref="PlanConstants.MaxEventPage"/>.</summary>
    ValueTask<IReadOnlyList<PlanEvent>> ListEventsAsync(
        string tenantId, string planId, long afterSequence = 0, int limit = PlanConstants.MaxEventPage, CancellationToken cancellationToken = default);

    /// <summary>Takes the scheduler lease when it is free, expired or already held by <paramref name="owner"/>.</summary>
    ValueTask<bool> TryAcquireLeaseAsync(string tenantId, string planId, string owner, TimeSpan lease, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>Extends the lease; <c>false</c> when <paramref name="owner"/> no longer holds it.</summary>
    ValueTask<bool> RenewLeaseAsync(string tenantId, string planId, string owner, TimeSpan lease, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>Gives the lease up when <paramref name="owner"/> holds it.</summary>
    ValueTask ReleaseLeaseAsync(string tenantId, string planId, string owner, CancellationToken cancellationToken = default);

    /// <summary>
    /// Plans of any tenant with <see cref="WorkPlan.NeedsScheduling"/> and no live lease, least recently updated first. For the scheduler,
    /// not for tenant-facing reads.
    /// </summary>
    ValueTask<IReadOnlyList<WorkPlanRef>> ListRunnableAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default);

    /// <summary>Deletes finished plans of the tenant that ended before <paramref name="cutoff"/>, with their journal; returns how many.</summary>
    ValueTask<int> DeleteFinishedBeforeAsync(string tenantId, DateTimeOffset cutoff, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Erases a user from the tenant's plans: owner, approver, person and actor ids become <paramref name="replacement"/> and the notes
    /// of the plans the user owned are removed. Returns how many plans changed.
    /// </summary>
    ValueTask<int> AnonymizeUserAsync(string tenantId, string userId, string replacement, CancellationToken cancellationToken = default);
}

/// <summary>Storage of the plan settings of each tenant.</summary>
public interface IPlanSettingsStore
{
    /// <summary>The saved settings, or <c>null</c>.</summary>
    ValueTask<PlanSettings?> GetAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves when the stored version equals <paramref name="settings"/>'s <see cref="PlanSettings.Version"/> (0 for none) and returns the
    /// stored value with the next version; <c>null</c> on a conflict.
    /// </summary>
    ValueTask<PlanSettings?> TrySaveAsync(PlanSettings settings, CancellationToken cancellationToken = default);
}
