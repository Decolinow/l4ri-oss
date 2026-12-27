using System.Text.Json.Serialization;

namespace Lari.AI.Providers.ZAI.Transport;

internal sealed record ZAIRequest(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("messages")] IReadOnlyList<ZAIMessageBody> Messages)
{
    [JsonPropertyName("stream")]
    public bool Stream { get; init; }

    [JsonPropertyName("max_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxTokens { get; init; }

    [JsonPropertyName("temperature")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Temperature { get; init; }

    [JsonPropertyName("top_p")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? TopP { get; init; }

    [JsonPropertyName("top_k")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TopK { get; init; }

    [JsonPropertyName("tools")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ZAITool>? Tools { get; init; }

    [JsonPropertyName("tool_choice")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? ToolChoice { get; init; }

    [JsonPropertyName("thinking")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ZAIThinking? Thinking { get; init; }

    [JsonPropertyName("response_format")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ZAIResponseFormat? ResponseFormat { get; init; }
}

internal sealed record ZAIResponseFormat(
    [property: JsonPropertyName("type")] string Type);

internal sealed record ZAIThinking(
    [property: JsonPropertyName("type")] string Type);

internal sealed record ZAIMessageBody(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string? Content = null,
    [property: JsonPropertyName("tool_calls")] IReadOnlyList<ZAIToolCall>? ToolCalls = null,
    [property: JsonPropertyName("tool_call_id")] string? ToolCallId = null,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("reasoning_content")] string? ReasoningContent = null);

internal sealed record ZAITool(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("function")] ZAIFunction Function);

internal sealed record ZAIFunction(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("parameters")] object? Parameters = null);

internal sealed record ZAIToolCall(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("function")] ZAIToolCallFunction Function);

internal sealed record ZAIToolCallFunction(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("arguments")] string Arguments);

// --- Non-streaming response ---

internal sealed record ZAICompletion(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("choices")] IReadOnlyList<ZAICompletionChoice> Choices,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("usage")] ZAIUsage? Usage);

internal sealed record ZAICompletionChoice(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("message")] ZAIMessageBody? Message,
    [property: JsonPropertyName("finish_reason")] string? FinishReason);

// --- Streaming chunk ---

internal sealed record ZAIChunk(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("choices")] IReadOnlyList<ZAIChunkChoice> Choices,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("usage")] ZAIUsage? Usage,
    // A failure after the stream has started arrives as an "error" object inside a
    // normal data line, not as an HTTP status.
    [property: JsonPropertyName("error")] ZAIErrorDetail? Error = null);

internal sealed record ZAIErrorDetail(
    [property: JsonPropertyName("code")] System.Text.Json.JsonElement? Code,
    [property: JsonPropertyName("message")] string? Message);

internal sealed record ZAIChunkChoice(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("delta")] ZAIDelta Delta,
    [property: JsonPropertyName("finish_reason")] string? FinishReason);

internal sealed record ZAIDelta(
    [property: JsonPropertyName("role")] string? Role,
    [property: JsonPropertyName("content")] string? Content,
    // GLM's OpenAI-compatible streaming delta reports thinking text under
    // "reasoning_content" (DeepSeek-style naming), not OpenRouter's
    // "reasoning". Z.ai does not document an opaque replay blob for it, so
    // unlike OpenRouter/Bedrock/Vertex there is nothing to round-trip back.
    [property: JsonPropertyName("reasoning_content")] string? ReasoningContent = null,
    [property: JsonPropertyName("tool_calls")] IReadOnlyList<ZAIToolCallDelta>? ToolCalls = null);

internal sealed record ZAIToolCallDelta(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("function")] ZAIToolCallFunctionDelta? Function);

internal sealed record ZAIToolCallFunctionDelta(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("arguments")] string? Arguments);

// --- Usage ---

internal sealed record ZAIUsage(
    [property: JsonPropertyName("prompt_tokens")] int PromptTokens,
    [property: JsonPropertyName("completion_tokens")] int CompletionTokens,
    [property: JsonPropertyName("total_tokens")] int TotalTokens,
    [property: JsonPropertyName("prompt_tokens_details")] ZAIUsageDetails? PromptDetails = null,
    [property: JsonPropertyName("completion_tokens_details")] ZAIUsageDetails? CompletionDetails = null);

internal sealed record ZAIUsageDetails(
    [property: JsonPropertyName("cached_tokens")] int? CachedTokens = null,
    [property: JsonPropertyName("reasoning_tokens")] int? ReasoningTokens = null);
