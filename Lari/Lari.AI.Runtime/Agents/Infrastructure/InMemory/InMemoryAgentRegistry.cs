using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;

namespace Lari.AI.Runtime.Agents.Infrastructure.InMemory;

/// <summary>An agent registry that keeps agents in memory.</summary>
public sealed class InMemoryAgentRegistry : IMutableAgentRegistry, IAgentVersionHistory
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, List<AgentDefinition>> _agents = new();

    /// <summary>Creates the registry, optionally with agents.</summary>
    public InMemoryAgentRegistry(IEnumerable<AgentDefinition>? agents = null)
    {
        if (agents is null)
        {
            return;
        }

        foreach (var agent in agents)
        {
            Register(agent);
        }
    }

    /// <summary>Registers the agent, replacing one with the same identity.</summary>
    public void Register(AgentDefinition agent)
    {
        lock (_gate)
        {
            if (!_agents.TryGetValue(agent.Id.Value, out var versions))
            {
                versions = new List<AgentDefinition>();
                _agents[agent.Id.Value] = versions;
            }

            versions.Add(agent);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentDefinition>> ListVersionsAsync(
        AgentId agentId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            IReadOnlyList<AgentDefinition> result = _agents.TryGetValue(agentId.Value, out var versions)
                ? versions.Where(v => string.IsNullOrEmpty(v.TenantId) || v.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase))
                    .Reverse()
                    .ToArray()
                : [];
            return ValueTask.FromResult(result);
        }
    }

    /// <inheritdoc />
    public ValueTask RegisterAsync(
        AgentDefinition agent,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Register(agent);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<AgentDefinition?> GetAsync(
        AgentId agentId,
        string tenantId,
        AgentVersionId? versionId = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_agents.TryGetValue(agentId.Value, out var versions))
            {
                return ValueTask.FromResult<AgentDefinition?>(null);
            }

            // Only versions visible to the caller's tenant are candidates.
            var visible = versions.Where(v => string.IsNullOrEmpty(v.TenantId)
                || v.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase));

            if (versionId is not null)
            {
                return ValueTask.FromResult<AgentDefinition?>(
                    visible.FirstOrDefault(v => v.VersionId.Value == versionId.Value));
            }

            return ValueTask.FromResult<AgentDefinition?>(visible.LastOrDefault());
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentDefinition>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var result = _agents.Values
                .Select(v => v.Last())
                .Where(agent =>
                    string.IsNullOrWhiteSpace(agent.TenantId)
                    || agent.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            return ValueTask.FromResult<IReadOnlyList<AgentDefinition>>(result);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteAsync(
        AgentId agentId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_agents.TryGetValue(agentId.Value, out var versions)
                || !versions.Any(agent =>
                    agent.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)))
            {
                return ValueTask.FromResult(false);
            }

            return ValueTask.FromResult(_agents.Remove(agentId.Value));
        }
    }
}
