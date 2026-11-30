namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>The distance measure of a vector collection.</summary>
public enum VectorDistance
{
    /// <summary>Cosine similarity.</summary>
    Cosine,
    /// <summary>Euclidean distance.</summary>
    Euclidean,
    /// <summary>Dot product.</summary>
    Dot
}
