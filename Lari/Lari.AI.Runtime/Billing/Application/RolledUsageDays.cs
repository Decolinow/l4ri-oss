using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>Which rolled days the readers of the rollups may use.</summary>
internal static class RolledUsageDays
{
    /// <summary>
    /// The states whose day is read from its rollup: the clean ones, and every day whose raw rows the retention already deleted. For
    /// such a day the rollup is the only record left, so a late row that marked it dirty must not send the reader to the raw rows.
    /// </summary>
    public static async ValueTask<IReadOnlyList<UsageRollupDayState>> ReadableAsync(
        IUsageRollupStore rollups, string tenantId, IReadOnlyList<UsageRollupDayState> states, CancellationToken cancellationToken)
    {
        // The watermark is read only when a day is not clean, so the usual read costs no extra query.
        if (states.All(state => state.IsClean)) return states;
        var purgedBefore = (await rollups.GetTenantStateAsync(tenantId, cancellationToken)).RawPurgedBefore;
        return states.Where(state => state.IsClean || state.Day < purgedBefore).ToArray();
    }
}
