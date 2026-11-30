namespace Lari.AI.Core.Billing.Domain;

/// <summary>What a rollup row counts: ledger rows, generation rows, or sessions created. Ordinals are stored; never reorder.</summary>
public enum UsageRollupKind
{
    /// <summary>Rows of the usage ledger (model and embedding calls).</summary>
    Ledger = 0,
    /// <summary>Rows of the generation usage ledger.</summary>
    Generation = 1,
    /// <summary>Chat sessions created.</summary>
    SessionsStarted = 2
}

/// <summary>
/// The additive measures of a rollup row. Every field is a sum, so rows of different days or windows can be added.
/// </summary>
/// <param name="Cost">The sum of the stored (frozen) cost of the rows that have one.</param>
/// <param name="UnpricedCalls">Rows whose cost is null (an unavailable row has no cost either).</param>
/// <param name="Sessions">Sessions created; only <see cref="UsageRollupKind.SessionsStarted"/> rows carry it.</param>
/// <param name="Units">Billed generation units; only <see cref="UsageRollupKind.Generation"/> rows carry it.</param>
public sealed record UsageMeasures(
    long Calls = 0,
    long Tokens = 0,
    long InputTokens = 0,
    long OutputTokens = 0,
    long CacheReadTokens = 0,
    long CacheWriteTokens = 0,
    long CacheWrite1hTokens = 0,
    long ReasoningTokens = 0,
    decimal Cost = 0m,
    long UnpricedCalls = 0,
    long UnavailableCalls = 0,
    long EstimatedCalls = 0,
    long PartialCalls = 0,
    long Sessions = 0,
    decimal Units = 0m)
{
    /// <summary>Adds two sets of measures field by field.</summary>
    public static UsageMeasures operator +(UsageMeasures left, UsageMeasures right) => new(
        left.Calls + right.Calls,
        left.Tokens + right.Tokens,
        left.InputTokens + right.InputTokens,
        left.OutputTokens + right.OutputTokens,
        left.CacheReadTokens + right.CacheReadTokens,
        left.CacheWriteTokens + right.CacheWriteTokens,
        left.CacheWrite1hTokens + right.CacheWrite1hTokens,
        left.ReasoningTokens + right.ReasoningTokens,
        left.Cost + right.Cost,
        left.UnpricedCalls + right.UnpricedCalls,
        left.UnavailableCalls + right.UnavailableCalls,
        left.EstimatedCalls + right.EstimatedCalls,
        left.PartialCalls + right.PartialCalls,
        left.Sessions + right.Sessions,
        left.Units + right.Units);
}

/// <summary>
/// One row of the daily rollup: the measures of one tenant, UTC day, kind and dimension tuple. The dimensions are non-null
/// strings so a key is plain: a blank or whitespace value is the empty string ("none") at the source, in the store
/// aggregation and in <see cref="UsageRollupFold"/>, identically. A report maps <c>""</c> back to null (user, agent) or
/// to "unknown" (provider, model).
/// </summary>
/// <param name="Purpose">
/// <see cref="EmbeddingUsagePurpose"/> as an int; <see cref="UsageRollupRow.NoPurpose"/> for generation and sessions-started rows.
/// </param>
/// <param name="Executor">The execution kind of a chat call (<c>lari</c>, <c>claude-code</c>, ...); empty for the other rows.</param>
/// <param name="Operation">
/// Generation: the line item operation (<c>image:per_image</c>). Ledger rows of purpose <see cref="EmbeddingUsagePurpose.GenerationUnpriced"/>:
/// the collection field (the generation kind). Otherwise empty.
/// </param>
/// <param name="Currency">Ledger: the row currency, or USD when blank. Generation: the line item currency. Sessions started: empty.</param>
public sealed record UsageRollupRow(
    string TenantId,
    DateOnly Day,
    UsageRollupKind Kind,
    string UserId,
    string AgentId,
    string Provider,
    string Model,
    int Purpose,
    string Executor,
    string Operation,
    string Currency,
    UsageMeasures Measures)
{
    /// <summary>
    /// The name the agent of <see cref="AgentId"/> had when its ledger rows were written; empty when the rows carry none (and for generation and
    /// sessions-started rows). It is not part of <see cref="Key"/>: rows are grouped by agent id, and of several names the greatest (ordinal) one
    /// is kept, in the fold and in every store aggregation alike.
    /// </summary>
    public string AgentName { get; init; } = string.Empty;

    /// <summary>The purpose value of rows that have none.</summary>
    public const int NoPurpose = -1;

    /// <summary>The currency of a ledger row that names none.</summary>
    public const string DefaultCurrency = "USD";

    /// <summary>The key a row is merged on: everything except the measures.</summary>
    public (string TenantId, DateOnly Day, UsageRollupKind Kind, string UserId, string AgentId, string Provider, string Model, int Purpose, string Executor, string Operation, string Currency) Key
        => (TenantId, Day, Kind, UserId, AgentId, Provider, Model, Purpose, Executor, Operation, Currency);
}

/// <summary>The shape version of the rollup rows. A stored day with another version is rolled again; nothing reads an older shape.</summary>
public static class UsageRollupSchema
{
    /// <summary>The current version of the rollup shape.</summary>
    public const int Current = 1;
}

/// <summary>
/// The rolled rows of one tenant and one UTC day, with the row counts of the raw stores they were built from (the verification
/// compares those counts with <c>CountByDayAsync</c> to find a late row).
/// </summary>
public sealed record UsageRollupDay(
    string TenantId,
    DateOnly Day,
    int SchemaVersion,
    long LedgerRows,
    long GenerationRows,
    DateTimeOffset RolledAt,
    IReadOnlyList<UsageRollupRow> Rows);

/// <summary>What a store knows about a rolled day without its rows. <paramref name="Dirty"/> days are rolled again.</summary>
public sealed record UsageRollupDayState(
    string TenantId,
    DateOnly Day,
    int SchemaVersion,
    long LedgerRows,
    long GenerationRows,
    DateTimeOffset RolledAt,
    bool Dirty)
{
    /// <summary>True when the rows of the day can be read as they are: not dirty and written in the current shape.</summary>
    public bool IsClean => !Dirty && SchemaVersion == UsageRollupSchema.Current;
}

/// <summary>
/// The rollup job's bookkeeping for one tenant. <paramref name="RawPurgedBefore"/> is exclusive: days before it have no raw rows any more
/// and are never rolled again.
/// </summary>
public sealed record UsageRollupTenantState(
    string TenantId,
    DateTimeOffset? LastPassAt,
    DateTimeOffset? LastVerificationAt,
    DateOnly? RawPurgedBefore,
    DateTimeOffset UpdatedAt);
