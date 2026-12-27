using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Tools.Ports;

/// <summary>Keeps the problems agents report, grouped, per tenant.</summary>
public interface IProblemReportStore
{
    /// <summary>
    /// Adds one report. The group is (tenant, agent, category, tool, group key): a new group is stored as given, an existing one
    /// keeps its summary and first time, adds <see cref="ProblemReport.Count"/> and takes the last time and run of
    /// <paramref name="report"/>. Safe to call concurrently.
    /// </summary>
    ValueTask RecordAsync(ProblemReport report, CancellationToken cancellationToken = default);

    /// <summary>The groups of one tenant, last reported first, at most <paramref name="limit"/>.</summary>
    ValueTask<IReadOnlyList<ProblemReport>> ListAsync(string tenantId, int limit, CancellationToken cancellationToken = default);
}
