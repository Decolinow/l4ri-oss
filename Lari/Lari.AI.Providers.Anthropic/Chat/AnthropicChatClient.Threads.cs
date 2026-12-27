using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Lari.AI.Providers.Anthropic.Chat;

// Message threads (beta): the API keeps the conversation for a short time and a later request sends only the new messages. The
// caller's history stays the source of truth: anything that does not match what a thread holds starts a new one.
public sealed partial class AnthropicChatClient
{
    private const string MessageThreadsBeta = "message-threads-2026-08-12";
    private const int ThreadCacheLimit = 2048;

    private sealed record ThreadEntry(string ResponseId, string Echo, DateTimeOffset StoredAt);

    // Shared by every client instance: a host may build one per request. The key includes the API key and the base URL.
    private static readonly ConcurrentDictionary<string, ThreadEntry> Threads = new(StringComparer.Ordinal);

    /// <summary>The body to send, the full request to fall back on, and where the answer is remembered; null without threads.</summary>
    private sealed record ThreadPlan(Dictionary<string, object?> Body, Dictionary<string, object?> Full, string Key);

    private ThreadPlan? PlanThread(BuiltRequest request)
    {
        var body = request.Body;
        if (!_options.MessageThreads || !IsFirstPartyHost() || request.Turn is not null
            || body.ContainsKey("context_management") || body.ContainsKey("container")
            || body.GetValueOrDefault("messages") is not List<object> messages
            || JsonSerializer.SerializeToNode(messages) is not JsonArray nodes)
            return null;

        // Cache breakpoints move from one request to the next and are not part of what was said.
        foreach (var block in nodes.Select(node => node?["content"]).OfType<JsonArray>().SelectMany(content => content.OfType<JsonObject>()))
            block.Remove("cache_control");
        var fixedFields = body.Where(field => field.Key is not ("messages" or "stream" or "max_tokens" or "metadata" or "service_tier"))
            .OrderBy(field => field.Key, StringComparer.Ordinal)
            .ToDictionary(field => field.Key, field => field.Value);
        var head = _options.BaseUrl + "\n" + _options.ApiKey + "\n" + JsonSerializer.Serialize(fixedFields);
        string KeyOf(int count) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            head + "\n" + string.Join("\n", nodes.Take(count).Select(node => node!.ToJsonString())))));

        var key = KeyOf(nodes.Count);
        var full = new Dictionary<string, object?>(body) { ["thread"] = new Dictionary<string, object?> { ["type"] = "create" } };
        var last = nodes.Count - 1;
        while (last >= 0 && nodes[last]!["role"]?.GetValue<string>() != "assistant") last--;
        if (last > 0 && last < nodes.Count - 1 && Threads.TryRemove(KeyOf(last), out var entry) && entry.Echo == EchoOf(nodes[last]!))
        {
            var next = new Dictionary<string, object?>(body)
            {
                ["messages"] = messages.Skip(last + 1).ToList(),
                ["thread"] = new Dictionary<string, object?> { ["type"] = "continue", ["previous_message_id"] = entry.ResponseId }
            };
            next.Remove("system");
            next.Remove("tools");
            return new ThreadPlan(next, full, key);
        }

        return new ThreadPlan(full, full, key);
    }

    // The text and the tool calls of an assistant turn: what has to match for the thread's own copy to stand for it.
    private static string EchoOf(JsonNode message)
    {
        var blocks = (message["content"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        return Echo(
            blocks.Where(block => block["type"]?.GetValue<string>() == "text").Select(block => block["text"]?.GetValue<string>()),
            blocks.Where(block => block["type"]?.GetValue<string>() == "tool_use").Select(block => block["id"]?.GetValue<string>()));
    }

    private static string Echo(IEnumerable<string?> texts, IEnumerable<string?> callIds)
        => string.Concat(texts).Trim() + "\n" + string.Join(",", callIds);

    private static void RememberThread(ThreadPlan? plan, string? responseId, IEnumerable<AIContent> contents)
    {
        if (plan is null || string.IsNullOrEmpty(responseId)) return;
        if (Threads.Count >= ThreadCacheLimit)
        {
            // A thread lives at most an hour; when that frees nothing, forgetting all only costs a full request each.
            foreach (var old in Threads.Where(item => item.Value.StoredAt < DateTimeOffset.UtcNow.AddHours(-1)).ToList())
                Threads.TryRemove(old.Key, out _);
            if (Threads.Count >= ThreadCacheLimit) Threads.Clear();
        }

        var all = contents.ToList();
        Threads[plan.Key] = new ThreadEntry(
            responseId,
            Echo(all.OfType<TextContent>().Select(content => content.Text), all.OfType<FunctionCallContent>().Select(call => call.CallId)),
            DateTimeOffset.UtcNow);
    }
}
