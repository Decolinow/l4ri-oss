using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Tools.Domain;

/// <summary>A problem agents reported with <c>report_problem</c>, with the reports that say the same thing grouped into one.</summary>
/// <param name="TenantId">The tenant.</param>
/// <param name="AgentId">The agent that reported it.</param>
/// <param name="Category"><c>tool</c>, <c>data</c>, <c>instruction</c>, <c>permission</c> or <c>other</c>.</param>
/// <param name="ToolName">The broken tool; <c>null</c> when the problem is not a tool.</param>
/// <param name="Summary">The text of the first report of the group, at most 500 characters, with secrets masked.</param>
/// <param name="GroupKey">Identifies the normalized summary: reports of one tenant with the same agent, category, tool and key are one group.</param>
/// <param name="Count">How many reports the group holds.</param>
/// <param name="FirstSeenAt">When the group was first reported.</param>
/// <param name="LastSeenAt">When the group was last reported.</param>
/// <param name="LastRunId">The run of the latest report.</param>
public sealed record ProblemReport(
    string TenantId,
    AgentId AgentId,
    string Category,
    string? ToolName,
    string Summary,
    string GroupKey,
    long Count,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    AgentRunId LastRunId);
