using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// A provider that signs reasoning (Anthropic thinking blocks) binds each signature to the whole request prefix
/// before it. A compaction rewrites that prefix, so every signed block kept in the in-run message list is stale from then
/// on. The runtime clears the signed payload at compaction, once, so no later request of the run carries it (a drop in
/// the client would only cover one request, and the stale payload would come back in the next round).
/// </summary>
public static class ThinkingReplay
{
    /// <summary>
    /// Replaces every reasoning content that carries a signed payload in <paramref name="messages"/> by one without it
    /// (the readable reasoning text stays). The content is replaced, not changed, because the same instance can also be
    /// held by a stored message record. Returns how many payloads were cleared.
    /// </summary>
    public static int Reset(IReadOnlyList<ChatMessage> messages)
    {
        var cleared = 0;
        foreach (var message in messages)
        {
            for (var index = 0; index < message.Contents.Count; index++)
            {
                if (message.Contents[index] is TextReasoningContent { ProtectedData: not null } reasoning)
                {
                    message.Contents[index] = new TextReasoningContent(reasoning.Text)
                    {
                        AdditionalProperties = reasoning.AdditionalProperties
                    };
                    cleared++;
                }
            }
        }

        return cleared;
    }
}
