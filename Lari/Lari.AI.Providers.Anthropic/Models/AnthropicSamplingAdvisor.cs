using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Anthropic.Configuration;

namespace Lari.AI.Providers.Anthropic.Models;

/// <summary>The rules the chat client applies to sampling settings, answered ahead of a run.</summary>
internal sealed class AnthropicSamplingAdvisor : ISamplingParameterAdvisor
{
    public string ModuleName => "anthropic";

    public string? SamplingRefusal(string modelId, IReadOnlyDictionary<string, string> providerValues, bool reasoningRequested)
    {
        string? Value(string name) => providerValues.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

        if (reasoningRequested || Value("ThinkingBudgetTokens") is not null) return "thinking is configured";
        var model = string.IsNullOrWhiteSpace(modelId) ? Value("Model") ?? AnthropicOptions.DefaultModel : modelId.Trim();
        return AnthropicModelRules.SamplingRefusal(model, Value("ApiVersion") ?? AnthropicOptions.DefaultApiVersion);
    }
}
