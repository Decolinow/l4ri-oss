using Microsoft.Extensions.AI;
using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// A provider that signs reasoning (Anthropic thinking blocks) binds each signature to the whole request prefix
/// before it. A compaction rewrites that prefix, so every signed block kept in the in-run message list is stale from then
/// on. The runtime clears the signed payload at compaction, once, so no later request of the run carries it (a drop in
/// the client would only cover one request, and the stale payload would come back in the next round).
/// </summary>
public static class ThinkingReplay
{
    // Conventions shared with the model clients (they do not reference the runtime, so these are plain strings):
    // the service a client answers when it can withhold a declared tool until the conversation offers it,
    internal const string DeferredToolsServiceKey = "lari.tools.deferred";
    // the AITool property that withholds it, and
    internal const string DeferLoadingKey = "lari.tool.defer_loading";
    // the FunctionResultContent property naming the withheld tools offered from that result on.
    internal const string ToolAdditionsKey = "lari.tool.additions";

    // The AITool property marking a withheld tool appended after the conversation offered it (skill tools beside tool search).
    internal const string AppendedKey = "lari.tool.appended";

    // The AITool property marking a tool the model finds through the provider's tool search.
    internal const string SearchDeferredKey = "lari.tool.search_deferred";

    // The note a model client puts on its response when the provider refused the replayed blocks and it sent the request without them.
    internal const string BlocksRefusedKey = "lari.anthropic.thinking_blocks_dropped";

    // AIContent.AdditionalProperties key of a signed reasoning block: the system prompt and tool list it was produced for.
    private const string PrefixKey = "lari.reasoning.signed_prefix";

    /// <summary>Identifies the part of the request prefix that comes before the messages: system prompt and tools, in order.</summary>
    internal static string Fingerprint(string? systemPrompt, IEnumerable<AIFunction> tools)
    {
        var text = new StringBuilder(systemPrompt);
        foreach (var tool in tools)
        {
            // Appending a withheld tool is not a change for the provider, so it does not invalidate earlier reasoning.
            if (tool.AdditionalProperties.ContainsKey(AppendedKey))
            {
                continue;
            }

            text.Append('\0').Append(tool.Name).Append('\0').Append(tool.Description).Append('\0').Append(tool.JsonSchema.GetRawText());
            // Turning deferred loading on or off is a change of the tool list for the provider too.
            if (tool.AdditionalProperties.ContainsKey(DeferLoadingKey))
            {
                text.Append("\0deferred");
            }

            if (tool.AdditionalProperties.ContainsKey(SearchDeferredKey))
            {
                text.Append("\0search");
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>Records on a signed reasoning block what it was signed against.</summary>
    internal static void Stamp(TextReasoningContent reasoning, string fingerprint)
    {
        if (reasoning.ProtectedData is not null)
        {
            (reasoning.AdditionalProperties ??= [])[PrefixKey] = fingerprint;
        }
    }

    /// <summary>
    /// A later turn can offer other tools or another system prompt (a turn that cannot ask the user has no question tool): the
    /// provider would refuse the blocks signed with the old ones. Clears the payload of the stamped blocks that do not match
    /// <paramref name="fingerprint"/>; a block with no stamp is kept.
    /// </summary>
    internal static void ResetSignedElsewhere(IReadOnlyList<ChatMessage> messages, string fingerprint) =>
        Reset(messages, reasoning => reasoning.AdditionalProperties?.TryGetValue(PrefixKey, out var signed) == true
            && signed?.ToString() != fingerprint);

    /// <summary>
    /// Replaces every reasoning content that carries a signed payload in <paramref name="messages"/> by one without it
    /// (the readable reasoning text stays). The content is replaced, not changed, because the same instance can also be
    /// held by a stored message record. Returns how many payloads were cleared.
    /// </summary>
    public static int Reset(IReadOnlyList<ChatMessage> messages) => Reset(messages, _ => true);

    private static int Reset(IReadOnlyList<ChatMessage> messages, Func<TextReasoningContent, bool> isStale)
    {
        var cleared = 0;
        foreach (var message in messages)
        {
            for (var index = 0; index < message.Contents.Count; index++)
            {
                if (message.Contents[index] is TextReasoningContent { ProtectedData: not null } reasoning && isStale(reasoning))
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
