using System.Text;
using System.Text.Json;
using Lari.AI.Providers.GoogleGemini.Http;
using Microsoft.Extensions.AI;

namespace Lari.AI.Providers.GoogleGemini.Wire;

/// <summary>What was read so far of one answer (a whole response, or the chunks of a stream).</summary>
internal sealed class GeminiAnswerState
{
    public string? ResponseId { get; set; }
    public string? ModelVersion { get; set; }
    public string? FinishReasonRaw { get; set; }
    public string? BlockReason { get; set; }
    public UsageDetails? Usage { get; set; }
    public List<GeminiSignature> Signatures { get; } = [];
    public int FunctionCalls { get; set; }
    public bool Blocked => !string.IsNullOrEmpty(BlockReason) && FinishReasonRaw is null;
}

/// <summary>
/// Reads <c>generateContent</c> answers (a whole body, or one chunk of the <c>alt=sse</c> stream, which has the same
/// shape). Every field is looked up tolerantly: an unknown field is ignored and a missing or differently typed one reads
/// as absent.
/// </summary>
internal static class GeminiChatResponseReader
{
    /// <summary>Reads one answer or chunk, appends its contents to <paramref name="contents"/> and updates <paramref name="state"/>.</summary>
    public static void Read(JsonElement root, GeminiAnswerState state, List<AIContent> contents)
    {
        state.ResponseId = GeminiJson.Str(root, "responseId") ?? state.ResponseId;
        state.ModelVersion = GeminiJson.Str(root, "modelVersion") ?? state.ModelVersion;

        if (GeminiJson.Prop(root, "promptFeedback") is { ValueKind: JsonValueKind.Object } feedback
            && GeminiJson.Str(feedback, "blockReason") is { Length: > 0 } block
            && !block.StartsWith("BLOCK_REASON_UNSPECIFIED", StringComparison.Ordinal))
        {
            state.BlockReason = block;
        }

        if (GeminiJson.Items(root, "candidates").FirstOrDefault() is { ValueKind: JsonValueKind.Object } candidate)
        {
            if (GeminiJson.Str(candidate, "finishReason") is { Length: > 0 } finish
                && !finish.StartsWith("FINISH_REASON_UNSPECIFIED", StringComparison.Ordinal))
            {
                state.FinishReasonRaw = finish;
            }

            if (GeminiJson.Prop(candidate, "content") is { ValueKind: JsonValueKind.Object } content)
            {
                foreach (var part in GeminiJson.Items(content, "parts"))
                {
                    ReadPart(part, state, contents);
                }
            }
        }

        if (GeminiJson.Prop(root, "usageMetadata") is { ValueKind: JsonValueKind.Object } usage)
        {
            state.Usage = ReadUsage(usage);
        }
    }

    private static void ReadPart(JsonElement part, GeminiAnswerState state, List<AIContent> contents)
    {
        var signature = GeminiJson.Str(part, "thoughtSignature", "thought_signature");
        var isThought = GeminiJson.Prop(part, "thought") is { ValueKind: JsonValueKind.True };
        var text = GeminiJson.Str(part, "text");

        if (GeminiJson.Prop(part, "functionCall", "function_call") is { ValueKind: JsonValueKind.Object } call)
        {
            var name = GeminiJson.Str(call, "name") ?? string.Empty;
            var id = GeminiJson.Str(call, "id");
            var arguments = GeminiJson.Prop(call, "args") is { ValueKind: JsonValueKind.Object } args
                ? JsonSerializer.Deserialize<Dictionary<string, object?>>(args.GetRawText())
                : null;
            contents.Add(new FunctionCallContent(
                string.IsNullOrWhiteSpace(id) ? GeminiChatRequestBuilder.GeneratedCallIdPrefix + Guid.NewGuid().ToString("N")[..12] : id,
                name,
                arguments));
            if (signature is not null)
            {
                state.Signatures.Add(new GeminiSignature(GeminiSignature.FunctionCall, state.FunctionCalls, signature));
            }

            state.FunctionCalls++;
            return;
        }

        if (GeminiJson.Prop(part, "inlineData", "inline_data") is { ValueKind: JsonValueKind.Object } inline
            && GeminiJson.Str(inline, "data") is { Length: > 0 } data
            && GeminiJson.Str(inline, "mimeType", "mime_type") is { Length: > 0 } mime)
        {
            try
            {
                contents.Add(new DataContent(Convert.FromBase64String(data), mime));
            }
            catch (FormatException)
            {
                // A damaged inline part costs that part only.
            }
        }

        if (isThought)
        {
            if (!string.IsNullOrEmpty(text))
            {
                contents.Add(new TextReasoningContent(text));
            }
        }
        else if (!string.IsNullOrEmpty(text))
        {
            contents.Add(new TextContent(text));
        }

        if (signature is not null)
        {
            // On a text part, a thought part or an empty trailing part: the last one is replayed on the last text part.
            state.Signatures.Add(new GeminiSignature(GeminiSignature.Text, 0, signature));
        }
    }

    /// <summary>
    /// Token counts. <c>promptTokenCount</c> includes the cached tokens, so the input excludes them (they are billed at the
    /// cache rate); <c>candidatesTokenCount</c> excludes the thinking tokens, which are billed as output, so the output adds
    /// them. Tokens the model spent on its tool prompts count as input.
    /// </summary>
    public static UsageDetails? ReadUsage(JsonElement usage)
    {
        var prompt = GeminiJson.Long(usage, "promptTokenCount", "prompt_token_count");
        var candidates = GeminiJson.Long(usage, "candidatesTokenCount", "candidates_token_count");
        var cached = GeminiJson.Long(usage, "cachedContentTokenCount", "cached_content_token_count");
        var thoughts = GeminiJson.Long(usage, "thoughtsTokenCount", "thoughts_token_count");
        var toolUse = GeminiJson.Long(usage, "toolUsePromptTokenCount", "tool_use_prompt_token_count");
        var total = GeminiJson.Long(usage, "totalTokenCount", "total_token_count");
        if (prompt is null && candidates is null && total is null)
        {
            return null;
        }

        var cachedTokens = Math.Min(cached ?? 0, prompt ?? long.MaxValue);
        var input = Math.Max(0, (prompt ?? 0) - cachedTokens) + (toolUse ?? 0);
        var output = (candidates ?? 0) + (thoughts ?? 0);
        return new UsageDetails
        {
            InputTokenCount = input,
            OutputTokenCount = output,
            CachedInputTokenCount = cached is null ? null : cachedTokens,
            ReasoningTokenCount = thoughts,
            TotalTokenCount = total ?? (prompt ?? 0) + (toolUse ?? 0) + output
        };
    }

    /// <summary>
    /// Maps the finish reason. A safety or policy refusal is <see cref="ChatFinishReason.ContentFilter"/> (as for the other
    /// providers); a protocol failure of the model keeps its raw value, lower-cased, so it is never taken for a tool call.
    /// </summary>
    public static ChatFinishReason? MapFinish(GeminiAnswerState state)
    {
        if (state.Blocked)
        {
            return ChatFinishReason.ContentFilter;
        }

        return state.FinishReasonRaw switch
        {
            null => null,
            "STOP" => state.FunctionCalls > 0 ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop,
            "MAX_TOKENS" => ChatFinishReason.Length,
            var reason when GeminiSafety.MentionsSafety(reason) => ChatFinishReason.ContentFilter,
            var reason => new ChatFinishReason(reason.ToLowerInvariant())
        };
    }

    /// <summary>The note the answer leaves for a block or an unusual finish reason.</summary>
    public static void AddNotes(GeminiAnswerState state, AdditionalPropertiesDictionary notes)
    {
        if (state.BlockReason is not null)
        {
            notes["lari.gemini.block_reason"] = state.BlockReason;
        }

        if (state.FinishReasonRaw is not (null or "STOP" or "MAX_TOKENS"))
        {
            notes["lari.gemini.finish_reason"] = state.FinishReasonRaw;
        }
    }

    /// <summary>The signature envelope of an answer, as a reasoning content, or null when the service sent no signature.</summary>
    public static TextReasoningContent? SignatureContent(GeminiAnswerState state, string text = "")
        => state.Signatures.Count == 0
            ? null
            : new TextReasoningContent(text) { ProtectedData = GeminiSignatureEnvelope.Pack(state.Signatures) };

    /// <summary>Joins the thought summaries and the signature envelope of a whole answer into one reasoning content, placed first.</summary>
    public static void FoldReasoning(List<AIContent> contents, GeminiAnswerState state)
    {
        var summary = new StringBuilder();
        foreach (var reasoning in contents.OfType<TextReasoningContent>().ToList())
        {
            summary.Append(reasoning.Text);
            contents.Remove(reasoning);
        }

        if (summary.Length > 0 || state.Signatures.Count > 0)
        {
            var folded = state.Signatures.Count == 0
                ? new TextReasoningContent(summary.ToString())
                : SignatureContent(state, summary.ToString())!;
            contents.Insert(0, folded);
        }
    }
}
