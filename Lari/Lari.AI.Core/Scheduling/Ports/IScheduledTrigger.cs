namespace Lari.AI.Core.Scheduling.Ports;

/// <summary>
/// Describes tenant-scoped work that the Runtime should execute on a fixed
/// interval while its owning module is enabled for that tenant.
/// </summary>
/// <remarks>
/// The contract deliberately uses a fixed interval instead of cron syntax.
/// A future scheduler can add richer scheduling without changing the
/// tenant/module boundary represented here.
/// </remarks>
public interface IScheduledTrigger
{
    /// <summary>Stable diagnostic name for this trigger.</summary>
    string TriggerName { get; }

    /// <summary>The module whose tenant enablement gates this trigger.</summary>
    string ModuleName { get; }

    /// <summary>Positive interval between executions for a tenant.</summary>
    TimeSpan Interval { get; }

    /// <summary>Runs the trigger for one tenant.</summary>
    Task RunAsync(string tenantId, CancellationToken cancellationToken);
}
