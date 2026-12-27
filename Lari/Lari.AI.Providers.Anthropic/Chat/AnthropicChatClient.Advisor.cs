using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Providers.Anthropic.Models;
using Microsoft.Extensions.AI;

namespace Lari.AI.Providers.Anthropic.Chat;

/// <summary>
/// The server-side advisor tool: the answering model consults a stronger one in the middle of a turn. Off unless the request
/// names an advisor; a pair, host or batch call that cannot take it leaves the request as it was.
/// </summary>
public sealed partial class AnthropicChatClient
{
    private const string AdvisorType = "advisor_20260301";
    private const string AdvisorBeta = "advisor-tool-2026-03-01";
    private const string AdvisorResultType = "advisor_tool_result";

    /// <summary>The tool declaration, or null when the request gets no advisor.</summary>
    private Dictionary<string, object?>? AdvisorTool(ChatOptions? options, string model)
    {
        if (options?.AdditionalProperties is not { } properties
            || !properties.TryGetValue(ChatRequestOptions.AdvisorModel, out var requested)
            || requested?.ToString() is not { Length: > 0 } advisor
            || PricingServiceTiers.IsBatchCall(properties)
            || !IsFirstPartyHost()
            || !AnthropicModelRules.CanAdvise(advisor, model))
            return null;
        var tool = new Dictionary<string, object?> { ["type"] = AdvisorType, ["name"] = "advisor", ["model"] = advisor, ["max_tokens"] = ChatRequestOptions.AdvisorMaxOutputTokens };
        if (properties.TryGetValue(ChatRequestOptions.AdvisorMaxUses, out var uses) && uses is int max and > 0) tool["max_uses"] = max;
        return tool;
    }

    private static bool UsesAdvisor(Dictionary<string, object?> body)
        => body.GetValueOrDefault("tools") is Dictionary<string, object?>[] tools
            && tools.Any(tool => tool.GetValueOrDefault("type") is AdvisorType);

    /// <summary>
    /// Adds what the advisor used to the counts: it is billed at the advisor's price and is not part of the top-level usage.
    /// A later usage object without iterations keeps what the earlier one said.
    /// </summary>
    private static void ReadAdvisorUsage(JsonElement usage, UsageDetails? previous, AdditionalPropertiesDictionary<long> counts)
    {
        var calls = usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty("iterations", out var iterations)
            && iterations.ValueKind == JsonValueKind.Array
                ? iterations.EnumerateArray()
                    .Where(item => item.TryGetProperty("type", out var type) && type.GetString() == "advisor_message")
                    .ToList()
                : null;
        foreach (var (key, field) in new[]
        {
            ("advisor_calls", (string?)null),
            ("advisor_input_tokens", "input_tokens"),
            ("advisor_output_tokens", "output_tokens"),
            ("advisor_cache_read_input_tokens", "cache_read_input_tokens"),
            ("advisor_cache_write_input_tokens", "cache_creation_input_tokens")
        })
        {
            var value = calls is null
                ? previous?.AdditionalCounts?.GetValueOrDefault(key) ?? 0
                : field is null ? calls.Count : calls.Sum(item => Number(item, field) ?? 0);
            if (value > 0) counts[key] = value;
        }
    }
}
