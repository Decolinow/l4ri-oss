namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// Parameters of a nearest-neighbour search.
/// </summary>
/// <param name="Vector">The query embedding.</param>
/// <param name="Limit">Most results to return. Default 5.</param>
/// <param name="MinScore">Results scoring below this are dropped. Default 0.</param>
/// <param name="Filter">Metadata equality filter; <c>null</c> for none.</param>
public record VectorSearchParams(
    ReadOnlyMemory<float> Vector,
    int Limit = 5,
    double MinScore = 0.0,
    IDictionary<string, object>? Filter = null);
