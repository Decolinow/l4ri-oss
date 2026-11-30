using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Tools.Domain;

/// <summary>A filter for listing tools.</summary>
public sealed record ToolQuery
{
    /// <summary>A query without filters.</summary>
    public static readonly ToolQuery All = new();

    /// <summary>Only tools with these names; <c>null</c> for any name.</summary>
    public IReadOnlyList<string>? Names { get; init; }
    /// <summary>The agent the listing is for; <c>null</c> for none.</summary>
    public AgentId? AgentId { get; init; }
}
