using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lari.AI.Providers.OpenRouter.Transport;

internal sealed record OpenRouterRequest(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("messages")] IReadOnlyList<OpenRouterMessageBody> Messages)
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
    public IReadOnlyList<OpenRouterTool>? Tools { get; init; }

    [JsonPropertyName("tool_choice")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? ToolChoice { get; init; }

    [JsonPropertyName("reasoning")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OpenRouterRequestReasoning? Reasoning { get; init; }

    [JsonPropertyName("response_format")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? ResponseFormat { get; init; }
}

internal sealed record OpenRouterRequestReasoning(
    [property: JsonPropertyName("effort")] string? Effort = null,
    [property: JsonPropertyName("enabled")] bool? Enabled = null);

internal sealed record OpenRouterMessageBody(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] object? Content = null,
    [property: JsonPropertyName("tool_calls")] IReadOnlyList<OpenRouterToolCall>? ToolCalls = null,
    [property: JsonPropertyName("tool_call_id")] string? ToolCallId = null,
    [property: JsonPropertyName("name")] string? Name = null,
    // A prior assistant turn's reasoning, round-tripped back to OpenRouter.
    // "reasoning" carries plain text; "reasoning_details" is an opaque,
    // provider-specific structure (e.g. OpenAI o-series' encrypted
    // reasoning) some models require back verbatim — kept as raw JSON.
    [property: JsonPropertyName("reasoning")] string? Reasoning = null,
    [property: JsonPropertyName("reasoning_details")] JsonElement? ReasoningDetails = null);

internal sealed record OpenRouterTool(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("function")] OpenRouterFunction Function);

internal sealed record OpenRouterFunction(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("parameters")] object? Parameters = null);

internal sealed record OpenRouterToolCall(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("function")] OpenRouterToolCallFunction Function);

internal sealed record OpenRouterToolCallFunction(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("arguments")] string Arguments);

// --- Non-streaming response ---

internal sealed record OpenRouterCompletion(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("choices")] IReadOnlyList<OpenRouterCompletionChoice> Choices,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("usage")] OpenRouterUsage? Usage);

internal sealed record OpenRouterCompletionChoice(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("message")] OpenRouterMessageBody? Message,
    [property: JsonPropertyName("finish_reason")] string? FinishReason);

// --- Streaming chunk ---

internal sealed record OpenRouterChunk(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("choices")] IReadOnlyList<OpenRouterChunkChoice> Choices,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("usage")] OpenRouterUsage? Usage,
    // A provider failure that happens after the stream has started arrives as an
    // "error" object inside a normal data line, not as an HTTP status.
    [property: JsonPropertyName("error")] OpenRouterErrorDetail? Error = null);

internal sealed record OpenRouterChunkChoice(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("delta")] OpenRouterDelta Delta,
    [property: JsonPropertyName("finish_reason")] string? FinishReason);

internal sealed record OpenRouterDelta(
    [property: JsonPropertyName("role")] string? Role,
    [property: JsonPropertyName("content")] string? Content,
    // OpenRouter's own unified field is "reasoning"; some upstream
    // passthroughs (DeepSeek-style) instead use "reasoning_content" —
    // whichever is present is used.
    [property: JsonPropertyName("reasoning")] string? Reasoning = null,
    [property: JsonPropertyName("reasoning_content")] string? ReasoningContent = null,
    [property: JsonPropertyName("reasoning_details")] JsonElement? ReasoningDetails = null,
    [property: JsonPropertyName("tool_calls")] IReadOnlyList<OpenRouterToolCallDelta>? ToolCalls = null);

internal sealed record OpenRouterToolCallDelta(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("function")] OpenRouterToolCallFunctionDelta? Function);

internal sealed record OpenRouterToolCallFunctionDelta(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("arguments")] string? Arguments);

// --- Usage ---

internal sealed record OpenRouterUsage(
    [property: JsonPropertyName("prompt_tokens")] int PromptTokens,
    [property: JsonPropertyName("completion_tokens")] int CompletionTokens,
    [property: JsonPropertyName("total_tokens")] int TotalTokens,
    [property: JsonPropertyName("prompt_tokens_details")] OpenRouterUsageDetails? PromptDetails = null,
    [property: JsonPropertyName("completion_tokens_details")] OpenRouterUsageDetails? CompletionDetails = null,
    // What OpenRouter charged for the call, in credits (one credit is one US dollar).
    [property: JsonPropertyName("cost")] decimal? Cost = null);

internal sealed record OpenRouterUsageDetails(
    [property: JsonPropertyName("cached_tokens")] int? CachedTokens = null,
    [property: JsonPropertyName("cache_write_tokens")] int? CacheWriteTokens = null,
    [property: JsonPropertyName("reasoning_tokens")] int? ReasoningTokens = null);

// --- Error ---

internal sealed record OpenRouterErrorResponse(
    [property: JsonPropertyName("error")] OpenRouterErrorDetail? Error);

internal sealed record OpenRouterErrorDetail(
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("code")] JsonElement? Code,
    [property: JsonPropertyName("type")] string? Type,
    // "error_type" is OpenRouter's own code; "raw" is the body of the upstream provider.
    [property: JsonPropertyName("metadata")] JsonElement? Metadata = null);

// --- Models ---

internal sealed record OpenRouterModelsResponse(
    [property: JsonPropertyName("data")] IReadOnlyList<OpenRouterModelData> Data);

internal sealed record OpenRouterModelData(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("context_length")] long? ContextLength,
    [property: JsonPropertyName("pricing")] OpenRouterModelPricing? Pricing,
    [property: JsonPropertyName("supported_parameters")] IReadOnlyList<string>? SupportedParameters,
    [property: JsonPropertyName("architecture")] OpenRouterModelArchitecture? Architecture = null);

internal sealed record OpenRouterModelArchitecture(
    [property: JsonPropertyName("input_modalities")] IReadOnlyList<string>? InputModalities);

internal sealed record OpenRouterModelPricing(
    [property: JsonPropertyName("prompt")] string? Prompt,
    [property: JsonPropertyName("completion")] string? Completion,
    [property: JsonPropertyName("request")] string? Request = null,
    [property: JsonPropertyName("image")] string? Image = null,
    [property: JsonPropertyName("input_cache_read")] string? InputCacheRead = null,
    [property: JsonPropertyName("input_cache_write")] string? InputCacheWrite = null,
    [property: JsonPropertyName("overrides")] IReadOnlyList<OpenRouterPricingOverride>? Overrides = null);

internal sealed record OpenRouterPricingOverride(
    [property: JsonPropertyName("min_prompt_tokens")] long? MinimumPromptTokens,
    [property: JsonPropertyName("prompt")] string? Prompt,
    [property: JsonPropertyName("completion")] string? Completion,
    [property: JsonPropertyName("input_cache_read")] string? InputCacheRead = null,
    [property: JsonPropertyName("input_cache_write")] string? InputCacheWrite = null);
