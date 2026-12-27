using System.Text.Json;
using System.Text.Json.Nodes;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;

namespace Lari.AI.Providers.Anthropic.Chat;

/// <summary>
/// Server-side code execution and programmatic tool calling. Off unless the request asks for it: the code runs in an Anthropic
/// container, so what it reads and computes leaves the host.
/// </summary>
public sealed partial class AnthropicChatClient
{
    // Conventions shared with the runtime (CodeExecutionConventions).
    private const string CodeExecutionOptionKey = "lari.tools.code_execution";
    private const string AllowCodeCallerKey = "lari.tool.allow_code";
    private const string TurnReplayKey = "lari.reasoning.turn_replay";

    // Usage counts read by the runtime (ProviderUsage).
    private const string CodeExecutionRequestsKey = "code_execution_requests";
    private const string ServerToolCostKey = "server_tool_cost_usd_nanos";

    private const string CodeExecutionType = "code_execution_20260521";
    // Responses tag a programmatic caller with this version whatever version the request declared.
    private const string CodeCaller = "code_execution_20260120";
    // A server loop that keeps pausing is stopped here; the answer then ends with the pause_turn finish reason.
    private const int MaxPauseContinuations = 10;

    private static readonly string[] CodeExecutionModelPrefixes =
        ["claude-fable-5", "claude-mythos-5", "claude-opus-5", "claude-opus-4-5", "claude-opus-4-6", "claude-opus-4-7", "claude-opus-4-8",
            "claude-sonnet-4-6", "claude-sonnet-5", "claude-haiku-5-5"];

    private bool UsesCodeExecution(ChatOptions? options, string model)
        => _options.CodeExecution && options?.AdditionalProperties is { } properties
            && properties.TryGetValue(CodeExecutionOptionKey, out var requested) && requested is true
            && !Lari.AI.Core.Billing.Domain.PricingServiceTiers.IsBatchCall(properties)
            && new Uri(_options.BaseUrl).Host.Equals(new Uri(AnthropicOptions.DefaultBaseUrl).Host, StringComparison.OrdinalIgnoreCase)
            && CodeExecutionModelPrefixes.Any(prefix => model.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>Adds the configured container cost to the usage of the call that started a container and ran code in it.</summary>
    private void ChargeContainer(UsageDetails? usage, BuiltRequest request)
    {
        if (_options.CodeExecutionContainerCostUsd > 0 && request.StartsContainer
            && usage?.AdditionalCounts is { } counts && counts.TryGetValue(CodeExecutionRequestsKey, out var runs) && runs > 0)
        {
            counts[ServerToolCostKey] = (long)(_options.CodeExecutionContainerCostUsd * 1_000_000_000m);
        }
    }

    private static bool AllowsCodeCaller(AIFunction function)
        => function.AdditionalProperties.TryGetValue(AllowCodeCallerKey, out var value) && value is true
            // The API refuses a recursive schema for programmatic calls; any reference is treated as one.
            && !function.JsonSchema.GetRawText().Contains("\"$ref\"", StringComparison.Ordinal);

    private static bool IsServerBlock(string? type)
        => type is "server_tool_use" or "tool_search_tool_result" or AdvisorResultType || type is not null && type.EndsWith("code_execution_tool_result", StringComparison.Ordinal);

    private static string? Text(JsonNode? node, string name) => node?[name]?.GetValue<string>();

    private static string? CallerId(JsonNode block)
        => Text(block, "type") == "tool_use" && Text(block["caller"], "type") is { } type && type != "direct"
            ? Text(block["caller"], "tool_id")
            : null;

    /// <summary>
    /// The opaque record of a turn that used server tools, kept on the assistant message so the next request can repeat the blocks
    /// in their order. Thinking is not copied: it stays in the signed payload, which the runtime may clear.
    /// </summary>
    private static TextReasoningContent? TurnReplay(IReadOnlyList<JsonObject> turn, string? container)
    {
        if (!turn.Any(block => IsServerBlock(Text(block, "type")) || CallerId(block) is not null)) return null;
        var blocks = new JsonArray();
        foreach (var block in turn)
        {
            blocks.Add(Text(block, "type") is "thinking" or "redacted_thinking"
                ? new JsonObject { ["type"] = "thinking_ref" }
                : block.DeepClone());
        }

        var record = new JsonObject { ["container"] = container, ["blocks"] = blocks }.ToJsonString();
        return new TextReasoningContent(string.Empty) { AdditionalProperties = new() { [TurnReplayKey] = record } };
    }

    private sealed record Replay(JsonArray Blocks, string? Container);

    private static Replay? ReadReplay(ChatMessage message)
    {
        var record = message.Contents.OfType<TextReasoningContent>()
            .Select(content => content.AdditionalProperties?.TryGetValue(TurnReplayKey, out var value) == true ? value?.ToString() : null)
            .LastOrDefault(value => value is not null);
        if (record is null) return null;
        try
        {
            var node = JsonNode.Parse(record);
            if (node?["blocks"] is not JsonArray blocks) return null;
            // The record is used only while it still says what the message says: same text and same tool calls.
            var recordedCalls = blocks.Where(block => Text(block, "type") == "tool_use").Select(block => Text(block, "id")!).ToHashSet(StringComparer.Ordinal);
            var recordedText = string.Concat(blocks.Where(block => Text(block, "type") == "text").Select(block => Text(block, "text")));
            return recordedCalls.SetEquals(message.Contents.OfType<FunctionCallContent>().Select(call => call.CallId))
                && recordedText == string.Concat(message.Contents.OfType<TextContent>().Select(text => text.Text))
                    ? new Replay(blocks, Text(node, "container"))
                    : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Which assistant turns repeat their server blocks, and the container the request has to name. A code run is repeated only when
    /// its result is in the history, or when it is waiting for the tool results this request brings (which must then be the only
    /// content after it). Any other turn is sent as plain tool calls, which the API always accepts.
    /// </summary>
    private static (Dictionary<ChatMessage, Replay> Turns, string? Container) PlanReplay(IReadOnlyList<ChatMessage> messages)
    {
        var turns = new Dictionary<ChatMessage, Replay>(ReferenceEqualityComparer.Instance);
        var candidates = messages.Where(message => message.Role == ChatRole.Assistant)
            .Select(message => (Message: message, Replay: ReadReplay(message)))
            .Where(candidate => candidate.Replay is not null)
            .ToList();
        if (candidates.Count == 0) return (turns, null);

        static IEnumerable<string> Introduced(Replay replay)
            => replay.Blocks.Where(block => Text(block, "type") == "server_tool_use").Select(block => Text(block, "id")!);
        static IEnumerable<string> Callers(Replay replay) => replay.Blocks.Select(block => CallerId(block!)).OfType<string>();

        var resolved = candidates.SelectMany(candidate => candidate.Replay!.Blocks)
            .Where(block => Text(block, "type")!.EndsWith("_tool_result", StringComparison.Ordinal))
            .Select(block => Text(block, "tool_use_id")!)
            .ToHashSet(StringComparer.Ordinal);

        var last = messages.Count - 1;
        while (last >= 0 && messages[last].Role != ChatRole.Assistant) last--;
        var open = last >= 0 && last < messages.Count - 1 && messages.Skip(last + 1).All(message => message.Role == ChatRole.Tool)
            ? candidates.FirstOrDefault(candidate => ReferenceEquals(candidate.Message, messages[last])).Replay
            : null;
        var pending = open is null
            ? []
            : Introduced(open).Concat(Callers(open)).Where(id => !resolved.Contains(id)).ToHashSet(StringComparer.Ordinal);

        var emitted = new HashSet<string>(StringComparer.Ordinal);
        string? container = null;
        foreach (var (message, replay) in candidates)
        {
            var own = Introduced(replay!).ToHashSet(StringComparer.Ordinal);
            if (!own.All(id => resolved.Contains(id) || pending.Contains(id))
                || !Callers(replay!).All(id => (own.Contains(id) || emitted.Contains(id)) && (resolved.Contains(id) || pending.Contains(id))))
                continue;
            emitted.UnionWith(own);
            for (var index = replay!.Blocks.Count - 1; index >= 0; index--)
            {
                if (Text(replay.Blocks[index], "type")!.EndsWith("_tool_result", StringComparison.Ordinal)
                    && !emitted.Contains(Text(replay.Blocks[index], "tool_use_id")!))
                    replay.Blocks.RemoveAt(index);
            }

            turns[message] = replay;
            if (ReferenceEquals(replay, open) && pending.Count > 0) container = replay.Container;
        }

        return (turns, container);
    }

    private static List<object> ReplayBlocks(ChatMessage message, Replay replay, bool toolSearch, bool advisor)
    {
        var thinking = new List<object>();
        foreach (var reasoning in message.Contents.OfType<TextReasoningContent>())
        {
            // Only thinking takes the place of a thinking_ref; search and fallback blocks share the envelope.
            if (ThinkingEnvelope.TryUnpack(reasoning.ProtectedData, out var unpacked)) thinking.AddRange(unpacked.Where(IsThinkingBlock));
        }

        var keepThinking = thinking.Count == replay.Blocks.Count(block => Text(block, "type") == "thinking_ref");
        var next = 0;
        var blocks = new List<object>();
        foreach (var block in replay.Blocks)
        {
            // Search blocks go back only in a request that has the search tool.
            if (!toolSearch && (Text(block, "type") == "tool_search_tool_result"
                || Text(block, "type") == "server_tool_use" && Text(block, "name")?.StartsWith("tool_search_tool", StringComparison.Ordinal) == true))
                continue;
            // Advisor blocks too: the API refuses them without the tool.
            if (!advisor && (Text(block, "type") == AdvisorResultType
                || Text(block, "type") == "server_tool_use" && Text(block, "name") == "advisor"))
                continue;
            if (Text(block, "type") == "thinking_ref")
            {
                if (keepThinking) blocks.Add(thinking[next++]);
            }
            else if (Text(block, "type") != "text" || !string.IsNullOrWhiteSpace(Text(block, "text")))
                blocks.Add(block!.DeepClone());
        }

        return blocks;
    }

    /// <summary>Adds the paused response to the request, so the next one continues the server loop.</summary>
    private static void ContinuePausedTurn(BuiltRequest request, int firstBlock)
    {
        var messages = JsonSerializer.SerializeToNode(request.Body["messages"])!.AsArray();
        messages.Add(new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = new JsonArray([.. request.Turn!.Skip(firstBlock).Select(block => block.DeepClone())])
        });
        request.Body["messages"] = messages;
        if (request.Container is not null) request.Body["container"] = request.Container;
    }

    private static UsageDetails? AddUsage(UsageDetails? earlier, UsageDetails? latest)
    {
        if (earlier is null) return latest;
        if (latest is null) return earlier;
        var sum = new UsageDetails();
        sum.Add(earlier);
        sum.Add(latest);
        return sum;
    }
}
