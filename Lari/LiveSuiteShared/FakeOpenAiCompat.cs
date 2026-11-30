using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Testing.Http;

namespace Lari.AI.LiveSuites;

/// <summary>
/// Builds the OpenAI-compatible bodies that the dry runs of the OpenRouter, Z.AI and Pollinations suites answer with:
/// a completion, an SSE stream, a tool call, an embedding and an error. These are the adapters' own assumption of the
/// wire shape (taken from their fake-handler tests), not a recording of the real services; the dry run proves the suite,
/// not the provider.
/// </summary>
internal static class FakeOpenAiCompat
{
    public static HttpResponseMessage Error(HttpStatusCode status, string message)
        => HttpResponses.Json(status, JsonSerializer.Serialize(new { error = new { message, code = (int)status, type = "fake_error" } }));

    /// <summary>
    /// Answers a chat request. A request that offers tools and has no tool result yet gets a <c>get_time</c> call; a request
    /// that carries a tool result gets a text answer; <c>"stream": true</c> gets an SSE body.
    /// </summary>
    public static HttpResponseMessage Chat(string requestBody, string model)
    {
        using var doc = JsonDocument.Parse(requestBody);
        var root = doc.RootElement;
        var stream = root.TryGetProperty("stream", out var s) && s.ValueKind == JsonValueKind.True;
        var hasTools = root.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() > 0;
        var hasToolResult = root.GetProperty("messages").EnumerateArray()
            .Any(m => m.TryGetProperty("role", out var role) && role.GetString() == "tool");

        if (hasTools && !hasToolResult) return ToolCall(model);
        var text = hasToolResult ? "It is 12:00 UTC." : "ok";
        return stream ? Sse(model, text) : Json(model, text);
    }

    private static HttpResponseMessage Json(string model, string text)
        => HttpResponses.Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            id = "chatcmpl-dryrun-1",
            @object = "chat.completion",
            model,
            choices = new[] { new { index = 0, message = new { role = "assistant", content = text }, finish_reason = "stop" } },
            usage = new { prompt_tokens = 12, completion_tokens = 2, total_tokens = 14 }
        }));

    private static HttpResponseMessage ToolCall(string model)
        => HttpResponses.Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            id = "chatcmpl-dryrun-2",
            @object = "chat.completion",
            model,
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new
                    {
                        role = "assistant",
                        content = (string?)null,
                        tool_calls = new[] { new { id = "call_dryrun_1", type = "function", function = new { name = "get_time", arguments = "{}" } } }
                    },
                    finish_reason = "tool_calls"
                }
            },
            usage = new { prompt_tokens = 30, completion_tokens = 8, total_tokens = 38 }
        }));

    private static HttpResponseMessage Sse(string model, string text)
    {
        var builder = new StringBuilder();
        void Chunk(object payload) => builder.Append("data: ").Append(JsonSerializer.Serialize(payload)).Append("\n\n");
        Chunk(new { id = "chatcmpl-dryrun-3", model, choices = new[] { new { index = 0, delta = new { role = "assistant", content = text }, finish_reason = (string?)null } } });
        Chunk(new { id = "chatcmpl-dryrun-3", model, choices = new[] { new { index = 0, delta = new { content = (string?)null }, finish_reason = "stop" } } });
        Chunk(new { id = "chatcmpl-dryrun-3", model, choices = Array.Empty<object>(), usage = new { prompt_tokens = 12, completion_tokens = 2, total_tokens = 14 } });
        builder.Append("data: [DONE]\n\n");
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(builder.ToString(), Encoding.UTF8, "text/event-stream")
        };
    }

    public static HttpResponseMessage Embedding(string model)
        => HttpResponses.Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            @object = "list",
            data = new[] { new { @object = "embedding", embedding = new[] { 0.1f, 0.2f, 0.3f, 0.4f }, index = 0 } },
            model,
            usage = new { prompt_tokens = 1, total_tokens = 1 }
        }));
}
