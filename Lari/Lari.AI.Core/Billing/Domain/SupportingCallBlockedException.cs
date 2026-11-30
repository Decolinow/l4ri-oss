namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// A supporting model call (query expansion, reranking, entity extraction, context summarization) was not made because the budget that
/// applies to the operation it belongs to is used up. It is deliberately not a run or document failure: each caller
/// degrades in its own way (entity extraction ends the document as <c>graph_incomplete</c>, a reranker keeps the candidate order, the
/// compactor falls back to extractive compaction) and none of them is retried, because the budget does not change by waiting.
/// </summary>
public sealed class SupportingCallBlockedException : Exception
{
    /// <summary>
    /// Creates the exception for a blocked call of <paramref name="purpose"/> because of <paramref name="reason"/>.
    /// </summary>
    public SupportingCallBlockedException(EmbeddingUsagePurpose purpose, string reason)
        : base($"The {purpose} model call was skipped because a budget is used up: {reason}")
    {
        Purpose = purpose;
        Reason = reason;
    }

    /// <summary>Which supporting call was blocked.</summary>
    public EmbeddingUsagePurpose Purpose { get; }

    /// <summary>The budget message that blocked it.</summary>
    public string Reason { get; }
}
