namespace Lari.AI.Runtime.Scheduling.Application;

/// <summary>Limits for the scheduled-trigger dispatcher.</summary>
public sealed class ScheduledTriggerDispatchOptions
{
    /// <summary>
    /// How many tenants one trigger runs at the same time. Each trigger has its own slots, so a trigger whose runs are slow does
    /// not take slots from another one. Default 4.
    /// </summary>
    public int MaxParallelism { get; set; } = 4;

    /// <summary>The longest one trigger run for one tenant may take before it is cancelled. Default 30 minutes.</summary>
    public TimeSpan ExecutionTimeout { get; set; } = TimeSpan.FromMinutes(30);
}
