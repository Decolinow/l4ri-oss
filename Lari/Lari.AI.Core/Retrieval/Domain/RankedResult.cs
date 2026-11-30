namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// A result in a ranked list of one retrieval strategy.
/// </summary>
/// <param name="Id">Chunk identifier.</param>
/// <param name="Content">Chunk text.</param>
/// <param name="Score">Score assigned by the strategy; larger is better.</param>
/// <param name="Strategy">Name of the strategy that produced the result.</param>
/// <param name="Metadata">Metadata of the chunk; <c>null</c> for none.</param>
public sealed record RankedResult(
    string Id,
    string Content,
    double Score,
    string Strategy,
    IDictionary<string, object>? Metadata = null);
