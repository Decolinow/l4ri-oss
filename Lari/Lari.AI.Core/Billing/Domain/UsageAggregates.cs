namespace Lari.AI.Core.Billing.Domain;

/// <summary>The rollup rows of a window, and whether a store without in-database aggregation stopped at its row cap.</summary>
public sealed record UsageAggregateResult(IReadOnlyList<UsageRollupRow> Rows, bool Truncated);

/// <summary>Ledger totals of one tenant for one user, agent and currency (budget sums). A null user or agent is a row without one.</summary>
public sealed record UsageLedgerTotal(
    string? UserId, string? AgentId, string Currency, long Tokens, decimal Cost, long CacheReadTokens = 0, long CacheWriteTokens = 0);

/// <summary>How many rows a store holds for one UTC day.</summary>
public sealed record UsageDayCount(DateOnly Day, long Rows);

/// <summary>The timestamps of the oldest and the newest row of a tenant.</summary>
public sealed record UsageLedgerBounds(DateTimeOffset Oldest, DateTimeOffset Newest);

/// <summary>The new cost of one ledger row; a null cost is written as null (unpriced).</summary>
public sealed record UsageCostUpdate(Guid Id, decimal? Cost, string? Currency);
