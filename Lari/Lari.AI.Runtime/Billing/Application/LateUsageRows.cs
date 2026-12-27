using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// A usage row that is written on a later UTC day than the one it belongs to (a call that ran across midnight, or a row replayed from
/// the outbox after an outage) can land on a day the rollup job has already folded. Marking that day dirty makes the job roll it again
/// and makes readers fall back to the raw rows until it has, so a rolled day never silently misses a row.
/// </summary>
internal static class LateUsageRows
{
    /// <summary>
    /// Marks the day of <paramref name="timestamp"/> dirty when it is before today. A day the job never rolled has no state and is ignored by
    /// the store. A failure is logged and swallowed: accounting must not fail the write that already succeeded.
    /// </summary>
    public static async ValueTask MarkDayDirtyAsync(
        IUsageRollupStore? rollups,
        string tenantId,
        DateTimeOffset timestamp,
        DateTimeOffset now,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        if (rollups is null || string.IsNullOrWhiteSpace(tenantId))
        {
            return;
        }

        var day = UsageRollupFold.DayOf(timestamp);
        if (day >= UsageRollupFold.DayOf(now))
        {
            return;
        }

        try
        {
            await rollups.MarkDirtyAsync(tenantId, [day], cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(exception, "Could not mark the rolled day {Day} of tenant {TenantId} dirty after a late usage row.", day, tenantId);
        }
    }
}
