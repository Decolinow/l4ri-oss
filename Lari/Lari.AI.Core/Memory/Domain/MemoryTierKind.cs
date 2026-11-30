namespace Lari.AI.Core.Memory.Domain;

/// <summary>The storage tiers a memory search can use. The full-text tier is always on; the other two need an enabled storage module for the tenant.</summary>
public enum MemoryTierKind
{
    /// <summary>Keyword search over the stored text. Needs no optional module.</summary>
    FullText,
    /// <summary>Semantic search over embeddings; needs a VectorStorage module and an embedding model.</summary>
    Vector,
    /// <summary>Entity graph of the memories of a user; needs a GraphStorage module.</summary>
    Graph
}
