namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// A vector with its identifier and metadata, as stored in an <see cref="Ports.IVectorStore"/>.
/// </summary>
/// <param name="Id">Identifier of the record (the chunk id).</param>
/// <param name="Vector">The embedding.</param>
/// <param name="Metadata">Metadata stored with the vector; <c>null</c> for none.</param>
public record VectorRecord(
    string Id,
    ReadOnlyMemory<float> Vector,
    IDictionary<string, object>? Metadata = null);
