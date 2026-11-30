using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Ports;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// Builds the rollup of one tenant and one UTC day from the raw stores: the ledger and the generation aggregation computed by the
/// stores themselves and the sessions created that day. Nothing here decides what a row means; the rules are those of
/// <see cref="UsageRollupFold"/> that every store aggregation reproduces. An empty day is a day too: it gets a rollup with no rows,
/// so "no rows" is a rolled fact and never scanned again.
/// </summary>
public sealed class UsageRollupBuilder
{
    private readonly IEmbeddingUsageStore? _ledger;
    private readonly IGenerationUsageStore? _generation;
    private readonly IChatSessionStore? _sessions;
    private readonly TimeProvider _time;

    /// <summary>Creates the builder.</summary>
    public UsageRollupBuilder(
        IEmbeddingUsageStore? ledger,
        IGenerationUsageStore? generation,
        IChatSessionStore? sessions,
        TimeProvider? time = null)
    {
        _ledger = ledger;
        _generation = generation;
        _sessions = sessions;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The start of a UTC day.</summary>
    public static DateTimeOffset StartOf(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    /// <summary>The rows of the day. Throws when a store stopped at its row cap: a truncated day must never be stored as complete.</summary>
    public async ValueTask<UsageRollupDay> BuildDayAsync(string tenantId, DateOnly day, CancellationToken cancellationToken = default)
    {
        var from = StartOf(day);
        var to = from.AddDays(1);
        var rows = new List<UsageRollupRow>();
        long ledgerRows = 0;
        long generationRows = 0;

        if (_ledger is not null)
        {
            var ledger = await _ledger.AggregateAsync(tenantId, from, to, cancellationToken: cancellationToken);
            if (ledger.Truncated) throw new InvalidOperationException($"The ledger of {tenantId} on {day:yyyy-MM-dd} exceeds the aggregation row cap.");
            rows.AddRange(ledger.Rows);
            ledgerRows = ledger.Rows.Sum(row => row.Measures.Calls);
        }

        if (_generation is not null)
        {
            var generation = await _generation.AggregateAsync(tenantId, from, to, cancellationToken: cancellationToken);
            if (generation.Truncated) throw new InvalidOperationException($"The generation rows of {tenantId} on {day:yyyy-MM-dd} exceed the aggregation row cap.");
            rows.AddRange(generation.Rows);
            generationRows = generation.Rows.Sum(row => row.Measures.Calls);
        }

        if (_sessions is not null)
        {
            rows.AddRange(await _sessions.CountCreatedAsync(tenantId, from, to, cancellationToken));
        }

        return new UsageRollupDay(
            tenantId, day, UsageRollupSchema.Current, ledgerRows, generationRows, _time.GetUtcNow(), UsageRollupFold.Ordered(rows));
    }
}
