namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// One usage event's token accounting — an embedding call, or (since
/// <see cref="EmbeddingUsagePurpose.ChatCompletion"/> was added) a chat/agent
/// LLM completion call. This is an append-only ledger entry: writing one is a
/// plain insert with no shared mutable document, so it stays contention-free
/// no matter how many agents/runs write concurrently — see
/// See the usage-ledger design for why this matters more once chat usage started flowing
/// through here too. <see cref="Cost"/> is frozen on the row when the event happens, at the price in force then; a row
/// with no price carries <see langword="null"/> (unpriced), never zero, and is not priced later by chance. Only the
/// administrator's repricing action rewrites it (and sets <see cref="RepricedAt"/>).
/// <c>Collection</c> is the RAG collection (or other sub-scope) the embedding
/// belonged to when the call site had one.
/// </summary>
/// <param name="Tokens">
/// The total token count. For an embedding, this is the only token figure
/// (embeddings have no separate input/output split). For a chat completion,
/// this is <see cref="InputTokens"/> + <see cref="OutputTokens"/>, kept for
/// backward compatibility with anything summing <c>Tokens</c> across both
/// usage kinds without caring about the breakdown.
/// </param>
/// <param name="InputTokens">Chat-completion input token count; <see langword="null"/> for embedding rows.</param>
/// <param name="OutputTokens">Chat-completion output token count; <see langword="null"/> for embedding rows.</param>
/// <param name="CacheReadTokens">Chat-completion cache-read token count, if the provider reported one.</param>
/// <param name="CacheWriteTokens">Chat-completion cache-write token count, if the provider reported one.</param>
public sealed record EmbeddingUsageRecord(
    Guid Id,
    string TenantId,
    EmbeddingUsagePurpose Purpose,
    int Tokens,
    string? UserId = null,
    string? SessionId = null,
    string? RunId = null,
    string? AgentId = null,
    string? ModuleName = null,
    string? Model = null,
    decimal? Cost = null,
    string? Currency = "USD",
    DateTimeOffset Timestamp = default,
    string? Collection = null,
    int? InputTokens = null,
    int? OutputTokens = null,
    int? CacheReadTokens = null,
    int? CacheWriteTokens = null,
    // True when the provider reported no token counts for a model call: the row is kept (so the call is visible) with zero tokens and no cost.
    bool UsageUnavailable = false,
    // True when the call did not finish (stream error or cancellation): the counts are the last the provider
    // reported before it stopped, so tokens and cost are a lower bound.
    bool IsPartial = false,
    // True when the token count is an estimate (about four characters per token) because the provider reported none:
    // the row is counted, but its tokens and cost are approximate.
    bool IsEstimated = false,
    // Reasoning ("thinking") tokens of the call, when the provider reported them.
    int? ReasoningTokens = null,
    // The one-hour part of CacheWriteTokens (Anthropic's 1h cache), when the provider split it out.
    int? CacheWrite1hTokens = null,
    // The execution kind that made the call: "lari" for the native loop, "claude-code", "codex" or "opencode" for a CLI attempt;
    // null for embeddings and supporting calls. ModuleName is always the provider of the priced model.
    string? Executor = null,
    // The root run of a delegation tree; null outside delegation.
    string? RootRunId = null,
    // Set by the administrator's repricing action when it rewrote Cost and Currency.
    DateTimeOffset? RepricedAt = null,
    // The name of the agent (AgentId) when the row was written, so the usage of an agent that was deleted since still shows a name.
    // Null for usage no agent caused and for rows written without one. Clipped to AgentNameMaxLength by the ledger writer.
    string? AgentName = null,
    // The service tier the provider served the call in (priority, flex, reserved; default for the standard tier), read from the
    // response; null when the provider reported none. The cost above is the price of this tier. Rollups do not group by it.
    string? ServiceTier = null,
    // The brand the run was pinned to by the host (AgentRunRequest.BrandId) when the row was written; null when the run had none.
    // Lets a host sum the model spend of one brand. Rows written before this field existed read as null (no migration).
    string? BrandId = null,
    // The model name of the price that priced the row: the catalog entry or override that the call's model reached (an alias, a dated or
    // regional variant). Null for an unpriced row and for rows written before the field existed. Repricing does not rewrite it.
    string? PricedModel = null,
    // What the provider itself says the call cost, in US dollars (OpenRouter reports it); null when it reported none. It is kept next
    // to Cost, which stays the price of the catalog: budgets and rollups read Cost only, and repricing leaves this value alone.
    decimal? ReportedCost = null,
    // What the call cost outside its tokens (a code execution container), in US dollars; it is part of Cost. Repricing adds it
    // to the new token price. Null when there was none.
    decimal? ServerToolCost = null)
{
    /// <summary>The longest agent name stored on a row; a longer name is cut.</summary>
    public const int AgentNameMaxLength = 200;

    /// <summary>The record time, or the current time when the record has none.</summary>
    public DateTimeOffset CreatedAt => Timestamp == default ? DateTimeOffset.UtcNow : Timestamp;
}
