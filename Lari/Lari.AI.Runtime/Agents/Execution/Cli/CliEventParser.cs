using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>A sanitized observation extracted from a CLI JSON Lines event.</summary>
public sealed record CliObservation(
    string Kind,
    string? Id = null,
    string? Text = null,
    string? ItemType = null,
    string? FinishReason = null)
{
    /// <summary>Token usage carried by this event, normalized so each part is billed once.</summary>
    public Lari.AI.Core.Billing.Domain.TokenUsage? Usage { get; init; }

    /// <summary>
    /// Claude Code only: the usage of one model message as its stream reports it (`message_start` carries the input and cache parts, `message_delta`
    /// the output tokens so far). It is provisional: the final `result` line replaces it, and it is only billed when the attempt ended without one.
    /// </summary>
    public Lari.AI.Core.Billing.Domain.TokenUsage? MessageUsage { get; init; }

    /// <summary>
    /// A short, allow-listed failure code (for example <c>authentication_error</c>, <c>http_401</c>, <c>provider.free-limit</c>) on
    /// failure events. Never message text, so it is safe to log and to expose to operators.
    /// </summary>
    public string? ErrorCode { get; init; }
}

/// <summary>Parses the documented JSONL event envelopes from supported CLIs.</summary>
public static class CliEventParser
{
    /// <summary>
    /// Parses one line of the CLI's JSON output of the given kind. Returns <c>null</c> for a line that carries nothing to report.
    /// </summary>
    public static CliObservation? Parse(string executionKind, string line)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(line);

        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeValue)
            || typeValue.ValueKind != JsonValueKind.String)
            throw new JsonException("CLI event must be an object with a string type.");

        var type = typeValue.GetString();
        return executionKind switch
        {
            AgentExecutionKinds.Codex => ParseCodex(root, type),
            AgentExecutionKinds.ClaudeCode => ParseClaude(root, type),
            AgentExecutionKinds.OpenCode => ParseOpenCode(root, type),
            _ => throw new ArgumentException("Unsupported CLI execution kind.", nameof(executionKind))
        };
    }

    private static CliObservation? ParseCodex(JsonElement root, string? type)
    {
        if (type == "thread.started")
            return new("session", String(root, "thread_id"));
        if (type == "turn.completed")
        {
            // Codex input_tokens includes the cached portion; bill the cache part once, at its own rate.
            TokenUsage? usage = null;
            if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
            {
                var input = Int(u, "input_tokens");
                var cached = Math.Min(Int(u, "cached_input_tokens"), input);
                usage = new TokenUsage(input - cached, Int(u, "output_tokens"), cached,
                    ReasoningTokens: Int(u, "reasoning_output_tokens"));
            }
            return new("turn.completed") { Usage = usage };
        }
        if (type == "turn.failed")
        {
            var message = root.TryGetProperty("error", out var failure) && failure.ValueKind == JsonValueKind.Object ? String(failure, "message") : null;
            var status = message is null ? null : System.Text.RegularExpressions.Regex.Match(message, @"status (\d{3})");
            return new("turn.failed") { ErrorCode = status is { Success: true } ? "http_" + status.Groups[1].Value : "turn_failed" };
        }
        // Codex reports transient problems ("Reconnecting... 2/5") as error events and then carries on; only
        // turn.failed ends the turn, so these are notices rather than failures.
        if (type == "error") return new("notice");
        if (type is not ("item.started" or "item.updated" or "item.completed")) return null;
        if (!root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object)
            throw new JsonException("Codex item event must contain an item.");
        var itemType = String(item, "type");
        return new(type, String(item, "id"), itemType == "agent_message" ? String(item, "text") : null, itemType);
    }

    private static CliObservation? ParseClaude(JsonElement root, string? type)
    {
        if (type == "system" && String(root, "subtype") == "init")
            return new("session", String(root, "session_id"));
        if (type == "result")
        {
            // Claude input_tokens excludes cache reads and writes, so each part is already separate.
            TokenUsage? usage = null;
            if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                usage = new TokenUsage(Int(u, "input_tokens"), Int(u, "output_tokens"),
                    Int(u, "cache_read_input_tokens"), Int(u, "cache_creation_input_tokens"));
            var failed = root.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True;
            // With --json-schema the answer arrives as structured_output and result may be empty.
            var answer = String(root, "result");
            if (string.IsNullOrEmpty(answer) && root.TryGetProperty("structured_output", out var structured)
                && structured.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                answer = structured.GetRawText();
            return new(failed ? "turn.failed" : "turn.completed",
                String(root, "session_id"), answer, FinishReason: String(root, "stop_reason"))
            {
                Usage = usage,
                ErrorCode = failed ? SafeCode(String(root, "api_error_type") ?? String(root, "terminal_reason")) : null
            };
        }
        if (type == "stream_event" && root.TryGetProperty("event", out var raw) && raw.ValueKind == JsonValueKind.Object)
        {
            var eventType = String(raw, "type");
            if (eventType == "message_start" && raw.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
                && message.TryGetProperty("usage", out var startUsage) && startUsage.ValueKind == JsonValueKind.Object)
                return new("message.start") { MessageUsage = ClaudeMessageUsage(startUsage) };
            if (eventType == "message_delta" && raw.TryGetProperty("usage", out var deltaUsage) && deltaUsage.ValueKind == JsonValueKind.Object)
                return new("message.delta", String(root, "parent_tool_use_id"),
                    FinishReason: raw.TryGetProperty("delta", out var end) && end.ValueKind == JsonValueKind.Object ? String(end, "stop_reason") : null)
                {
                    MessageUsage = ClaudeMessageUsage(deltaUsage)
                };
        }

        if (type != "stream_event" || !root.TryGetProperty("event", out var evt)
            || evt.ValueKind != JsonValueKind.Object
            || !evt.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
            return null;
        if (String(delta, "type") != "text_delta") return null;
        return new("text.delta", String(root, "parent_tool_use_id"), String(delta, "text"));
    }

    private static CliObservation? ParseOpenCode(JsonElement root, string? type)
    {
        var session = String(root, "sessionID");
        if (type == "error")
            return new("error", session) { ErrorCode = SafeCode(root.TryGetProperty("error", out var failure) && failure.ValueKind == JsonValueKind.Object ? String(failure, "type") : null) };
        if (type is not ("text" or "reasoning" or "tool_use" or "step_start" or "step_finish"))
            return null;
        if (!root.TryGetProperty("part", out var part) || part.ValueKind != JsonValueKind.Object)
            throw new JsonException("OpenCode event must contain a part.");
        TokenUsage? usage = null;
        if (type == "step_finish" && part.TryGetProperty("tokens", out var tokens) && tokens.ValueKind == JsonValueKind.Object)
        {
            var cache = tokens.TryGetProperty("cache", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
            usage = new TokenUsage(Int(tokens, "input"), Int(tokens, "output"),
                cache.ValueKind == JsonValueKind.Object ? Int(cache, "read") : 0,
                cache.ValueKind == JsonValueKind.Object ? Int(cache, "write") : 0,
                Int(tokens, "reasoning"));
        }
        return new(type, String(part, "id"), type is "text" or "reasoning" ? String(part, "text") : null,
            session, type == "step_finish" ? String(part, "reason") : null) { Usage = usage };
    }

    internal static string SafeCode(string? code) =>
        code is { Length: > 0 and <= 48 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') ? code : "unknown";

    private static TokenUsage ClaudeMessageUsage(JsonElement usage) =>
        new(Int(usage, "input_tokens"), Int(usage, "output_tokens"), Int(usage, "cache_read_input_tokens"), Int(usage, "cache_creation_input_tokens"));

    private static int Int(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt64(out var number) ? (int)Math.Clamp(number, 0, int.MaxValue) : 0;

    private static string? String(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() : null;
}
