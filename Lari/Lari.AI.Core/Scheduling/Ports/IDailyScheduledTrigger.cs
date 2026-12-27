namespace Lari.AI.Core.Scheduling.Ports;

/// <summary>
/// Describes tenant-scoped work that the Runtime executes once a day, at a time of the tenant's own time zone, while its owning
/// module is enabled for that tenant.
/// </summary>
/// <remarks>
/// The zone is the one of the tenant's presentation settings, UTC when it has none or it cannot be resolved. A run is due on a day
/// of <see cref="Days"/> at or after <see cref="LocalTime"/> when none was recorded for that local date: a time skipped by daylight
/// saving runs at the first instant after it, a repeated time runs once, a process that was down runs once when it returns on the
/// same date, and earlier dates are not replayed. Without a durable <see cref="IScheduledTriggerRunStore"/> a time that had already
/// passed when the process started is not run, so that a restart cannot repeat it.
/// </remarks>
public interface IDailyScheduledTrigger
{
    /// <summary>Stable diagnostic name, unique among daily and interval triggers.</summary>
    string TriggerName { get; }

    /// <summary>The module whose tenant enablement gates this trigger.</summary>
    string ModuleName { get; }

    /// <summary>The time of day, in the tenant's zone.</summary>
    TimeOnly LocalTime { get; }

    /// <summary>The days of the week, in the tenant's zone, on which it runs. Every day by default.</summary>
    IReadOnlyCollection<DayOfWeek> Days => Enum.GetValues<DayOfWeek>();

    /// <summary>Runs the trigger for one tenant.</summary>
    Task RunAsync(string tenantId, CancellationToken cancellationToken);
}
