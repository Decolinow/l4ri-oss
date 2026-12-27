using Lari.AI.Core.Conversations.Domain;

namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// The rules that turn ledger rows, generation rows and created sessions into <see cref="UsageRollupRow"/>s, in plain C#: the one
/// place the rules exist as code, the default of the store port members (a store without in-database aggregation folds over
/// its pages) and the oracle the store pipelines and queries are tested against. It is pure: the same rows always give the same
/// rollup, in any order.
/// </summary>
/// <remarks>
/// A day is the UTC date of the row's timestamp (a session's creation time). A dimension is trimmed and blank means "" (none);
/// a blank ledger currency is USD. A null token count counts as zero; <c>Cost</c> sums only the rows that have one.
/// </remarks>
public static class UsageRollupFold
{
    /// <summary>The UTC day of an instant.</summary>
    public static DateOnly DayOf(DateTimeOffset instant) => DateOnly.FromDateTime(instant.UtcDateTime);

    /// <summary>The dimension value of a possibly blank string: trimmed, never null.</summary>
    public static string Normalize(string? value) => value is null ? string.Empty : value.Trim();

    /// <summary>Folds ledger rows into rollup rows.</summary>
    public static IReadOnlyList<UsageRollupRow> FromLedger(IEnumerable<EmbeddingUsageRecord> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var accumulator = new Accumulator();
        foreach (var row in rows) accumulator.Add(row);
        return accumulator.ToRows();
    }

    /// <summary>Folds generation rows into rollup rows.</summary>
    public static IReadOnlyList<UsageRollupRow> FromGeneration(IEnumerable<GenerationUsageRecord> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var accumulator = new Accumulator();
        foreach (var row in rows) accumulator.Add(row);
        return accumulator.ToRows();
    }

    /// <summary>
    /// Folds chat sessions into rollup rows (kind <see cref="UsageRollupKind.SessionsStarted"/>).
    /// </summary>
    public static IReadOnlyList<UsageRollupRow> FromSessions(IEnumerable<ChatSession> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        var accumulator = new Accumulator();
        foreach (var session in sessions) accumulator.Add(session);
        return accumulator.ToRows();
    }

    /// <summary>
    /// Budget sums of ledger rows: per user, agent and currency, every purpose except <see cref="EmbeddingUsagePurpose.GenerationUnpriced"/>
    /// (those rows carry no tokens and no cost), with <see cref="UsageLedgerTotal.Tokens"/> the sum of <see cref="EmbeddingUsageRecord.Tokens"/>.
    /// </summary>
    public static IReadOnlyList<UsageLedgerTotal> SumLedger(IEnumerable<EmbeddingUsageRecord> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var totals = new Dictionary<(string User, string Agent, string Currency), (long Tokens, decimal Cost, long CacheRead, long CacheWrite)>();
        foreach (var row in rows)
        {
            if (row.Purpose == EmbeddingUsagePurpose.GenerationUnpriced) continue;
            var key = (Normalize(row.UserId), Normalize(row.AgentId), CurrencyOf(row.Currency));
            totals.TryGetValue(key, out var current);
            totals[key] = (current.Tokens + row.Tokens, current.Cost + (row.Cost ?? 0m),
                current.CacheRead + (row.CacheReadTokens ?? 0), current.CacheWrite + (row.CacheWriteTokens ?? 0));
        }

        return totals
            .Select(entry => new UsageLedgerTotal(
                entry.Key.User.Length == 0 ? null : entry.Key.User,
                entry.Key.Agent.Length == 0 ? null : entry.Key.Agent,
                entry.Key.Currency,
                entry.Value.Tokens,
                entry.Value.Cost,
                entry.Value.CacheRead,
                entry.Value.CacheWrite))
            .ToArray();
    }

    /// <summary>Rows per UTC day, oldest day first.</summary>
    public static IReadOnlyList<UsageDayCount> CountByDay(IEnumerable<DateTimeOffset> timestamps)
    {
        ArgumentNullException.ThrowIfNull(timestamps);
        return timestamps
            .GroupBy(DayOf)
            .OrderBy(group => group.Key)
            .Select(group => new UsageDayCount(group.Key, group.LongCount()))
            .ToArray();
    }

    /// <summary>Orders rollup rows by their key, so two results can be compared field by field.</summary>
    public static IReadOnlyList<UsageRollupRow> Ordered(IEnumerable<UsageRollupRow> rows)
        => rows
            .OrderBy(row => row.TenantId, StringComparer.Ordinal)
            .ThenBy(row => row.Day)
            .ThenBy(row => row.Kind)
            .ThenBy(row => row.UserId, StringComparer.Ordinal)
            .ThenBy(row => row.AgentId, StringComparer.Ordinal)
            .ThenBy(row => row.Provider, StringComparer.Ordinal)
            .ThenBy(row => row.Model, StringComparer.Ordinal)
            .ThenBy(row => row.Purpose)
            .ThenBy(row => row.Executor, StringComparer.Ordinal)
            .ThenBy(row => row.Operation, StringComparer.Ordinal)
            .ThenBy(row => row.Currency, StringComparer.Ordinal)
            .ToArray();

    private static string CurrencyOf(string? currency)
    {
        var normalized = Normalize(currency);
        return normalized.Length == 0 ? UsageRollupRow.DefaultCurrency : normalized;
    }

    /// <summary>Folds rows one at a time, so a store can page over millions of rows without holding them.</summary>
    public sealed class Accumulator
    {
        private readonly Dictionary<(string TenantId, DateOnly Day, UsageRollupKind Kind, string UserId, string AgentId, string Provider, string Model, int Purpose, string Executor, string Operation, string Currency), UsageMeasures> _rows = new();

        private readonly Dictionary<(string TenantId, DateOnly Day, UsageRollupKind Kind, string UserId, string AgentId, string Provider, string Model, int Purpose, string Executor, string Operation, string Currency), string> _agentNames = new();

        /// <summary>How many source rows were added.</summary>
        public long SourceRows { get; private set; }

        /// <summary>Adds a ledger row to the accumulator.</summary>
        public void Add(EmbeddingUsageRecord row)
        {
            var key = (row.TenantId, DayOf(row.Timestamp), UsageRollupKind.Ledger,
                Normalize(row.UserId), Normalize(row.AgentId), Normalize(row.ModuleName), Normalize(row.Model),
                (int)row.Purpose, Normalize(row.Executor),
                row.Purpose == EmbeddingUsagePurpose.GenerationUnpriced ? Normalize(row.Collection) : string.Empty,
                CurrencyOf(row.Currency));
            var agentName = Normalize(row.AgentName);
            if (agentName.Length > 0)
            {
                _agentNames[key] = _agentNames.TryGetValue(key, out var known) && string.CompareOrdinal(known, agentName) >= 0 ? known : agentName;
            }

            Merge(key, new UsageMeasures(
                Calls: 1,
                Tokens: row.Tokens,
                InputTokens: row.InputTokens ?? 0,
                OutputTokens: row.OutputTokens ?? 0,
                CacheReadTokens: row.CacheReadTokens ?? 0,
                CacheWriteTokens: row.CacheWriteTokens ?? 0,
                CacheWrite1hTokens: row.CacheWrite1hTokens ?? 0,
                ReasoningTokens: row.ReasoningTokens ?? 0,
                Cost: row.Cost ?? 0m,
                UnpricedCalls: row.Cost is null ? 1 : 0,
                UnavailableCalls: row.UsageUnavailable ? 1 : 0,
                EstimatedCalls: row.IsEstimated ? 1 : 0,
                PartialCalls: row.IsPartial ? 1 : 0));
        }

        /// <summary>Adds a generation row to the accumulator.</summary>
        public void Add(GenerationUsageRecord row)
        {
            var key = (row.TenantId, DayOf(row.Timestamp), UsageRollupKind.Generation,
                Normalize(row.UserId), Normalize(row.AgentId), Normalize(row.LineItem.ProviderName), Normalize(row.ModelId),
                UsageRollupRow.NoPurpose, string.Empty, Normalize(row.LineItem.Operation), CurrencyOf(row.LineItem.Currency));
            Merge(key, new UsageMeasures(Calls: 1, Cost: row.LineItem.TotalCost, Units: row.LineItem.Units, UnpricedCalls: row.Unpriced ? 1 : 0));
        }

        /// <summary>Adds a session to the accumulator.</summary>
        public void Add(ChatSession session)
        {
            var key = (session.TenantId, DayOf(session.CreatedAt), UsageRollupKind.SessionsStarted,
                Normalize(session.UserId), session.DefaultAgentId is { } agent ? agent.Value.ToString() : string.Empty,
                string.Empty, string.Empty, UsageRollupRow.NoPurpose, string.Empty, string.Empty, string.Empty);
            Merge(key, new UsageMeasures(Sessions: 1));
        }

        /// <summary>The folded rows, in key order.</summary>
        public IReadOnlyList<UsageRollupRow> ToRows()
            => Ordered(_rows.Select(entry => new UsageRollupRow(
                entry.Key.TenantId, entry.Key.Day, entry.Key.Kind, entry.Key.UserId, entry.Key.AgentId, entry.Key.Provider,
                entry.Key.Model, entry.Key.Purpose, entry.Key.Executor, entry.Key.Operation, entry.Key.Currency, entry.Value)
            {
                AgentName = _agentNames.GetValueOrDefault(entry.Key) ?? string.Empty
            }));

        private void Merge(
            (string TenantId, DateOnly Day, UsageRollupKind Kind, string UserId, string AgentId, string Provider, string Model, int Purpose, string Executor, string Operation, string Currency) key,
            UsageMeasures measures)
        {
            SourceRows++;
            _rows[key] = _rows.TryGetValue(key, out var current) ? current + measures : measures;
        }
    }
}
