using Lari.AI.Core.Memory.Domain;

namespace Lari.AI.Core.Memory.Graph;

/// <summary>
/// Called by the memory service after a memory was saved, so the memory graph can queue its extraction. The memory service calls it
/// inside its own try and catch: whatever the hook does, saving a memory never fails because of it.
/// </summary>
public interface IMemoryGraphSaveHook
{
    /// <summary>
    /// Called after <paramref name="memory"/> was saved by the agent <paramref name="agentId"/> (<paramref name="agentName"/>), if known.
    /// </summary>
    Task OnMemorySavedAsync(UserMemory memory, string? agentId, string? agentName, CancellationToken cancellationToken);
}
