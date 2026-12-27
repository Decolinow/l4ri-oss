using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Ports;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// Builds the usage report from rollup rows: the whole UTC days of the window that were rolled up come from the daily rollups, every
/// other day (the partial edge days, today, the grace window, days not rolled yet or marked dirty) from the store aggregations of
/// the raw rows, and one <see cref="UsageReportAccumulator"/> folds both. Neither path reads a ledger record into the application,
/// so memory does not grow with the number of calls, and the two paths cannot disagree on a rule.
/// </summary>
/// <remarks>
/// The ledger is the fact: chat completions, embeddings and supporting calls come from its rows (the day, user and agent are
/// those of the call), generation cost from the generation rows, and the session count from the sessions created in the window.
/// Without a rollup store, with rollups switched off or with <see cref="UsageReportSource.Raw"/> the whole window is raw.
/// <see cref="UsageRollupFold"/> remains the oracle the store aggregations are tested against and the fallback of a store that only pages.
/// </remarks>
public sealed class UsageAnalyticsService : IUsageAnalyticsService
{
    private readonly IChatSessionStore _sessionStore;
    private readonly IEmbeddingUsageStore? _ledger;
    private readonly IGenerationUsageStore? _generation;
    private readonly IUsageRollupStore? _rollups;
    private readonly UsageAnalyticsOptions _options;
    private readonly IAgentRegistry? _agents;

    /// <summary>Creates the service.</summary>
    public UsageAnalyticsService(
        IChatSessionStore sessionStore,
        IEmbeddingUsageStore? embeddingUsageStore = null,
        IGenerationUsageStore? generationUsageStore = null,
        IUsageRollupStore? rollupStore = null,
        UsageAnalyticsOptions? options = null,
        IAgentRegistry? agentRegistry = null)
    {
        _agents = agentRegistry;
        _sessionStore = sessionStore;
        _ledger = embeddingUsageStore;
        _generation = generationUsageStore;
        _rollups = rollupStore;
        _options = options ?? new UsageAnalyticsOptions();
    }

    /// <inheritdoc />
    public async ValueTask<UsageAnalyticsReport> GetReportAsync(
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset until,
        CancellationToken cancellationToken = default,
        UsageReportSource source = UsageReportSource.Auto)
    {
        // The window is a query parameter: the day loops add a day past its last one, which the calendar does not have after 9999-12-30.
        var latest = new DateTimeOffset(9999, 12, 30, 23, 59, 59, TimeSpan.Zero);
        var earliest = new DateTimeOffset(1, 1, 2, 0, 0, 0, TimeSpan.Zero);
        if (until > latest) until = latest;
        if (since < earliest) since = earliest;
        var firstDay = UsageRollupFold.DayOf(since);
        var lastDay = UsageRollupFold.DayOf(until);
        var windowEnd = until == DateTimeOffset.MaxValue ? until : until.AddTicks(1); // exclusive

        var dayCount = Math.Max(0, lastDay.DayNumber - firstDay.DayNumber + 1);
        var rolled = new HashSet<DateOnly>();
        var accumulator = new UsageReportAccumulator();

        if (source == UsageReportSource.Auto && _options.RollupsEnabled && _rollups is not null && dayCount > 0)
        {
            var states = await _rollups.ListDayStatesAsync(tenantId, firstDay, lastDay, cancellationToken);
            foreach (var state in await RolledUsageDays.ReadableAsync(_rollups, tenantId, states, cancellationToken))
            {
                // A day is read from its rollup only when the window covers all of it (and the rollup is one to read).
                var dayStart = UsageRollupBuilder.StartOf(state.Day);
                if (since <= dayStart && windowEnd >= dayStart.AddDays(1)) rolled.Add(state.Day);
            }

            if (rolled.Count > 0)
            {
                accumulator.Add(await _rollups.MergeRowsAsync(tenantId, rolled, cancellationToken));
            }
        }

        var truncated = false;
        foreach (var (from, to) in RawRanges(firstDay, lastDay, rolled, since, windowEnd))
        {
            truncated |= await AddRawRangeAsync(accumulator, tenantId, from, to, cancellationToken);
        }

        return await NameAgentsAsync(
            tenantId, accumulator.Build(since, until, truncated, rolled.Count, dayCount - rolled.Count), accumulator.AgentNames, cancellationToken);
    }

    /// <summary>
    /// Names the agents of the report, with the shared <see cref="AgentLabelResolver"/> (the rule of the run history too): the agent store's current name, else the name the ledger rows
    /// carried and <c>Deleted</c>. Without an agent registry nothing is known about existence, so the snapshot is used and nothing is flagged.
    /// </summary>
    private async ValueTask<UsageAnalyticsReport> NameAgentsAsync(
        string tenantId, UsageAnalyticsReport report, IReadOnlyDictionary<string, string> snapshots, CancellationToken cancellationToken)
    {
        var ids = report.ByAgent.Select(row => row.AgentId).Concat(report.ByExecution.Select(row => row.AgentId))
            .Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return report;

        var names = await AgentLabelResolver.ResolveAsync(
            _agents,
            tenantId,
            ids.Select(id => new KeyValuePair<string, string?>(id, snapshots.GetValueOrDefault(id))),
            cancellationToken);

        (string? Name, bool Deleted) Of(string? id) => id is not null && names.TryGetValue(id, out var label) ? label : (null, false);
        return report with
        {
            ByAgent = report.ByAgent.Select(row => row with { AgentName = Of(row.AgentId).Name, Deleted = Of(row.AgentId).Deleted }).ToArray(),
            ByExecution = report.ByExecution.Select(row => row with { AgentName = Of(row.AgentId).Name, Deleted = Of(row.AgentId).Deleted }).ToArray()
        };
    }

    /// <summary>The windows of the raw days: consecutive raw days merged, the first and the last clipped to the report window.</summary>
    private static IEnumerable<(DateTimeOffset From, DateTimeOffset ToExclusive)> RawRanges(
        DateOnly firstDay, DateOnly lastDay, HashSet<DateOnly> rolled, DateTimeOffset since, DateTimeOffset windowEnd)
    {
        DateOnly? start = null;
        for (var day = firstDay; day <= lastDay; day = day.AddDays(1))
        {
            if (rolled.Contains(day))
            {
                if (start is { } open) yield return Clip(open, day, since, windowEnd);
                start = null;
            }
            else
            {
                start ??= day;
            }
        }

        if (start is { } last) yield return Clip(last, lastDay.AddDays(1), since, windowEnd);
    }

    private static (DateTimeOffset From, DateTimeOffset ToExclusive) Clip(
        DateOnly firstDay, DateOnly dayAfterLast, DateTimeOffset since, DateTimeOffset windowEnd)
    {
        var from = UsageRollupBuilder.StartOf(firstDay);
        var to = UsageRollupBuilder.StartOf(dayAfterLast);
        return (from < since ? since : from, to > windowEnd ? windowEnd : to);
    }

    /// <summary>Reads one raw range through the store aggregations. Returns true when a store stopped at its row cap.</summary>
    private async Task<bool> AddRawRangeAsync(
        UsageReportAccumulator accumulator, string tenantId, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        if (to <= from) return false;
        var truncated = false;
        if (_ledger is not null)
        {
            var ledger = await _ledger.AggregateAsync(tenantId, from, to, _options.MaxLedgerRows, cancellationToken);
            accumulator.Add(ledger.Rows);
            truncated |= ledger.Truncated;
        }

        if (_generation is not null)
        {
            var generation = await _generation.AggregateAsync(tenantId, from, to, _options.MaxLedgerRows, cancellationToken);
            accumulator.Add(generation.Rows);
            truncated |= generation.Truncated;
        }

        accumulator.Add(await _sessionStore.CountCreatedAsync(tenantId, from, to, cancellationToken));
        return truncated;
    }
}
