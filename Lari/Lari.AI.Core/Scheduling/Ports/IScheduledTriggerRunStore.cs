namespace Lari.AI.Core.Scheduling.Ports;

/// <summary>How the last run of a scheduled trigger ended.</summary>
public enum ScheduledTriggerOutcome
{
    /// <summary>The run was recorded and has not finished (or its process stopped before it finished).</summary>
    Running,

    /// <summary>The run finished without an error.</summary>
    Succeeded,

    /// <summary>The run threw.</summary>
    Failed,

    /// <summary>The run was cancelled because it exceeded its time limit.</summary>
    TimedOut,

    /// <summary>The run was cancelled because the lock that guarded it was lost.</summary>
    LockLost,
}

/// <summary>The last recorded run of one trigger for one tenant.</summary>
/// <param name="TriggerName">The trigger name.</param>
/// <param name="TenantId">The tenant.</param>
/// <param name="LastStartedAt">When the last run was recorded, before it started.</param>
/// <param name="LastFinishedAt">When the last run ended; <c>null</c> while it is running.</param>
/// <param name="LastOutcome">How the last run ended.</param>
/// <param name="LastError">The error message of a failed run.</param>
public sealed record ScheduledTriggerRunRecord(
    string TriggerName,
    string TenantId,
    DateTimeOffset LastStartedAt,
    DateTimeOffset? LastFinishedAt,
    ScheduledTriggerOutcome LastOutcome,
    string? LastError = null)
{
    /// <summary>How long the last run took; <c>null</c> while it is running.</summary>
    public TimeSpan? LastDuration => LastFinishedAt - LastStartedAt;
}

/// <summary>
/// Remembers when each scheduled trigger last ran for each tenant, so that
/// several replicas run it once per interval and a restart does not reset the clock.
/// </summary>
/// <remarks>
/// The dispatcher reads and writes this store while it holds the trigger's
/// distributed lock. A store shared by every replica (a database) makes the
/// interval hold across replicas and restarts; the in-memory default does not.
/// </remarks>
public interface IScheduledTriggerRunStore
{
    /// <summary>
    /// <c>true</c> when the records survive a restart of this process. When it is
    /// <c>false</c>, the dispatcher waits one interval after startup before the first run.
    /// </summary>
    bool IsDurable { get; }

    /// <summary>Returns the last recorded run, or <c>null</c> when the trigger never ran for the tenant.</summary>
    Task<ScheduledTriggerRunRecord?> GetAsync(
        string triggerName,
        string tenantId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records a new <see cref="ScheduledTriggerOutcome.Running"/> run when the last recorded run started at least
    /// <paramref name="interval"/> before <paramref name="startedAt"/> (or never ran), and says whether it did.
    /// </summary>
    /// <remarks>
    /// A store shared by several replicas overrides this with one atomic write, so that of the replicas whose passes fall in
    /// the same interval exactly one gets <c>true</c>. The default reads and then writes, which is enough for one process.
    /// </remarks>
    /// <returns><c>true</c> when the caller owns this interval and may run the trigger; <c>false</c> when it already ran.</returns>
    async Task<bool> TryClaimAsync(
        string triggerName,
        string tenantId,
        DateTimeOffset startedAt,
        TimeSpan interval,
        CancellationToken cancellationToken)
    {
        var last = await GetAsync(triggerName, tenantId, cancellationToken);
        if (last is not null && last.LastStartedAt + interval > startedAt)
        {
            return false;
        }

        await SaveAsync(
            new ScheduledTriggerRunRecord(triggerName, tenantId, startedAt, null, ScheduledTriggerOutcome.Running),
            cancellationToken);
        return true;
    }

    /// <summary>
    /// Records a new <see cref="ScheduledTriggerOutcome.Running"/> run when the last recorded run started before
    /// <paramref name="notBefore"/> (or never ran), and says whether it did. A daily trigger passes the start of the tenant's local day.
    /// </summary>
    /// <remarks>A store shared by several replicas overrides this with one atomic write, as for <see cref="TryClaimAsync"/>.</remarks>
    /// <returns><c>true</c> when the caller owns this day and may run the trigger; <c>false</c> when it already ran.</returns>
    async Task<bool> TryClaimSinceAsync(
        string triggerName,
        string tenantId,
        DateTimeOffset startedAt,
        DateTimeOffset notBefore,
        CancellationToken cancellationToken)
    {
        var last = await GetAsync(triggerName, tenantId, cancellationToken);
        if (last is not null && last.LastStartedAt >= notBefore)
        {
            return false;
        }

        await SaveAsync(
            new ScheduledTriggerRunRecord(triggerName, tenantId, startedAt, null, ScheduledTriggerOutcome.Running),
            cancellationToken);
        return true;
    }

    /// <summary>Writes (replaces) the record of the trigger and tenant.</summary>
    Task SaveAsync(ScheduledTriggerRunRecord record, CancellationToken cancellationToken);

    /// <summary>Lists every record, for the status screen.</summary>
    Task<IReadOnlyList<ScheduledTriggerRunRecord>> ListAsync(CancellationToken cancellationToken);
}
