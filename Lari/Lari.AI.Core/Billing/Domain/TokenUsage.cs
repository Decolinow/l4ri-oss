namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// Tokens used by a model call.
/// </summary>
/// <param name="InputTokens">Input tokens, not counting cache reads and writes.</param>
/// <param name="OutputTokens">Output tokens.</param>
/// <param name="CacheReadTokens">Tokens read from the prompt cache; <c>null</c> when not reported.</param>
/// <param name="CacheWriteTokens">Tokens written to the prompt cache; <c>null</c> when not reported.</param>
/// <param name="ReasoningTokens">Tokens the model spent on reasoning; <c>null</c> when not reported.</param>
/// <param name="CacheWrite1hTokens">The part of <paramref name="CacheWriteTokens"/> written with the one-hour lifetime, which some providers price differently.</param>
public sealed record TokenUsage(
    int InputTokens,
    int OutputTokens,
    int? CacheReadTokens = null,
    int? CacheWriteTokens = null,
    int? ReasoningTokens = null,
    // The part of CacheWriteTokens written with the one-hour TTL (priced differently by Anthropic).
    int? CacheWrite1hTokens = null)
{
    /// <summary>Input plus output tokens. Unchanged: it is serialized and compared elsewhere.</summary>
    public int TotalTokens => InputTokens + OutputTokens;

    /// <summary>
    /// All input the model processed: <see cref="InputTokens"/> plus cache reads and writes. For providers
    /// that report cache tokens separately from input (Anthropic) the input alone understates a cached prompt.
    /// </summary>
    public int BillableInputTokens => InputTokens + (CacheReadTokens ?? 0) + (CacheWriteTokens ?? 0);

    /// <summary>
    /// Tokens that count against a token budget: input, cache writes and output in full, and cache reads at the reduced weight of
    /// <see cref="TokenBudgetWeights.CacheReadWeight"/> (their price relative to a normal input token).
    /// </summary>
    public int TotalProcessedTokens => ProcessedTokens(null);

    /// <summary>
    /// <see cref="TotalProcessedTokens"/> with cache reads at <paramref name="cacheReadWeight"/>, the weight of the model that served them
    /// (<see cref="TokenBudgetWeights.WeightFor"/>); the configured default when null.
    /// </summary>
    public int ProcessedTokens(decimal? cacheReadWeight)
        => (int)Math.Min(int.MaxValue,
            (long)InputTokens + (CacheWriteTokens ?? 0) + OutputTokens + TokenBudgetWeights.WeightedCacheRead(CacheReadTokens ?? 0, cacheReadWeight));

    /// <summary>
    /// Adds the counts of two usages field by field. Optional counts that are missing on both sides become 0.
    /// </summary>
    public static TokenUsage operator +(TokenUsage a, TokenUsage b)
    {
        return new TokenUsage(
            a.InputTokens + b.InputTokens,
            a.OutputTokens + b.OutputTokens,
            (a.CacheReadTokens ?? 0) + (b.CacheReadTokens ?? 0),
            (a.CacheWriteTokens ?? 0) + (b.CacheWriteTokens ?? 0),
            (a.ReasoningTokens ?? 0) + (b.ReasoningTokens ?? 0),
            (a.CacheWrite1hTokens ?? 0) + (b.CacheWrite1hTokens ?? 0)
        );
    }
}
