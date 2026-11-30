using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.Anthropic.Models;
using Lari.AI.Testing.Http;

namespace Lari.AI.Providers.Anthropic.Tests.Live;

/// <summary>
/// A local stand-in for the Anthropic API, used only by the dry run of the live suite. It speaks the documented wire
/// shapes (models page, messages with usage, SSE stream, tool use, thinking with a signature, prompt caching, error
/// bodies with a <c>request-id</c> header) so the whole suite, including its assertions and its cost guard, can be
/// validated without a key and without a network. It is deliberately strict where the real API is strict (forced tool
/// choice on restricted models, a manual thinking budget on Claude 5, a modified thinking signature, a missing or wrong
/// key), so an adapter regression shows up in the dry run too. It is a model of the documented behavior, not a proof of it.
/// </summary>
internal sealed class FakeAnthropicUpstream
{
    public const string ValidKey = "sk-ant-dryrun-0000000000000000";
    public const string Signature = "dryrun-signature-AbCdEf0123456789";
    private const int CacheMinimumTokens = 512;

    private readonly Dictionary<string, int> _cache = [];
    private int _sequence;

    public FakeAnthropicUpstream()
    {
        Handler = new FakeHttpMessageHandler(_ => Respond(Last()));
    }

    public FakeHttpMessageHandler Handler { get; }

    private RecordedRequest Last()
    {
        lock (Handler.Requests) return Handler.Requests[^1];
    }

    private HttpResponseMessage Respond(RecordedRequest request)
    {
        if (request.Header("x-api-key") != ValidKey)
            return Error(HttpStatusCode.Unauthorized, "authentication_error", "invalid x-api-key");
        if (string.IsNullOrEmpty(request.Header("anthropic-version")))
            return Error(HttpStatusCode.BadRequest, "invalid_request_error", "anthropic-version: header is required");
        var path = request.Uri?.AbsolutePath ?? string.Empty;
        if (request.Method == HttpMethod.Get && path == "/v1/models") return Models();
        if (request.Method == HttpMethod.Post && path == "/v1/messages") return Messages(request.Body);
        return Error(HttpStatusCode.NotFound, "not_found_error", "Not Found");
    }

    private HttpResponseMessage Models()
    {
        const string body = """
            {"data":[
            {"type":"model","id":"claude-haiku-5-5","display_name":"Claude Haiku 5.5","created_at":"2026-09-01T00:00:00Z","max_input_tokens":200000,"max_tokens":64000,"lifecycle":"active","capabilities":{"thinking":{"supported":true,"types":{"adaptive":{"supported":true},"enabled":{"supported":false},"disabled":{"supported":true}}},"effort":{"supported":true,"low":{"supported":true},"medium":{"supported":true}}}},
            {"type":"model","id":"claude-sonnet-5-5","display_name":"Claude Sonnet 5.5","created_at":"2026-09-01T00:00:00Z","max_input_tokens":1000000,"max_tokens":64000,"lifecycle":"active","capabilities":{"image_input":{"supported":true},"thinking":{"supported":true,"types":{"adaptive":{"supported":true},"enabled":{"supported":false},"disabled":{"supported":false}}},"effort":{"supported":true,"low":{"supported":true},"medium":{"supported":true},"high":{"supported":true}}}},
            {"type":"model","id":"claude-opus-5-5","display_name":"Claude Opus 5.5","created_at":"2026-09-01T00:00:00Z","max_input_tokens":1000000,"max_tokens":64000,"lifecycle":"active"},
            {"type":"model","id":"claude-sonnet-4-5-20250929","display_name":"Claude Sonnet 4.5","created_at":"2025-09-29T00:00:00Z","max_input_tokens":200000,"max_tokens":64000,"lifecycle":"deprecated","deprecated_at":"2026-08-01T00:00:00Z"}
            ],"has_more":false,"first_id":"claude-haiku-5-5","last_id":"claude-sonnet-4-5-20250929"}
            """;
        return WithRequestId(HttpResponses.Json(HttpStatusCode.OK, body));
    }

    private static readonly HashSet<string> KnownModels =
        ["claude-haiku-5-5", "claude-sonnet-5-5", "claude-opus-5-5", "claude-fable-5-2", "claude-sonnet-4-5-20250929"];

    private HttpResponseMessage Messages(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var model = root.GetProperty("model").GetString() ?? string.Empty;
        if (!KnownModels.Contains(model))
            return Error(HttpStatusCode.NotFound, "not_found_error", $"model: {model}");
        if (!root.TryGetProperty("max_tokens", out var max) || max.GetInt32() < 1)
            return Error(HttpStatusCode.BadRequest, "invalid_request_error", "max_tokens: field required");
        var rules = AnthropicModelRules.For(model);
        if (root.TryGetProperty("tool_choice", out var choice) && choice.GetProperty("type").GetString() is "any" or "tool"
            && rules.ForcedToolChoice == false)
            return Error(HttpStatusCode.BadRequest, "invalid_request_error", "tool_choice: forced tool choice is not supported for this model");
        var thinking = root.TryGetProperty("thinking", out var t) ? t : default;
        if (thinking.ValueKind == JsonValueKind.Object && thinking.GetProperty("type").GetString() == "enabled" && rules.ThinkingEnabled == false)
            return Error(HttpStatusCode.BadRequest, "invalid_request_error", "thinking.type: \"enabled\" is not supported for this model");
        if (root.TryGetProperty("temperature", out _) && AnthropicModelRules.IsClaude5(model))
            return Error(HttpStatusCode.BadRequest, "invalid_request_error", "temperature is not supported for this model");

        var messages = root.GetProperty("messages").EnumerateArray().ToList();
        var maxTokens = max.GetInt32();
        var wantsThinking = thinking.ValueKind == JsonValueKind.Object && thinking.GetProperty("type").GetString() == "adaptive";
        var summarized = wantsThinking && thinking.TryGetProperty("display", out var display) && display.GetString() == "summarized";

        // A replayed thinking block must carry the signature the upstream issued.
        foreach (var message in messages)
        {
            if (message.GetProperty("role").GetString() != "assistant" || message.GetProperty("content").ValueKind != JsonValueKind.Array) continue;
            foreach (var block in message.GetProperty("content").EnumerateArray())
                if (block.GetProperty("type").GetString() == "thinking"
                    && (!block.TryGetProperty("signature", out var signature) || signature.GetString() != Signature))
                    return Error(HttpStatusCode.BadRequest, "invalid_request_error", "messages.1.content.0: Invalid `signature` in `thinking` block");
        }

        var system = root.TryGetProperty("system", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() ?? string.Empty : string.Empty;
        var lastText = LastUserText(messages[^1]);
        var hasToolResult = messages[^1].GetProperty("content").ValueKind == JsonValueKind.Array
            && messages[^1].GetProperty("content").EnumerateArray().Any(b => b.GetProperty("type").GetString() == "tool_result");
        var hasTools = root.TryGetProperty("tools", out var tools) && tools.GetArrayLength() > 0;

        var content = new List<object>();
        string stop;
        var thinkingTokens = 0;
        var outputTokens = 3;
        if (wantsThinking && (hasTools && !hasToolResult || summarized || lastText.Contains("17*23", StringComparison.Ordinal)))
        {
            // Claude 5 thinks by default; with display "summarized" the thinking text is returned, otherwise it is omitted.
            thinkingTokens = 96;
            content.Add(new { type = "thinking", thinking = summarized ? "17 times 23 is 17 times 20 plus 17 times 3: 340 plus 51." : string.Empty, signature = Signature });
        }

        if (hasTools && !hasToolResult)
        {
            content.Add(new { type = "tool_use", id = "toolu_dryrun_01", name = "get_time", input = new { } });
            stop = "tool_use";
            outputTokens = 40;
        }
        else if (hasToolResult)
        {
            content.Add(new { type = "text", text = "The time is 2026-01-01T00:00:00Z." });
            stop = "end_turn";
            outputTokens = 14;
        }
        else if (lastText.Contains("17*23", StringComparison.Ordinal) || lastText.Contains("multiply", StringComparison.OrdinalIgnoreCase))
        {
            content.Add(new { type = "text", text = lastText.Contains("17*23", StringComparison.Ordinal) ? "17 * 23 = 391." : "782." });
            stop = "end_turn";
            outputTokens = 12;
        }
        else
        {
            content.Add(new { type = "text", text = "ok" });
            stop = "end_turn";
        }

        outputTokens += thinkingTokens;
        if (outputTokens > maxTokens)
        {
            // Like the real API: thinking counts against max_tokens.
            outputTokens = maxTokens;
            stop = "max_tokens";
        }

        // Usage: the prompt is estimated from its characters (about 4 per token); a cache_control request caches the system prompt.
        var systemTokens = system.Length / 4;
        var otherTokens = Math.Max(1, (json.Length - system.Length) / 4);
        var cachingRequested = root.TryGetProperty("cache_control", out var cacheControl);
        var oneHour = cachingRequested && cacheControl.TryGetProperty("ttl", out var ttl) && ttl.GetString() == "1h";
        int cacheRead = 0, cacheWrite = 0, input = systemTokens + otherTokens;
        if (cachingRequested && systemTokens >= CacheMinimumTokens)
        {
            var key = model + "|" + system;
            if (_cache.ContainsKey(key)) cacheRead = systemTokens;
            else
            {
                _cache[key] = systemTokens;
                cacheWrite = systemTokens;
            }

            input = otherTokens;
        }

        var usage = new Dictionary<string, object?>
        {
            ["input_tokens"] = input,
            ["cache_creation_input_tokens"] = cacheWrite,
            ["cache_read_input_tokens"] = cacheRead,
            ["cache_creation"] = new { ephemeral_5m_input_tokens = oneHour ? 0 : cacheWrite, ephemeral_1h_input_tokens = oneHour ? cacheWrite : 0 },
            ["output_tokens"] = outputTokens,
            ["service_tier"] = "standard",
            ["inference_geo"] = "global"
        };
        if (thinkingTokens > 0) usage["output_tokens_details"] = new { thinking_tokens = Math.Min(thinkingTokens, outputTokens) };

        var id = "msg_dryrun" + Interlocked.Increment(ref _sequence).ToString("D4");
        var wantsStream = root.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True;
        return WithRequestId(wantsStream
            ? Sse(id, model, content, stop, usage)
            : HttpResponses.Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                id, type = "message", role = "assistant", model, content, stop_reason = stop, stop_sequence = (string?)null, usage
            })));
    }

    private static string LastUserText(JsonElement message)
    {
        var content = message.GetProperty("content");
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? string.Empty;
        return string.Join(" ", content.EnumerateArray()
            .Where(b => b.GetProperty("type").GetString() == "text").Select(b => b.GetProperty("text").GetString()));
    }

    private static HttpResponseMessage Sse(string id, string model, List<object> content, string stop, Dictionary<string, object?> usage)
    {
        var frames = new StringBuilder();
        void Frame(string type, object data) => frames.Append("event: ").Append(type).Append("\ndata: ").Append(JsonSerializer.Serialize(data)).Append("\n\n");
        var startUsage = new Dictionary<string, object?>(usage) { ["output_tokens"] = 1 };
        startUsage.Remove("output_tokens_details");
        Frame("message_start", new
        {
            type = "message_start",
            message = new { id, type = "message", role = "assistant", model, content = Array.Empty<object>(), stop_reason = (string?)null, stop_sequence = (string?)null, usage = startUsage }
        });
        for (var index = 0; index < content.Count; index++)
        {
            var block = JsonSerializer.SerializeToElement(content[index]);
            switch (block.GetProperty("type").GetString())
            {
                case "thinking":
                    Frame("content_block_start", new { type = "content_block_start", index, content_block = new { type = "thinking", thinking = "", signature = "" } });
                    Frame("content_block_delta", new { type = "content_block_delta", index, delta = new { type = "thinking_delta", thinking = block.GetProperty("thinking").GetString() } });
                    Frame("content_block_delta", new { type = "content_block_delta", index, delta = new { type = "signature_delta", signature = Signature } });
                    break;
                case "tool_use":
                    Frame("content_block_start", new { type = "content_block_start", index, content_block = new { type = "tool_use", id = block.GetProperty("id").GetString(), name = block.GetProperty("name").GetString(), input = new { } } });
                    Frame("content_block_delta", new { type = "content_block_delta", index, delta = new { type = "input_json_delta", partial_json = "{}" } });
                    break;
                default:
                    Frame("content_block_start", new { type = "content_block_start", index, content_block = new { type = "text", text = "" } });
                    Frame("content_block_delta", new { type = "content_block_delta", index, delta = new { type = "text_delta", text = block.GetProperty("text").GetString() } });
                    break;
            }

            Frame("content_block_stop", new { type = "content_block_stop", index });
        }

        var deltaUsage = new Dictionary<string, object?> { ["output_tokens"] = usage["output_tokens"] };
        if (usage.TryGetValue("output_tokens_details", out var details)) deltaUsage["output_tokens_details"] = details;
        Frame("message_delta", new { type = "message_delta", delta = new { stop_reason = stop, stop_sequence = (string?)null }, usage = deltaUsage });
        Frame("message_stop", new { type = "message_stop" });
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(frames.ToString(), Encoding.UTF8, "text/event-stream") };
    }

    private HttpResponseMessage Error(HttpStatusCode status, string type, string message)
    {
        var requestId = $"req_dryrun{Interlocked.Increment(ref _sequence):D4}";
        var response = HttpResponses.Json(status, JsonSerializer.Serialize(new { type = "error", error = new { type, message }, request_id = requestId }));
        response.Headers.TryAddWithoutValidation("request-id", requestId);
        return response;
    }

    private HttpResponseMessage WithRequestId(HttpResponseMessage response)
    {
        response.Headers.TryAddWithoutValidation("request-id", $"req_dryrun{Interlocked.Increment(ref _sequence):D4}");
        return response;
    }
}
