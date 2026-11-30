using System.Text.Json.Serialization;

namespace Lari.AI.Providers.Google.Pricing;

/// <summary>
/// One entry from LiteLLM's <c>model_prices_and_context_window.json</c>
/// catalog — a flat map of model id to pricing/capability metadata. Only
/// the fields <see cref="VertexAIPricingProvider"/> needs are mapped.
/// </summary>
public sealed class LiteLlmModelEntry
{
    /// <summary>LiteLLM provider group of the entry; entries whose value starts with <c>vertex_ai</c> are used.</summary>
    [JsonPropertyName("litellm_provider")]
    public string? LitellmProvider { get; set; }

    /// <summary>Model mode; <c>chat</c> and <c>embedding</c> entries are used.</summary>
    [JsonPropertyName("mode")]
    public string? Mode { get; set; }

    /// <summary>Cost in USD per input token.</summary>
    [JsonPropertyName("input_cost_per_token")]
    public decimal? InputCostPerToken { get; set; }

    /// <summary>Cost in USD per output token; may be absent for embedding models.</summary>
    [JsonPropertyName("output_cost_per_token")]
    public decimal? OutputCostPerToken { get; set; }

    /// <summary>Cost in USD per cached input token read, when the catalog lists one.</summary>
    [JsonPropertyName("cache_read_input_token_cost")]
    public decimal? CacheReadInputTokenCost { get; set; }

    /// <summary>Cost in USD per input token written to the cache, when the catalog lists one.</summary>
    [JsonPropertyName("cache_creation_input_token_cost")]
    public decimal? CacheCreationInputTokenCost { get; set; }
}
