namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>What a vector store reports about one collection.</summary>
/// <param name="Points">Number of stored points.</param>
/// <param name="IndexedVectors">Number of vectors the store has indexed for search; equals <paramref name="Points"/> for a store without a separate index.</param>
/// <param name="Segments">Number of storage segments; 1 for a store that has no segments.</param>
/// <param name="Dimensions">Vector size of the collection; 0 when the collection holds no vector yet.</param>
/// <param name="Distance">The distance metric of the collection.</param>
/// <param name="Status">A short store-specific status (for example <c>green</c>); never empty.</param>
public sealed record VectorCollectionInfo(
    long Points,
    long IndexedVectors,
    long Segments,
    int Dimensions,
    VectorDistance Distance,
    string Status);
