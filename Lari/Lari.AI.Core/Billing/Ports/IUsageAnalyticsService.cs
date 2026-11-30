using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>Where the usage report reads the days of its window from.</summary>
public enum UsageReportSource
{
    /// <summary>Whole days that were rolled up come from the rollups, every other day from the raw stores.</summary>
    Auto = 0,

    /// <summary>The whole window comes from the raw stores (the diagnostic and acceptance switch: it must equal <see cref="Auto"/>).</summary>
    Raw = 1
}

/// <summary>Builds the usage analytics report of a tenant.</summary>
public interface IUsageAnalyticsService
{
    /// <summary>
    /// The usage of the window (<paramref name="until"/> inclusive), built from the usage ledger, the generation rows and the sessions
    /// created, with the whole days that were rolled up read from the rollups when <paramref name="source"/> is
    /// <see cref="UsageReportSource.Auto"/>.
    /// </summary>
    ValueTask<UsageAnalyticsReport> GetReportAsync(
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset until,
        CancellationToken cancellationToken = default,
        UsageReportSource source = UsageReportSource.Auto);
}
