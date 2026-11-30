using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lari.AI.Providers.Pollinations.Transport;

internal sealed record PollinationsChatRequest(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("messages")] IReadOnlyList<PollinationsMessage> Messages)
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

    [JsonPropertyName("tools")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PollinationsTool>? Tools { get; init; }

    [JsonPropertyName("tool_choice")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? ToolChoice { get; init; }
}

internal sealed record PollinationsMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string? Content = null,
    [property: JsonPropertyName("tool_calls")] IReadOnlyList<PollinationsToolCall>? ToolCalls = null,
    [property: JsonPropertyName("tool_call_id")] string? ToolCallId = null);

internal sealed record PollinationsTool(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("function")] PollinationsFunction Function);

internal sealed record PollinationsFunction(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("parameters")] object? Parameters);

internal sealed record PollinationsToolCall(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("function")] PollinationsToolCallFunction Function);

internal sealed record PollinationsToolCallFunction(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("arguments")] string Arguments);

internal sealed record PollinationsCompletion(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("choices")] IReadOnlyList<PollinationsChoice>? Choices,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("usage")] PollinationsUsage? Usage);

internal sealed record PollinationsChoice(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("message")] PollinationsMessage? Message,
    [property: JsonPropertyName("finish_reason")] string? FinishReason);

internal sealed record PollinationsChunk(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("choices")] IReadOnlyList<PollinationsChunkChoice>? Choices,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("usage")] PollinationsUsage? Usage);

internal sealed record PollinationsChunkChoice(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("delta")] PollinationsDelta? Delta,
    [property: JsonPropertyName("finish_reason")] string? FinishReason);

internal sealed record PollinationsDelta(
    [property: JsonPropertyName("role")] string? Role,
    [property: JsonPropertyName("content")] string? Content,
    [property: JsonPropertyName("tool_calls")] IReadOnlyList<PollinationsToolCallDelta>? ToolCalls);

internal sealed record PollinationsToolCallDelta(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("function")] PollinationsToolCallFunctionDelta? Function);

internal sealed record PollinationsToolCallFunctionDelta(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("arguments")] string? Arguments);

internal sealed record PollinationsUsage(
    [property: JsonPropertyName("prompt_tokens")] int PromptTokens,
    [property: JsonPropertyName("completion_tokens")] int CompletionTokens,
    [property: JsonPropertyName("total_tokens")] int TotalTokens,
    [property: JsonPropertyName("prompt_tokens_details")] PollinationsUsageDetails? PromptDetails);

internal sealed record PollinationsUsageDetails(
    [property: JsonPropertyName("cached_tokens")] int? CachedTokens);

internal sealed record PollinationsImageResponse(
    [property: JsonPropertyName("data")] IReadOnlyList<PollinationsImageItem>? Data,
    [property: JsonPropertyName("usage")] PollinationsImageUsage? Usage = null);

internal sealed record PollinationsImageUsage(
    [property: JsonPropertyName("input_tokens")] long? InputTokens,
    [property: JsonPropertyName("output_tokens")] long? OutputTokens,
    [property: JsonPropertyName("total_tokens")] long? TotalTokens);

internal sealed record PollinationsImageItem(
    [property: JsonPropertyName("b64_json")] string? Base64,
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("revised_prompt")] string? RevisedPrompt,
    [property: JsonPropertyName("output_format")] string? OutputFormat);
