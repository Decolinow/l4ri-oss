using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Runtime.Observability.Application;

/// <summary>
/// The closed vocabulary of the <c>purpose</c> label of <c>lari.model.tokens</c> and <c>lari.model.cost</c>: what a model call was made
/// for. A fixed set, so the label cannot grow.
/// </summary>
public static class ModelPurpose
{
    /// <summary>A chat completion of a run.</summary>
    public const string Chat = "chat";
    /// <summary>The summarizing of a conversation to make it fit the context window.</summary>
    public const string Compaction = "compaction";
    /// <summary>The description of an image by a vision model, for an attached image or for the <c>analyze_image</c> tool.</summary>
    public const string Vision = "vision";
    /// <summary>The creation of an embedding.</summary>
    public const string Embedding = "embedding";
    /// <summary>The extraction of entities from a text.</summary>
    public const string EntityExtraction = "entity_extraction";
    /// <summary>The rewriting of a search query into several.</summary>
    public const string QueryExpansion = "query_expansion";
    /// <summary>The reordering of search results by a model.</summary>
    public const string Reranking = "reranking";
    /// <summary>The extraction of the memory graph from a memory.</summary>
    public const string MemoryGraphExtraction = "memory_graph_extraction";
    /// <summary>The verification of extracted relations of the memory graph.</summary>
    public const string MemoryGraphVerification = "memory_graph_verification";

    /// <summary>A guardrail check by a decision model or a judge.</summary>
    public const string Guardrail = "guardrail";

    /// <summary>The label of a ledger purpose: every embedding purpose is <c>embedding</c>, and the supporting calls have their own.</summary>
    public static string From(EmbeddingUsagePurpose purpose) => purpose switch
    {
        EmbeddingUsagePurpose.ChatCompletion => Chat,
        EmbeddingUsagePurpose.ContextSummarization => Compaction,
        EmbeddingUsagePurpose.EntityExtraction => EntityExtraction,
        EmbeddingUsagePurpose.QueryExpansion => QueryExpansion,
        EmbeddingUsagePurpose.Reranking => Reranking,
        EmbeddingUsagePurpose.MemoryGraphExtraction => MemoryGraphExtraction,
        EmbeddingUsagePurpose.MemoryGraphVerification => MemoryGraphVerification,
        EmbeddingUsagePurpose.ImageAnalysis => Vision,
        EmbeddingUsagePurpose.Guardrail => Guardrail,
        _ => Embedding,
    };
}
