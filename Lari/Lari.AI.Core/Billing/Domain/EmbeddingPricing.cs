namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// Per-1M-token pricing for an embedding model.
/// Embedding calls bill on input tokens only.
/// </summary>
public sealed record EmbeddingPricing(
    string Provider,
    string ModelName,
    decimal PricePer1M,
    string Currency = "USD");
