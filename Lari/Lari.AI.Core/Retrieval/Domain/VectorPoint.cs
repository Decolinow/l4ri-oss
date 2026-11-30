namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>One stored point as a vector store returns it for a read by id.</summary>
/// <param name="Id">The record id exactly as the writer supplied it (the id given to <see cref="VectorRecord"/>).</param>
/// <param name="Metadata">The stored payload.</param>
/// <param name="Vector">The stored vector; null unless the caller asked for vectors.</param>
public sealed record VectorPoint(
    string Id,
    IDictionary<string, object> Metadata,
    ReadOnlyMemory<float>? Vector = null);
