using Lari.AI.Core.Agents.Ports;

namespace Lari.AI.Core.Agents.Domain;

/// <summary>
/// The one rule that names an agent on a screen that only kept its id: the usage analytics and the run history both use it, so the two
/// screens never disagree. The agent store is asked first, so a rename shows at once; an agent that is no longer there is shown by the
/// name that was written next to the usage row or the run (the snapshot) and flagged deleted; with no snapshot the label has no name
/// (a client shows "unknown agent" and <see cref="ShortId"/>, never the raw id).
/// </summary>
public static class AgentLabelResolver
{
    /// <summary>The name and deleted flag of an agent. <paramref name="currentName"/> is null when the agent store does not know the agent.</summary>
    public static (string? Name, bool Deleted) Resolve(string? currentName, string? snapshotName)
    {
        if (!string.IsNullOrWhiteSpace(currentName)) return (currentName.Trim(), false);
        return (string.IsNullOrWhiteSpace(snapshotName) ? null : snapshotName.Trim(), true);
    }

    /// <summary>The first eight characters of an agent id, for the label of an agent nobody knows the name of.</summary>
    public static string ShortId(string agentId) => agentId.Length <= 8 ? agentId : agentId[..8];

    /// <summary>
    /// Labels every agent in <paramref name="snapshots"/> (agent id to the name stored with its usage or run, null when none) with
    /// <see cref="Resolve"/>, asking <paramref name="agents"/> once per id. Without a registry, with an id that is not a guid, or when the
    /// registry cannot answer for an agent, nothing is known about its existence: the snapshot is used and the agent is not flagged deleted
    /// (an agent store that fails must not hide the usage or the runs).
    /// </summary>
    public static async ValueTask<IReadOnlyDictionary<string, (string? Name, bool Deleted)>> ResolveAsync(
        IAgentRegistry? agents,
        string tenantId,
        IEnumerable<KeyValuePair<string, string?>> snapshots,
        CancellationToken cancellationToken = default)
    {
        var labels = new Dictionary<string, (string? Name, bool Deleted)>(StringComparer.Ordinal);
        foreach (var (id, snapshot) in snapshots)
        {
            if (labels.ContainsKey(id)) continue;
            if (agents is null || !Guid.TryParse(id, out var guid))
            {
                labels[id] = (string.IsNullOrWhiteSpace(snapshot) ? null : snapshot.Trim(), false);
                continue;
            }

            try
            {
                var current = (await agents.GetAsync(new AgentId(guid), tenantId, null, cancellationToken).ConfigureAwait(false))?.Name;
                labels[id] = Resolve(current, snapshot);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                labels[id] = (string.IsNullOrWhiteSpace(snapshot) ? null : snapshot.Trim(), false);
            }
        }

        return labels;
    }
}
