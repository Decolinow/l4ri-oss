using System.Text;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Runtime.Placeholders.Application;

/// <summary>Renders a bounded topology snapshot for the default agent prompt.</summary>
public sealed class DefaultAgentRoutingContextFormatter(AgentRoutingContextOptions? options = null)
{
    private readonly AgentRoutingContextOptions _options = options ?? new AgentRoutingContextOptions();

    /// <summary>Formats the routing context of the topology.</summary>
    public string FormatRoutingContext(AgentTopologySnapshot snapshot)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"catalogVersion: {snapshot.Version}");
        builder.AppendLine("first-level agents:");

        if (snapshot.FirstLevelAgents.Count == 0)
        {
            builder.AppendLine("- none available");
        }
        else
        {
            foreach (var agent in snapshot.FirstLevelAgents.Take(Math.Max(0, _options.MaxAgents)))
            {
                AppendAgent(builder, agent, includeKnowledgeBases: true);
            }

            AppendOmittedAgents(builder, snapshot);
        }

        return Bound(builder.ToString());
    }

    /// <summary>Formats the first-level agents of the topology.</summary>
    public string FormatFirstLevelAgents(AgentTopologySnapshot snapshot)
    {
        var builder = new StringBuilder();
        foreach (var agent in snapshot.FirstLevelAgents.Take(Math.Max(0, _options.MaxAgents)))
        {
            AppendAgent(builder, agent, includeKnowledgeBases: false);
        }

        AppendOmittedAgents(builder, snapshot);

        return Bound(builder.ToString().TrimEnd());
    }

    /// <summary>Formats the knowledge bases of the topology.</summary>
    public string FormatKnowledgeBases(AgentTopologySnapshot snapshot)
    {
        var builder = new StringBuilder();
        foreach (var agent in snapshot.FirstLevelAgents.Take(Math.Max(0, _options.MaxAgents)))
        {
            if (agent.KnowledgeBases.Count == 0)
            {
                continue;
            }

            builder.Append("- ").Append(agent.Name).Append(": ");
            builder.AppendLine(string.Join(
                "; ",
                agent.KnowledgeBases
                    .Take(Math.Max(0, _options.MaxKnowledgeBasesPerAgent))
                    .Select(knowledgeBase =>
                        string.IsNullOrWhiteSpace(knowledgeBase.Description)
                            ? knowledgeBase.Name
                            : $"{knowledgeBase.Name} — {knowledgeBase.Description}")));
        }

        return Bound(builder.Length == 0 ? "- none available" : builder.ToString().TrimEnd());
    }

    /// <summary>Returns the version of the catalog.</summary>
    public string FormatCatalogVersion(AgentTopologySnapshot snapshot) => snapshot.Version;

    /// <summary>Formats the knowledge base collections.</summary>
    public string FormatRagCollections(IReadOnlyList<RagCollectionRecord> collections)
    {
        var builder = new StringBuilder();
        foreach (var collection in collections
                     .Where(collection => collection.IsEnabled)
                     .OrderBy(collection => collection.Name, StringComparer.OrdinalIgnoreCase))
        {
            builder.Append("- ").Append(Trim(collection.Name, _options.MaxKnowledgeBaseDescriptionCharacters));
            if (!string.IsNullOrWhiteSpace(collection.Description))
            {
                builder.Append(" — ")
                    .Append(Trim(collection.Description, _options.MaxKnowledgeBaseDescriptionCharacters));
            }

            builder.AppendLine();
        }

        return builder.Length == 0
            ? "- none available to this user"
            : Bound(builder.ToString().TrimEnd());
    }

    private void AppendAgent(
        StringBuilder builder,
        AgentRoutingSummary agent,
        bool includeKnowledgeBases)
    {
        builder.Append("- ").Append(agent.Name);
        if (!string.IsNullOrWhiteSpace(agent.OwnerModule))
        {
            builder.Append(" [module: ").Append(agent.OwnerModule).Append(']');
        }

        if (!string.IsNullOrWhiteSpace(agent.Description))
        {
            builder.Append(" — ").Append(agent.Description);
        }

        if (agent.Capabilities.Count > 0)
        {
            builder.Append("; capabilities: ")
                .Append(string.Join(", ", agent.Capabilities))
                .Append(MoreNote(agent.TotalCapabilities, agent.Capabilities.Count));
        }

        if (includeKnowledgeBases && agent.KnowledgeBases.Count > 0)
        {
            builder.Append("; knowledge bases: ")
                .Append(string.Join(", ", agent.KnowledgeBases.Select(kb => kb.Name)))
                .Append(MoreNote(agent.TotalKnowledgeBases, agent.KnowledgeBases.Count));
        }

        builder.AppendLine();
    }

    private static string MoreNote(int? total, int shown)
        => total is { } all && all > shown ? $" (+{all - shown} more)" : string.Empty;

    private void AppendOmittedAgents(StringBuilder builder, AgentTopologySnapshot snapshot)
    {
        var listed = Math.Min(snapshot.FirstLevelAgents.Count, Math.Max(0, _options.MaxAgents));
        var total = snapshot.TotalFirstLevelAgents ?? snapshot.FirstLevelAgents.Count;
        if (total > listed)
        {
            builder.AppendLine($"- {total - listed} more agents are not listed here ({total} in total).");
        }
    }

    private string Bound(string value)
    {
        var max = Math.Max(0, _options.MaxContextCharacters);
        if (max == 0 || value.Length <= max)
        {
            return value;
        }

        // Cut at the end of a whole line and say how much was left out.
        var cut = value[..Math.Max(0, max - 120)];
        var lastBreak = cut.LastIndexOf('\n');
        if (lastBreak > 0)
        {
            cut = cut[..lastBreak];
        }

        var omittedLines = value[cut.Length..].Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        return cut.TrimEnd()
            + $"\n- {omittedLines} more routing context lines were left out because of the size limit.";
    }

    private static string Trim(string? value, int maxCharacters)
    {
        var normalized = string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (maxCharacters <= 0 || normalized.Length <= maxCharacters)
        {
            return normalized;
        }

        return normalized[..Math.Max(0, maxCharacters - 1)].TrimEnd() + "…";
    }
}
