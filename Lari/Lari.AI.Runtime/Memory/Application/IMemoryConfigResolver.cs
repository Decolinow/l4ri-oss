using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;

namespace Lari.AI.Runtime.Memory.Application;

/// <summary>
/// Resolves the effective memory configuration: an agent-bound
/// <see cref="MemoryPolicy"/> template &gt; module-derived tiers. Mirrors
/// <c>IRagSearchConfigResolver</c> for the memory surface.
/// </summary>
public interface IMemoryConfigResolver
{
    /// <summary>Returns the memory configuration in force for the tenant, and for the agent when given.</summary>
    ValueTask<MemoryConfig> ResolveAsync(
        string tenantId,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default);
}
