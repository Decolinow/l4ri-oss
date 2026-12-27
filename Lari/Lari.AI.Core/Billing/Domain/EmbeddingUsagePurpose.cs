namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// Classifies why an embedding operation ran. Used to attribute embedding
/// usage/cost to a subsystem.
/// </summary>
public enum EmbeddingUsagePurpose
{
    /// <summary>Embedding produced while persisting long-term memory.</summary>
    MemoryWrite,

    /// <summary>Embedding produced while searching long-term memory.</summary>
    MemorySearch,

    /// <summary>Embedding produced while ingesting a RAG document chunk.</summary>
    RagIngest,

    /// <summary>Embedding produced while embedding a RAG search query.</summary>
    RagSearch,

    /// <summary>Embedding produced by the semantic chunker during document parsing.</summary>
    Chunking,

    /// <summary>
    /// A chat/agent LLM completion call (not an embedding). Recorded into the
    /// same ledger as embedding usage so both are queryable together for cost
    /// analysis — see <c>EmbeddingUsageRecord</c>'s per-token-type fields,
    /// added when this member was introduced. The type/store names predate this broadened scope and were
    /// deliberately not renamed to avoid a repo-wide rename; treat both as
    /// "the usage ledger", not "embedding-only".
    /// </summary>
    ChatCompletion,

    /// <summary>A model call that expands a search query (HyDE hypothetical answers).</summary>
    QueryExpansion,

    /// <summary>A model call that reranks retrieval or memory candidates.</summary>
    Reranking,

    /// <summary>A model call that extracts graph entities from content or from a query.</summary>
    EntityExtraction,

    /// <summary>A model call that summarises dropped conversation history during context compaction.</summary>
    ContextSummarization,

    /// <summary>
    /// A finished image, speech, video or avatar generation call that could not be priced (no price for the model, an
    /// unusable unit or a quantity the call did not report). The row carries no cost and no tokens and shows in the
    /// usage analytics as an unpriced record of the provider and model; priced generation calls are recorded in the
    /// generation usage store instead.
    /// </summary>
    GenerationUnpriced,

    /// <summary>A model call that extracts entities and relations from a saved memory for the memory graph.</summary>
    MemoryGraphExtraction,

    /// <summary>A model call that checks the extracted relations of a memory against its text (the verification pass).</summary>
    MemoryGraphVerification,

    /// <summary>A model call that describes an image: the automatic description of an attached image and the <c>analyze_image</c> tool.</summary>
    ImageAnalysis,

    /// <summary>A guardrail check that calls a model: the decision model or the judge.</summary>
    Guardrail
}
