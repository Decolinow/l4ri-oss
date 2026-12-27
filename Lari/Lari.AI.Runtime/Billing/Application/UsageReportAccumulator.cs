using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// Folds <see cref="UsageRollupRow"/>s into a <see cref="UsageAnalyticsReport"/>. It never sees a ledger record: rows come from the
/// daily rollups and from the store aggregations of the raw days alike, so the rollup path and the raw path cannot disagree on a rule.
/// Memory is bounded by the number of distinct days, agents, users, models and executors, never by the number of calls.
/// </summary>
/// <remarks>
/// What a row means in the report: a ledger row of purpose <see cref="EmbeddingUsagePurpose.ChatCompletion"/> is chat; every other
/// ledger row except <see cref="EmbeddingUsagePurpose.GenerationUnpriced"/> is supporting usage (embeddings and supporting model calls);
/// a <c>GenerationUnpriced</c> row is a generation call without a price (counted, never a cost); a generation row adds cost only (its
/// units are never added to tokens); a sessions-started row adds the session count. A blank user or agent is the unattributed
/// bucket (null), a blank provider or model is "unknown".
/// </remarks>
public sealed class UsageReportAccumulator
{
    private readonly record struct Totals(long Tokens, decimal Cost, long CacheRead, long CacheWrite, long Input = 0)
    {
        public Totals Add(UsageMeasures m) => new(Tokens + m.Tokens, Cost + m.Cost, CacheRead + m.CacheReadTokens, CacheWrite + m.CacheWriteTokens, Input + m.InputTokens);
    }

    private readonly record struct Supporting(long Tokens, decimal Cost, long Calls, long Estimated, long Unpriced)
    {
        public Supporting Add(UsageMeasures m) => new(Tokens + m.Tokens, Cost + m.Cost, Calls + m.Calls, Estimated + m.EstimatedCalls, Unpriced + m.UnpricedCalls);

        public SupportingUsage ToUsage() => new(Tokens, Cost, (int)Calls, (int)Estimated, (int)Unpriced);
    }

    private sealed class Bucket
    {
        public long Sessions;
        public Totals Chat;
        public Totals Other;
        public Supporting Supporting;
    }

    private readonly Dictionary<DateOnly, (long Sessions, Totals Totals)> _byDay = new();
    private readonly Dictionary<string, Bucket> _byAgent = new(StringComparer.Ordinal);
    // The name a ledger row carried for an agent, from the newest day that had one (the greatest of that day's names).
    private readonly Dictionary<string, (DateOnly Day, string Name)> _agentNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Bucket> _byUser = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Provider, string Model), Bucket> _byModel = new();
    private readonly Dictionary<int, (long Tokens, decimal Cost, long Unavailable, long Estimated)> _byPurpose = new();
    private readonly Dictionary<(string Executor, string Provider, string Model, string Agent), (long Records, long Tokens, decimal Cost, long Unpriced, long CacheRead, long CacheWrite, long Unavailable, long Estimated)> _byExecution = new();
    private readonly Dictionary<(string Kind, string? Unit, string Provider, string Model, string Currency), (decimal Units, decimal Cost, long Records, long Unpriced)> _byGeneration = new();
    private readonly Dictionary<string, decimal> _currencyCost = new(StringComparer.OrdinalIgnoreCase);
    private long _sessions;
    private long _tokens;
    private decimal _ledgerCost;
    private decimal _generationCost;
    private long _unavailable;
    private Supporting _supporting;

    /// <summary>How many rows were folded.</summary>
    public long Rows { get; private set; }

    /// <summary>Adds every row to the totals.</summary>
    public void Add(IEnumerable<UsageRollupRow> rows)
    {
        foreach (var row in rows) Add(row);
    }

    /// <summary>Adds the rolled days: each view goes to its own part of the report, so nothing is counted twice.</summary>
    public void Add(UsageRollupMergedRows merged)
    {
        foreach (var row in merged.Totals) AddTotals(row);
        foreach (var row in merged.Daily) AddDaily(row);
    }

    /// <summary>Adds one row to the totals.</summary>
    public void Add(UsageRollupRow row)
    {
        AddTotals(row);
        AddDaily(row);
    }

    private void AddDaily(UsageRollupRow row)
    {
        var m = row.Measures;
        switch (row.Kind)
        {
            case UsageRollupKind.Ledger when row.Purpose != (int)EmbeddingUsagePurpose.GenerationUnpriced:
            {
                var day = _byDay.GetValueOrDefault(row.Day);
                _byDay[row.Day] = (day.Sessions, day.Totals.Add(m));
                break;
            }

            case UsageRollupKind.Generation when !IsUnpricedOnly(m):
            {
                var day = _byDay.GetValueOrDefault(row.Day);
                _byDay[row.Day] = (day.Sessions, day.Totals with { Cost = day.Totals.Cost + m.Cost });
                break;
            }

            case UsageRollupKind.SessionsStarted:
            {
                var day = _byDay.GetValueOrDefault(row.Day);
                _byDay[row.Day] = (day.Sessions + m.Sessions, day.Totals);
                break;
            }
        }
    }

    private static bool IsUnpricedOnly(UsageMeasures m) => m.UnpricedCalls > 0 && m.UnpricedCalls >= m.Calls;

    private void AddTotals(UsageRollupRow row)
    {
        Rows++;
        switch (row.Kind)
        {
            case UsageRollupKind.Ledger:
                AddLedger(row);
                break;
            case UsageRollupKind.Generation:
                AddGeneration(row);
                break;
            case UsageRollupKind.SessionsStarted:
                AddSessions(row);
                break;
        }
    }

    private static string? OrNull(string value) => value.Length == 0 ? null : value;

    private static string OrUnknown(string value) => value.Length == 0 ? "unknown" : value;

    private static Bucket Get<TKey>(Dictionary<TKey, Bucket> map, TKey key) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var bucket)) map[key] = bucket = new Bucket();
        return bucket;
    }

    private void AddCurrency(string currency, decimal cost)
    {
        if (cost > 0) _currencyCost[currency] = _currencyCost.GetValueOrDefault(currency) + cost;
    }

    /// <summary>The name ledger rows carried for each agent id: the newest day's name wins, the greatest ordinal one on a tie. An empty name is ignored.</summary>
    public IReadOnlyDictionary<string, string> AgentNames => _agentNames.ToDictionary(pair => pair.Key, pair => pair.Value.Name, StringComparer.Ordinal);

    private void NoteAgentName(UsageRollupRow row)
    {
        if (row.AgentId.Length == 0 || row.AgentName.Length == 0) return;
        if (_agentNames.TryGetValue(row.AgentId, out var known)
            && (known.Day > row.Day || (known.Day == row.Day && string.CompareOrdinal(known.Name, row.AgentName) >= 0)))
        {
            return;
        }

        _agentNames[row.AgentId] = (row.Day, row.AgentName);
    }

    private void AddLedger(UsageRollupRow row)
    {
        NoteAgentName(row);
        var m = row.Measures;
        if (row.Purpose == (int)EmbeddingUsagePurpose.GenerationUnpriced)
        {
            // A generation call without a price: counted per kind, provider and model, never as a cost.
            var key = (OrUnknown(row.Operation), (string?)null, OrUnknown(row.Provider), row.Model, UsageRollupRow.DefaultCurrency);
            var current = _byGeneration.GetValueOrDefault(key);
            _byGeneration[key] = (current.Units, current.Cost, current.Records, current.Unpriced + m.Calls);
            return;
        }

        var chat = row.Purpose == (int)EmbeddingUsagePurpose.ChatCompletion;
        _tokens += m.Tokens;
        _ledgerCost += m.Cost;
        _unavailable += m.UnavailableCalls;
        AddCurrency(row.Currency, m.Cost);

        var agent = Get(_byAgent, row.AgentId);
        var user = Get(_byUser, row.UserId);
        var model = Get(_byModel, (OrUnknown(row.Provider), OrUnknown(row.Model)));
        if (chat)
        {
            agent.Chat = agent.Chat.Add(m);
            user.Chat = user.Chat.Add(m);
            model.Chat = model.Chat.Add(m);

            var executionKey = (OrUnknown(row.Executor), OrUnknown(row.Provider), row.Model, row.AgentId);
            var e = _byExecution.GetValueOrDefault(executionKey);
            _byExecution[executionKey] = (
                e.Records + m.Calls, e.Tokens + m.Tokens, e.Cost + m.Cost, e.Unpriced + m.UnpricedCalls,
                e.CacheRead + m.CacheReadTokens, e.CacheWrite + m.CacheWriteTokens,
                e.Unavailable + m.UnavailableCalls, e.Estimated + m.EstimatedCalls);
            return;
        }

        // Supporting usage: embeddings and supporting model calls. Part of every total, shown on its own too.
        agent.Other = agent.Other.Add(m);
        user.Other = user.Other.Add(m);
        model.Other = model.Other.Add(m);
        agent.Supporting = agent.Supporting.Add(m);
        user.Supporting = user.Supporting.Add(m);
        model.Supporting = model.Supporting.Add(m);
        _supporting = _supporting.Add(m);
        var purpose = _byPurpose.GetValueOrDefault(row.Purpose);
        _byPurpose[row.Purpose] = (purpose.Tokens + m.Tokens, purpose.Cost + m.Cost, purpose.Unavailable + m.UnavailableCalls, purpose.Estimated + m.EstimatedCalls);
    }

    private void AddGeneration(UsageRollupRow row)
    {
        var m = row.Measures;
        var unpriced = m.UnpricedCalls;
        if (IsUnpricedOnly(m))
        {
            // Generation calls without a price: counted per kind, provider and model, never as a cost (the same as the legacy ledger rows).
            var unpricedKey = (OrUnknown(row.Operation), (string?)null, OrUnknown(row.Provider), row.Model, UsageRollupRow.DefaultCurrency);
            var known = _byGeneration.GetValueOrDefault(unpricedKey);
            _byGeneration[unpricedKey] = (known.Units, known.Cost, known.Records, known.Unpriced + unpriced);
            return;
        }

        _generationCost += m.Cost;
        AddCurrency(row.Currency, m.Cost);

        var agent = Get(_byAgent, row.AgentId);
        agent.Other = agent.Other with { Cost = agent.Other.Cost + m.Cost };
        var user = Get(_byUser, row.UserId);
        user.Other = user.Other with { Cost = user.Other.Cost + m.Cost };

        var colon = row.Operation.IndexOf(':');
        var kind = colon < 0 ? row.Operation : row.Operation[..colon];
        var unit = colon < 0 ? null : row.Operation[(colon + 1)..];
        var key = (kind, unit, OrUnknown(row.Provider), row.Model, row.Currency);
        var g = _byGeneration.GetValueOrDefault(key);
        _byGeneration[key] = (g.Units + m.Units, g.Cost + m.Cost, g.Records + m.Calls - unpriced, g.Unpriced + unpriced);
    }

    private void AddSessions(UsageRollupRow row)
    {
        var count = row.Measures.Sessions;
        _sessions += count;
        Get(_byAgent, row.AgentId).Sessions += count;
        Get(_byUser, row.UserId).Sessions += count;
    }

    /// <summary>Builds the report for the period from the rows added so far.</summary>
    public UsageAnalyticsReport Build(DateTimeOffset since, DateTimeOffset until, bool ledgerTruncated, int rolledDays, int rawDays)
    {
        var daily = _byDay
            .Select(pair => new UsageDailyBucket(
                pair.Key, (int)pair.Value.Sessions, pair.Value.Totals.Tokens, pair.Value.Totals.Cost, pair.Value.Totals.CacheRead, pair.Value.Totals.CacheWrite))
            .OrderBy(bucket => bucket.Date)
            .ToArray();

        var byAgent = _byAgent
            .Select(pair =>
            {
                var b = pair.Value;
                return new AgentUsageSummary(
                    OrNull(pair.Key), (int)b.Sessions, b.Chat.Tokens + b.Other.Tokens, b.Chat.Cost + b.Other.Cost,
                    b.Chat.CacheRead + b.Other.CacheRead, b.Chat.CacheWrite + b.Other.CacheWrite)
                {
                    Supporting = b.Supporting.ToUsage(),
                    PromptTokens = b.Chat.Input + b.Chat.CacheRead + b.Chat.CacheWrite + b.Other.Input + b.Other.CacheRead + b.Other.CacheWrite
                };
            })
            .OrderByDescending(summary => summary.TotalCost)
            .ThenByDescending(summary => summary.TotalTokens)
            .ThenBy(summary => summary.AgentId, StringComparer.Ordinal)
            .ToArray();

        var byUser = _byUser
            .Select(pair =>
            {
                var b = pair.Value;
                return new UserUsageSummary(OrNull(pair.Key), (int)b.Sessions, b.Chat.Tokens + b.Other.Tokens, b.Chat.Cost + b.Other.Cost)
                { Supporting = b.Supporting.ToUsage() };
            })
            .OrderByDescending(summary => summary.TotalCost)
            .ThenByDescending(summary => summary.TotalTokens)
            .ThenBy(summary => summary.UserId, StringComparer.Ordinal)
            .ToArray();

        // Sessions and generation cost have no model: a model row exists only when a ledger row named it.
        var byModel = _byModel
            .Where(pair => pair.Value.Chat != default || pair.Value.Other != default || pair.Value.Supporting != default)
            .Select(pair =>
            {
                var b = pair.Value;
                return new ModelUsageSummary(
                    pair.Key.Provider, pair.Key.Model, b.Chat.Tokens + b.Other.Tokens, b.Chat.Cost + b.Other.Cost,
                    b.Chat.CacheRead + b.Other.CacheRead, b.Chat.CacheWrite + b.Other.CacheWrite)
                { Supporting = b.Supporting.ToUsage() };
            })
            .OrderByDescending(summary => summary.TotalCost)
            .ThenByDescending(summary => summary.TotalTokens)
            .ThenBy(summary => summary.Provider, StringComparer.Ordinal)
            .ThenBy(summary => summary.ModelId, StringComparer.Ordinal)
            .ToArray();

        var byPurpose = _byPurpose
            .Select(pair => new EmbeddingUsageSummary(
                ((EmbeddingUsagePurpose)pair.Key).ToString(), pair.Value.Tokens, pair.Value.Cost, (int)pair.Value.Unavailable, (int)pair.Value.Estimated))
            .OrderByDescending(item => item.Tokens)
            .ThenBy(item => item.Purpose, StringComparer.Ordinal)
            .ToArray();

        var byExecution = _byExecution
            .Select(pair => new ExecutionUsageSummary(
                pair.Key.Executor, OrNull(pair.Key.Model), OrNull(pair.Key.Agent), (int)pair.Value.Records, pair.Value.Tokens, pair.Value.Cost,
                (int)pair.Value.Unpriced, pair.Value.CacheRead, pair.Value.CacheWrite)
            {
                Provider = pair.Key.Provider == "unknown" ? null : pair.Key.Provider,
                UnavailableRecords = pair.Value.Unavailable,
                EstimatedRecords = pair.Value.Estimated
            })
            .OrderByDescending(summary => summary.Cost)
            .ThenByDescending(summary => summary.Tokens)
            .ThenBy(summary => summary.Executor, StringComparer.Ordinal)
            .ThenBy(summary => summary.Provider, StringComparer.Ordinal)
            .ThenBy(summary => summary.Model, StringComparer.Ordinal)
            .ThenBy(summary => summary.AgentId, StringComparer.Ordinal)
            .ToArray();

        var byGeneration = _byGeneration
            .Select(pair => new GenerationUsageSummary(
                pair.Key.Kind, pair.Key.Unit, pair.Key.Provider, OrNull(pair.Key.Model), pair.Value.Units, pair.Value.Cost,
                (int)pair.Value.Records, (int)pair.Value.Unpriced, pair.Key.Currency))
            .OrderByDescending(summary => summary.Cost)
            .ThenBy(summary => summary.Kind, StringComparer.Ordinal)
            .ThenBy(summary => summary.Provider, StringComparer.Ordinal)
            .ThenBy(summary => summary.ModelId, StringComparer.Ordinal)
            .ThenBy(summary => summary.Unit, StringComparer.Ordinal)
            .ThenBy(summary => summary.Currency, StringComparer.Ordinal)
            .ToArray();

        // The report currency is the one with the largest cost (USD when nothing was priced). More than one currency in Currencies
        // means TotalCost adds unlike units.
        var currency = _currencyCost.Count == 0
            ? UsageRollupRow.DefaultCurrency
            : _currencyCost.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).First().Key;

        return new UsageAnalyticsReport(
            since,
            until,
            (int)_sessions,
            _tokens,
            _ledgerCost + _generationCost,
            currency,
            daily,
            byAgent,
            byUser,
            byModel,
            byPurpose)
        {
            Supporting = _supporting.ToUsage(),
            ByExecution = byExecution,
            Currencies = _currencyCost.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            LedgerTruncated = ledgerTruncated,
            ByGeneration = byGeneration,
            UnavailableCalls = _unavailable,
            RolledDays = rolledDays,
            RawDays = rawDays
        };
    }
}
