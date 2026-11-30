using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;

namespace Lari.AI.Extensions.Web.MemoryGraph;

/// <summary>
/// Builds the memory map: the user, their live memories and the categories, tags and agents that group them, read from the audit store
/// alone. It needs no extraction and no graph store, so it works with the memory graph off.
/// </summary>
public static class MemoryMapGraphBuilder
{
    /// <summary>Id of the node of the user, the root every memory is linked to.</summary>
    public const string UserNodeId = "user";

    /// <summary>
    /// Builds the map graph of one page of live memory writes: a <c>user</c> node, one <c>memory</c> node per memory (label cut to 80
    /// characters) linked by <c>owns</c>, and shared <c>category</c>, <c>tag</c> and <c>agent</c> nodes linked by <c>in_category</c>,
    /// <c>tagged</c> and <c>written_by</c>. Memories without an id are skipped. Pure and deterministic; the result is marked truncated when the
    /// page was truncated or when the node or edge limit stopped it.
    /// </summary>
    /// <param name="userId">The user the map belongs to; the label of the user node.</param>
    /// <param name="page">The page of live memory writes from the audit store.</param>
    /// <param name="maxNodes">Most nodes, the user node included.</param>
    /// <param name="maxEdges">Most edges.</param>
    /// <returns>The graph view.</returns>
    public static MemoryGraphView Build(string userId, MemoryMapPage page, int maxNodes, int maxEdges)
    {
        var nodes = new List<MemoryGraphNode> { new(UserNodeId, "user", userId) };
        var edges = new List<MemoryGraphEdge>();
        var known = new HashSet<string>(StringComparer.Ordinal) { UserNodeId };
        var truncated = page.Truncated || page.ScanTruncated;

        bool AddNode(MemoryGraphNode node)
        {
            if (known.Contains(node.Id))
            {
                return true;
            }

            if (nodes.Count >= maxNodes)
            {
                truncated = true;
                return false;
            }

            known.Add(node.Id);
            nodes.Add(node);
            return true;
        }

        bool AddGroup(string id, string kind, string label) => AddNode(new MemoryGraphNode(id, kind, label));

        void Link(string source, string target, string kind)
        {
            if (edges.Count >= maxEdges)
            {
                truncated = true;
                return;
            }

            edges.Add(new MemoryGraphEdge($"{kind}:{source}>{target}", source, target, kind));
        }

        var memories = 0;
        foreach (var entry in page.Items)
        {
            if (string.IsNullOrWhiteSpace(entry.MemoryId))
            {
                continue;
            }

            var memoryNodeId = "memory:" + entry.MemoryId;
            if (!AddNode(new MemoryGraphNode(memoryNodeId, "memory", Excerpt(entry.Detail))
                {
                    Category = entry.Category,
                    CreatedAt = entry.Timestamp
                }))
            {
                break;
            }

            memories++;
            Link(UserNodeId, memoryNodeId, "owns");

            if (!string.IsNullOrWhiteSpace(entry.Category) && AddGroup("category:" + entry.Category, "category", entry.Category))
            {
                Link(memoryNodeId, "category:" + entry.Category, "in_category");
            }

            foreach (var tag in entry.Tags ?? [])
            {
                if (AddGroup("tag:" + tag, "tag", tag))
                {
                    Link(memoryNodeId, "tag:" + tag, "tagged");
                }
            }

            if (entry.AgentId is { } agent
                && AddGroup("agent:" + agent.Value, "agent", string.IsNullOrWhiteSpace(entry.AgentName) ? agent.Value.ToString() : entry.AgentName))
            {
                Link(memoryNodeId, "agent:" + agent.Value, "written_by");
            }
        }

        return new MemoryGraphView(nodes, edges, new MemoryGraphTotals { Memories = memories }, truncated, null);
    }

    private static string Excerpt(string detail)
        => detail.Length <= 80 ? detail : detail[..80].TrimEnd() + "…";
}
