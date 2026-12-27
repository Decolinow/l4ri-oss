using Lari.AI.Core.Agents.Domain;
using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Memory.Ports;

/// <summary>
/// Optional automatic memory injection into the
/// agent's context assembly. Gated by <c>MemoryRankingPolicy.AutoInjectIntoContext</c>
/// — when enabled and the <c>search_memory</c> capability is authorized, searches
/// durable memory using the current turn's user input and appends a separately
/// marked, untrusted system message with the results, clamped to a token budget.
/// The marker lets context compaction discard durable memory before the agent's
/// base system instructions when the input budget is exhausted.
/// </summary>
public interface IMemoryContextInjector
{
    /// <param name="previousUserInput">
    /// The previous user message of the session, when the caller has one. A short current input (under
    /// <c>MemoryRetrievalLimits.FollowUpMaxChars</c> characters) is searched together with it, so a follow-up such as
    /// "and the other one?" still finds the memories the conversation is about. Ignored when the policy turns that off.
    /// It comes last so existing positional callers keep compiling.
    /// </param>
    /// <param name="alreadyPresentMemoryIds">
    /// The ids of memories that recalled-memory blocks already in the conversation's history carry. Those memories are left out of the
    /// new block, so the same text is not sent to the model again every turn; when nothing new remains, no block is built.
    /// </param>
    Task<ChatMessage?> BuildMemoryContextAsync(
        string tenantId,
        string userId,
        string userInput,
        string? sessionId,
        AgentId? agentId,
        CancellationToken cancellationToken = default,
        string? previousUserInput = null,
        IReadOnlyCollection<string>? alreadyPresentMemoryIds = null);

    /// <summary>
    /// Whether the runtime gives the recalled block to the model as the result of a <c>recall_memory</c> tool call, not as user
    /// text. False, the default, keeps it as user text.
    /// </summary>
    bool RecallsAsToolResult => false;

    /// <summary>
    /// Whether automatic recall is switched on for the agent. A stored recalled-memory block of an agent that no longer recalls
    /// memories automatically must not be resent to the model, so the runtime drops it from the loaded history. The default says
    /// yes, for an injector that cannot tell.
    /// </summary>
    Task<bool> IsAutoRecallEnabledAsync(
        string tenantId,
        AgentId? agentId,
        CancellationToken cancellationToken = default)
        => Task.FromResult(true);

    /// <summary>
    /// Whether every memory a stored recalled-memory block was built from still exists. A block whose memory was deleted (by the
    /// user, an erasure or a retention sweep) must not be resent to the model, so the runtime drops it from the loaded history.
    /// The default says yes, for an injector that cannot tell.
    /// </summary>
    Task<bool> AreStillRecallableAsync(
        string tenantId,
        IReadOnlyCollection<string> memoryIds,
        CancellationToken cancellationToken = default)
        => Task.FromResult(true);

    /// <summary>
    /// The ids among <paramref name="memoryIds"/> that were deleted, so the runtime can check a whole history at once. The default asks
    /// <see cref="AreStillRecallableAsync"/> once per id.
    /// </summary>
    async Task<IReadOnlyCollection<string>> GetDeletedMemoryIdsAsync(
        string tenantId,
        IReadOnlyCollection<string> memoryIds,
        CancellationToken cancellationToken = default)
    {
        var deleted = new List<string>();
        foreach (var memoryId in memoryIds.Distinct(StringComparer.Ordinal))
        {
            if (!await AreStillRecallableAsync(tenantId, [memoryId], cancellationToken).ConfigureAwait(false))
            {
                deleted.Add(memoryId);
            }
        }

        return deleted;
    }
}
