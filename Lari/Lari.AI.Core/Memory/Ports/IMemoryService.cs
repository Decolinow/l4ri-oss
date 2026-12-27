using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;

namespace Lari.AI.Core.Memory.Ports;

/// <summary>
/// Long-term memory of a user: save, search, read, delete and erase. Every call is scoped to a tenant and a user, and a memory of one user
/// is never returned for another. The default implementation fans a call out to the tiers (full text, vector, graph) that are active for the
/// tenant; see the runtime <c>CompositeMemoryService</c> for how tiers, ranking policy and governance are resolved.
/// </summary>
/// <remarks>
/// Implementations throw <see cref="ArgumentException"/> for a blank tenant or user, and a <see cref="Lari.AI.Core.Shared.Errors.LariErrorCategory.PolicyDenied"/>
/// error when the tenant or agent has disabled long-term memory.
/// </remarks>
public interface IMemoryService
{
    /// <summary>
    /// Saves a memory in every active tier and returns it. A memory with the same normalized content (case and whitespace folded) that the user
    /// already holds is not stored twice: the existing one is returned. A command with an <see cref="SaveMemoryCommand.IdempotencyKey"/> is safe to retry.
    /// </summary>
    /// <param name="tenantId">The tenant that owns the memory.</param>
    /// <param name="userId">The user that owns the memory.</param>
    /// <param name="command">The memory to store. Text fields are trimmed; one over its length limit, or a blank required one, is rejected.</param>
    /// <param name="agentId">The agent that saves it, used to resolve the agent memory policy and recorded in the audit trail.</param>
    /// <param name="cancellationToken">Cancels the save.</param>
    /// <returns>The stored memory, or the existing duplicate.</returns>
    /// <exception cref="ArgumentException">A required field is blank or longer than its limit.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The importance is outside 1 to 5.</exception>
    /// <exception cref="InvalidOperationException">A tier failed after others succeeded; the tiers this attempt wrote were rolled back on a best-effort basis. A vector tier failure does not fail the save, it is queued for retry.</exception>
    Task<UserMemory> SaveAsync(
        string tenantId,
        string userId,
        SaveMemoryCommand command,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Searches the active tiers for memories of the user, ranks them by the resolved ranking policy and returns the best ones, best first.
    /// A tier that fails is skipped and the others still answer. The audit trail records the search.
    /// </summary>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="userId">The user whose memories are searched.</param>
    /// <param name="query">The search text. Required, at most 1000 characters; a longer or blank query throws <see cref="ArgumentException"/>.</param>
    /// <param name="sessionId">When not blank, restricts the search to the memories saved in that session; also used for usage attribution. Leave it empty to search every session of the user.</param>
    /// <param name="limit">The most results wanted, clamped to 1 and the policy maximum (20); the final policy top-K also caps it.</param>
    /// <param name="agentId">The agent searching, used to resolve the agent-bound memory policy.</param>
    /// <param name="cancellationToken">Cancels the search.</param>
    /// <returns>At most <paramref name="limit"/> results; empty when nothing matches. Scores are comparable within the list only.</returns>
    Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        string tenantId,
        string userId,
        string query,
        string? sessionId = null,
        int limit = 5,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the content of one memory of the user, keeping its id: every tier that holds it is rewritten (and embedded again) and
    /// the audit trail records the update. The memory counts as saved now.
    /// </summary>
    /// <returns>The updated memory, or <see langword="null"/> when the user holds no memory with that id.</returns>
    /// <exception cref="NotSupportedException">The implementation cannot update memories (the default).</exception>
    Task<UserMemory?> UpdateAsync(
        string tenantId,
        string userId,
        string memoryId,
        UpdateMemoryCommand command,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This memory service cannot update memories.");

    /// <summary>
    /// Deletes one memory from every tier, whether or not the tier module is still enabled, and removes its queued vector writes and graph data.
    /// </summary>
    /// <returns><see langword="true"/> when at least one tier held and deleted it; <see langword="false"/> when none did.</returns>
    /// <exception cref="MemoryEraseIncompleteException">A tier could not delete it. The audit entry stays live, so the memory is still listed and the call can be retried.</exception>
    Task<bool> DeleteAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default);

    /// <summary>Reads one live memory of a user with its full content, or <see langword="null"/> when it does not exist or no backend can read by id.</summary>
    Task<UserMemory?> GetAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the memories a user has saved and not deleted, newest first, as audit entries: the entry carries the
    /// memory id and an excerpt, not the full memory content. Requires an audit store.
    /// </summary>
    Task<IReadOnlyList<MemoryAuditEntry>> ListByUserAsync(
        string tenantId,
        string userId,
        int limit = 200,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes every live memory of a user from every backend and returns how many were deleted. Requires an audit
    /// store, which is where the user's memories are enumerated from.
    /// </summary>
    Task<int> DeleteAllForUserAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default);
}
