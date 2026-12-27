namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// Usage of one UTC day.
/// </summary>
/// <param name="Date">The day.</param>
/// <param name="SessionCount">Sessions started that day.</param>
/// <param name="TotalTokens">Tokens used that day.</param>
/// <param name="TotalCost">Cost of that day.</param>
/// <param name="CacheReadTokens">Tokens read from the prompt cache.</param>
/// <param name="CacheWriteTokens">Tokens written to the prompt cache.</param>
public sealed record UsageDailyBucket(
    DateOnly Date,
    int SessionCount,
    long TotalTokens,
    decimal TotalCost,
    long CacheReadTokens = 0,
    long CacheWriteTokens = 0);

/// <summary>
/// Usage of the ledger rows that are not chat completions: embeddings (RAG ingestion and search, chunking, memory) and the
/// supporting model calls (entity extraction, query expansion, reranking, context summarization). It is part of the owning
/// summary's <c>TotalTokens</c> and <c>TotalCost</c>, and shown separately so the chat part is the difference.
/// </summary>
/// <param name="Tokens">Tokens of the rows, estimated ones included.</param>
/// <param name="Cost">The sum of the cost stored on the rows (frozen when the call was made); a row with no stored cost adds zero.</param>
/// <param name="Calls">Number of ledger rows.</param>
/// <param name="EstimatedCalls">Rows whose token count is an estimate (about four characters per token) because the provider reported none, so tokens and cost are approximate.</param>
/// <param name="UnpricedCalls">Rows with no stored cost (no price was known when the call was made, or the call reported no usage), so <paramref name="Cost"/> is a lower bound when this is above zero.</param>
public sealed record SupportingUsage(
    long Tokens = 0,
    decimal Cost = 0m,
    int Calls = 0,
    int EstimatedCalls = 0,
    int UnpricedCalls = 0)
{
    /// <summary>No supporting usage.</summary>
    public static SupportingUsage None { get; } = new();
}

/// <summary>
/// Usage per agent. <c>AgentId</c> is null for usage that no agent caused (a document ingestion or an admin search); it is the
/// "unattributed" bucket. <c>TotalTokens</c> and <c>TotalCost</c> include <c>Supporting</c>.
/// </summary>
public sealed record AgentUsageSummary(
    string? AgentId,
    int SessionCount,
    long TotalTokens,
    decimal TotalCost,
    long CacheReadTokens = 0,
    long CacheWriteTokens = 0)
{
    /// <summary>The embedding and supporting-call part of the totals.</summary>
    public SupportingUsage Supporting { get; init; } = SupportingUsage.None;

    /// <summary>
    /// Every prompt token of the agent's calls: uncached input plus cache reads and writes. <c>CacheReadTokens</c> over this is the
    /// share of the prompt that was read from the cache.
    /// </summary>
    public long PromptTokens { get; init; }

    /// <summary>
    /// The name to show for <see cref="AgentId"/>, see <see cref="Lari.AI.Core.Agents.Domain.AgentLabelResolver"/>: the agent's current name, or, when the agent no longer exists,
    /// the name its ledger rows carried. Null when the agent is gone and no row named it (show "unknown agent" and the short id), and for the unattributed bucket.
    /// </summary>
    public string? AgentName { get; init; }

    /// <summary>True when the agent is no longer in the agent store (it was deleted).</summary>
    public bool Deleted { get; init; }
}

/// <summary>
/// Usage per user. <c>UserId</c> is null for usage without a user (a re-index by the system, sessions without a user); it is the
/// "unattributed" bucket. <c>TotalTokens</c> and <c>TotalCost</c> include <c>Supporting</c>.
/// </summary>
public sealed record UserUsageSummary(
    string? UserId,
    int SessionCount,
    long TotalTokens,
    decimal TotalCost)
{
    /// <summary>The embedding and supporting-call part of the totals.</summary>
    public SupportingUsage Supporting { get; init; } = SupportingUsage.None;
}

/// <summary>
/// Aggregated usage per provider and model across the reported window: chat completions of the sessions, and the embedding and
/// supporting calls of the ledger, so an embedding model has its own row. <c>TotalTokens</c> and <c>TotalCost</c> include <c>Supporting</c>.
/// </summary>
public sealed record ModelUsageSummary(
    string Provider,
    string ModelId,
    long TotalTokens,
    decimal TotalCost,
    long CacheReadTokens = 0,
    long CacheWriteTokens = 0)
{
    /// <summary>The embedding and supporting-call part of the totals.</summary>
    public SupportingUsage Supporting { get; init; } = SupportingUsage.None;
}

/// <summary>Aggregated embedding usage per purpose across the reported window.</summary>
public sealed record EmbeddingUsageSummary(
    string Purpose,
    long Tokens,
    decimal Cost,
    int UnavailableCalls = 0,
    int EstimatedCalls = 0);

/// <summary>
/// Usage analytics of a tenant over a window.
/// </summary>
/// <param name="Since">Start of the window.</param>
/// <param name="Until">End of the window.</param>
/// <param name="SessionCount">Sessions in the window.</param>
/// <param name="TotalTokens">Tokens in the window, supporting calls included.</param>
/// <param name="TotalCost">Cost in the window, supporting calls and generation included; a lower bound when calls were unpriced.</param>
/// <param name="Currency">Currency of <paramref name="TotalCost"/>.</param>
/// <param name="DailyBuckets">Usage per UTC day.</param>
/// <param name="ByAgent">Usage per agent.</param>
/// <param name="ByUser">Usage per user.</param>
/// <param name="ByModel">Usage per provider and model.</param>
/// <param name="EmbeddingByPurpose">Embedding usage per purpose.</param>
public sealed record UsageAnalyticsReport(
    DateTimeOffset Since,
    DateTimeOffset Until,
    int SessionCount,
    long TotalTokens,
    decimal TotalCost,
    string Currency,
    IReadOnlyList<UsageDailyBucket> DailyBuckets,
    IReadOnlyList<AgentUsageSummary> ByAgent,
    IReadOnlyList<UserUsageSummary> ByUser,
    IReadOnlyList<ModelUsageSummary> ByModel,
    IReadOnlyList<EmbeddingUsageSummary> EmbeddingByPurpose)
{
    /// <summary>
    /// The embedding and supporting-call usage of the ledger (see <see cref="SupportingUsage"/>). It is already part of
    /// <c>TotalTokens</c> and <c>TotalCost</c>, so the chat and generation part is the difference.
    /// </summary>
    public SupportingUsage Supporting { get; init; } = SupportingUsage.None;

    /// <summary>Ledger view of chat and agent executions: one row per executor, provider, model and agent, including runs without a session and failed attempts.</summary>
    public IReadOnlyList<ExecutionUsageSummary> ByExecution { get; init; } = [];

    /// <summary>
    /// Ledger rows of calls that reported no usage at all (zero tokens, no cost). They are counted here and never hidden as free;
    /// the tokens and the cost of the report are a lower bound when this is above zero.
    /// </summary>
    public long UnavailableCalls { get; init; }

    /// <summary>How many days of the window were read from the daily rollups (whole days that were rolled up and are clean).</summary>
    public int RolledDays { get; init; }

    /// <summary>How many days of the window were read from the raw stores (edge days of the window, today, the grace window, days not rolled yet or marked dirty). <c>RolledDays + RawDays</c> is the number of UTC days the window touches.</summary>
    public int RawDays { get; init; }

    /// <summary>The currencies present in the priced usage. More than one means <c>TotalCost</c> adds unlike units.</summary>
    public IReadOnlyList<string> Currencies { get; init; } = [];

    /// <summary>True when a store without in-database aggregation stopped at <c>Billing:Analytics:MaxLedgerRows</c>, so ledger-derived figures cover only the oldest rows of the window.</summary>
    public bool LedgerTruncated { get; init; }

    /// <summary>
    /// Image, speech, video and avatar generation by kind, billed unit, provider and model. Its costs are included in
    /// <c>TotalCost</c>, the daily buckets, <c>ByAgent</c> and <c>ByUser</c>; its units (images, seconds, characters) are never
    /// added to <c>TotalTokens</c>. Calls that could not be priced are counted per provider and model, not as free.
    /// </summary>
    public IReadOnlyList<GenerationUsageSummary> ByGeneration { get; init; } = [];
}

/// <summary>
/// The generation usage of one kind, billed unit, provider and model. <paramref name="Unit"/> is a price unit
/// (<c>per_image</c>, <c>per_second</c>, <c>per_1k_characters</c>, ...) and <paramref name="Units"/> the quantity billed in it; a row
/// for calls without a price has no unit, no cost and counts in <paramref name="UnpricedRecords"/>.
/// </summary>
public sealed record GenerationUsageSummary(
    string Kind,
    string? Unit,
    string Provider,
    string? ModelId,
    decimal Units,
    decimal Cost,
    int Records,
    int UnpricedRecords = 0,
    string Currency = "USD");

/// <summary>
/// Usage of chat and agent executions taken from the ledger, one row per executor, provider, model and agent.
/// The executor is the execution kind (<c>lari</c> for the native loop, <c>claude-code</c>, <c>codex</c>, <c>opencode</c> for a
/// CLI attempt) and the provider is the provider of the priced model (the route provider for a CLI attempt), so a chat that
/// changes agent or route shows up under each one.
/// </summary>
/// <param name="UnpricedRecords">Records whose cost is unknown (no price when the call was made, or no usage reported), so <see cref="Cost"/> is a lower bound when this is above zero.</param>
public sealed record ExecutionUsageSummary(
    string Executor,
    string? Model,
    string? AgentId,
    int Records,
    long Tokens,
    decimal Cost,
    int UnpricedRecords,
    long CacheReadTokens = 0,
    long CacheWriteTokens = 0)
{
    /// <summary>The provider of the priced model (the route provider for a CLI attempt); null when the row names none.</summary>
    public string? Provider { get; init; }

    /// <summary>Records of calls that reported no usage (zero tokens, no cost).</summary>
    public long UnavailableRecords { get; init; }

    /// <summary>Records whose token count is an estimate.</summary>
    public long EstimatedRecords { get; init; }

    /// <summary>The name to show for <see cref="AgentId"/>; see <see cref="AgentUsageSummary.AgentName"/>.</summary>
    public string? AgentName { get; init; }

    /// <summary>True when the agent is no longer in the agent store.</summary>
    public bool Deleted { get; init; }
}
