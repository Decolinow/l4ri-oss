namespace Lari.AI.Core.Retrieval.Domain;

/// <param name="Score">
/// Similarity score, expected to be a cosine-similarity-like value in
/// <c>[0, 1]</c> (higher is more similar) — the default <see cref="VectorDistance"/>
/// is <see cref="VectorDistance.Cosine"/>. Vector store implementations backed
/// by a distance metric outside that range (e.g. raw dot-product or L2
/// distance) must normalize before returning, since downstream consumers
/// (<c>DefaultRagService.CalculateEnrichedScore</c>, <c>WeightedLinearFusion</c>)
/// combine this value with other <c>[0, 1]</c> signals via a weighted sum and
/// only clamp the final result — they do not renormalize this input.
/// </param>
public record VectorSearchResult(
    string Id,
    double Score,
    IDictionary<string, object> Metadata);
