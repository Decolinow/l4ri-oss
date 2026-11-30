namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>The way retrieved candidates are reranked.</summary>
public enum RerankerKind
{
    /// <summary>No reranking.</summary>
    None,
    /// <summary>Reranking by rules, without a model.</summary>
    Heuristic,
    /// <summary>Reranking by a chat model.</summary>
    ChatModel
}
