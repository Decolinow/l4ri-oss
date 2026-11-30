namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// The usage-ledger purposes a retrieval service records for the embeddings it writes (<see cref="Ingest"/>) and
/// for the query embeddings it searches with (<see cref="Search"/>). Collections use <see cref="Rag"/>; long-term
/// memory uses <see cref="Memory"/> so its tokens are told apart from collection tokens in the ledger and analytics.
/// </summary>
public sealed record EmbeddingUsagePurposes(EmbeddingUsagePurpose Ingest, EmbeddingUsagePurpose Search)
{
    /// <summary>RAG collections: <see cref="EmbeddingUsagePurpose.RagIngest"/> and <see cref="EmbeddingUsagePurpose.RagSearch"/>.</summary>
    public static EmbeddingUsagePurposes Rag { get; } = new(EmbeddingUsagePurpose.RagIngest, EmbeddingUsagePurpose.RagSearch);

    /// <summary>Long-term memory: <see cref="EmbeddingUsagePurpose.MemoryWrite"/> and <see cref="EmbeddingUsagePurpose.MemorySearch"/>.</summary>
    public static EmbeddingUsagePurposes Memory { get; } = new(EmbeddingUsagePurpose.MemoryWrite, EmbeddingUsagePurpose.MemorySearch);
}
