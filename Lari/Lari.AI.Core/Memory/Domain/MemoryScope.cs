using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Memory.Domain;

/// <summary>Who may recall the memories an agent saves.</summary>
public enum MemoryScope
{
    /// <summary>Every agent the user talks to (the default).</summary>
    Shared = 0,

    /// <summary>Only the agent that saved the memory.</summary>
    Agent = 1
}

/// <summary>
/// The rule every memory read follows. A memory with no <see cref="UserMemory.AgentScope"/> is visible to every agent of its user; a
/// memory with one is visible only to that agent, and to nobody that reads without naming an agent. The owner's own screens (list,
/// read by id, delete and erase) are not agent reads and see every memory of the user.
/// </summary>
public static class MemoryVisibility
{
    /// <summary>The scope value of an agent, or null for a reader that names no agent.</summary>
    public static string? ScopeOf(AgentId? agentId) => agentId?.Value.ToString();

    /// <summary>Whether a memory with <paramref name="memoryScope"/> may be returned to a reader of <paramref name="readerScope"/>.</summary>
    public static bool IsVisible(string? memoryScope, string? readerScope)
        => memoryScope is null || string.Equals(memoryScope, readerScope, StringComparison.Ordinal);
}
