using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Tools.Infrastructure.InMemory;

/// <summary>In-memory <see cref="IProblemReportStore"/>: the reports are lost on restart.</summary>
public sealed class InMemoryProblemReportStore : IProblemReportStore
{
    private readonly ConcurrentDictionary<(string Tenant, AgentId Agent, string Category, string? Tool, string Group), ProblemReport> _reports = new();

    /// <inheritdoc/>
    public ValueTask RecordAsync(ProblemReport report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        _reports.AddOrUpdate(
            (report.TenantId, report.AgentId, report.Category, report.ToolName, report.GroupKey),
            report,
            (_, stored) => stored with { Count = stored.Count + report.Count, LastSeenAt = report.LastSeenAt, LastRunId = report.LastRunId });
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<ProblemReport>> ListAsync(string tenantId, int limit, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<ProblemReport>>(
            [.. _reports.Values.Where(report => report.TenantId == tenantId).OrderByDescending(report => report.LastSeenAt).Take(Math.Max(1, limit))]);
}
