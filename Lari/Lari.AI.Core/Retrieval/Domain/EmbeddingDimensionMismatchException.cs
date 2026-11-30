namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// An embedding has another length than the vector store was created for, for example because
/// <c>Memory:EmbeddingDimensions</c> (or the collection's <c>EmbeddingDimensions</c>) does not match the embedding model.
/// The message names both numbers and has a fixed shape, so a host or a tool result can show it as it is; the numbers are also
/// available as <see cref="ExpectedDimensions"/> and <see cref="ActualDimensions"/>. It derives from
/// <see cref="InvalidOperationException"/>, so a handler of that type keeps working.
/// </summary>
public sealed class EmbeddingDimensionMismatchException : InvalidOperationException
{
    /// <summary>
    /// Creates the exception for a vector with <paramref name="actualDimensions"/> dimensions where the collection expects <paramref name="expectedDimensions"/>.
    /// </summary>
    public EmbeddingDimensionMismatchException(int expectedDimensions, int actualDimensions)
        : base(BuildMessage(expectedDimensions, actualDimensions))
    {
        ExpectedDimensions = expectedDimensions;
        ActualDimensions = actualDimensions;
    }

    /// <summary>
    /// A RAG collection: names the embedding model (or module) that produced the vector and the collection that expects another size, so
    /// an operator can see which of the two to change.
    /// </summary>
    public EmbeddingDimensionMismatchException(int expectedDimensions, int actualDimensions, string embeddingModel, string collectionName)
        : base(
            $"Embedding dimension mismatch: embedding model '{embeddingModel}' returned {actualDimensions} dimensions but collection '{collectionName}' expects {expectedDimensions}. " +
            "Create the collection with the output size of the embedding model (the default comes from Rag:EmbeddingDimensions), " +
            "or use a model that returns the size the collection expects. The size of an existing collection cannot be changed.")
    {
        ExpectedDimensions = expectedDimensions;
        ActualDimensions = actualDimensions;
    }

    /// <summary>The vector length the store was created for.</summary>
    public int ExpectedDimensions { get; }

    /// <summary>The length of the embedding that was produced.</summary>
    public int ActualDimensions { get; }

    private static string BuildMessage(int expected, int actual)
        => $"Embedding dimension mismatch: the vector store expects {expected}-dimensional vectors but the embedding model returned {actual}. " +
           "Set the embedding dimensions of the memory store (Memory:EmbeddingDimensions) or of the collection to the length the embedding model returns, " +
           "or use an embedding model that returns the configured length.";
}
