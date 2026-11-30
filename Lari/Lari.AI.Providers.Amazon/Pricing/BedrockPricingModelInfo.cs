namespace Lari.AI.Providers.Amazon.Pricing;

/// <summary>
/// AWS foundation-model identity and output modalities used to join official
/// Bedrock price-list rows to the model IDs accepted by the runtime API.
/// </summary>
public sealed record BedrockPricingModelInfo(
    string ModelId,
    string ModelName,
    bool SupportsTextOutput,
    bool SupportsEmbeddings);
