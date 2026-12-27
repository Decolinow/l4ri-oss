using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// The visibility rule of the optional scope label of a collection or agent, against the scope a host pinned the run to
/// (<c>AgentRunRequest.BrandId</c>). No label means shared with every run; a run without a pin sees everything.
/// </summary>
public static class KnowledgeScope
{
    /// <summary>Prefix of the agent tag that carries a scope label, as in <c>scope:acme</c>.</summary>
    public const string AgentTagPrefix = "scope:";

    /// <summary>Whether something labelled <paramref name="label"/> is visible to a run pinned to <paramref name="runScope"/>.</summary>
    public static bool IsVisible(string? label, string? runScope)
        => string.IsNullOrWhiteSpace(label)
        || string.IsNullOrWhiteSpace(runScope)
        || string.Equals(label.Trim(), runScope, StringComparison.Ordinal);

    /// <summary>Whether the tag carries a scope label.</summary>
    public static bool IsScopeTag(string tag) => tag.StartsWith(AgentTagPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the agent is visible to the run: it has no scope tag, or one of them names the run's scope.</summary>
    public static bool IsVisible(AgentDefinition agent, string? runScope)
    {
        var labels = agent.Tags.Where(IsScopeTag).Select(tag => tag[AgentTagPrefix.Length..]).ToList();
        return labels.Count == 0 || labels.Any(label => IsVisible(label, runScope));
    }
}
