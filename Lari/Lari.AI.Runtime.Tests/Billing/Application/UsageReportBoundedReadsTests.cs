using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>
/// A report over a long window reads raw rows only for the days the rollups cannot answer: the partial edge day, the grace window and
/// today. Every other day is one read of the rollup store, and the raw reads are the store aggregations (no row travels to the application).
/// </summary>
public sealed class UsageReportBoundedReadsTests
{
    private const string Tenant = "t1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ANinetyDayWindowReadsRawOnlyForTheEdgeDayTheGraceWindowAndToday()
    {
        var today = new DateTimeOffset(2026, 6, 30, 0, 0, 0, TimeSpan.Zero);
        var now = today.AddHours(0.5); // inside the one-hour grace window of yesterday
        var ledger = new CountingLedger(new InMemoryEmbeddingUsageStore());
        var generation = new InMemoryGenerationUsageStore();
        var sessions = new CountingSessions(new InMemoryChatStore());
        var rollups = new InMemoryUsageRollupStore();
        for (var offset = 0; offset < 90; offset++)
        {
            await ledger.Inner.RecordAsync(new EmbeddingUsageRecord(
                Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, 10, UserId: "u", Cost: 0.1m, Currency: "USD",
                Timestamp: today.AddDays(-offset).AddHours(3)), Ct);
        }

        // The job rolled every closed day except yesterday (still inside the grace window) and today.
        var builder = new UsageRollupBuilder(ledger.Inner, generation, sessions.Inner, new FixedClock(now));
        for (var offset = 2; offset < 91; offset++)
        {
            await rollups.ReplaceDayAsync(await builder.BuildDayAsync(Tenant, DateOnly.FromDateTime(today.AddDays(-offset).UtcDateTime), Ct), Ct);
        }

        var service = new UsageAnalyticsService(sessions, ledger, generation, rollups, new UsageAnalyticsOptions { RollupsEnabled = true });
        var since = today.AddDays(-90).AddHours(12); // cuts the oldest day
        var until = now;
        ledger.Reset();

        var report = await service.GetReportAsync(Tenant, since, until, Ct);

        // 91 UTC days are touched: the partial first day, 88 whole rolled days, yesterday and today.
        Assert.Equal(91, report.RolledDays + report.RawDays);
        Assert.Equal(88, report.RolledDays);
        Assert.Equal(3, report.RawDays);
        // Two raw ranges (the edge day; yesterday and today together), each one aggregation of the ledger.
        Assert.Equal(2, ledger.AggregateCalls.Count);
        Assert.Equal(0, ledger.PageCalls);
        var rawSpan = ledger.AggregateCalls.Sum(call => (call.ToExclusive - call.From).TotalHours);
        Assert.True(rawSpan <= 12 + 24 + 1, $"raw span {rawSpan}h");
        Assert.Equal(2, sessions.CountCalls);
        // The rolled days still answer every figure: the 89 calls of the window (the oldest row is before the cut).
        Assert.Equal(89 * 10, report.TotalTokens);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class CountingLedger(InMemoryEmbeddingUsageStore inner) : IEmbeddingUsageStore
    {
        public InMemoryEmbeddingUsageStore Inner { get; } = inner;

        public List<(DateTimeOffset From, DateTimeOffset ToExclusive)> AggregateCalls { get; } = [];

        public int PageCalls { get; private set; }

        public void Reset()
        {
            AggregateCalls.Clear();
            PageCalls = 0;
        }

        public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default) => Inner.RecordAsync(record, cancellationToken);

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
            string tenantId, string? userId = null, string? agentId = null, DateTimeOffset? since = null, DateTimeOffset? until = null,
            int limit = 5000, CancellationToken cancellationToken = default)
            => Inner.ListAsync(tenantId, userId, agentId, since, until, limit, cancellationToken);

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListPageAsync(
            string tenantId, DateTimeOffset? since, DateTimeOffset? until, UsagePageCursor? after, int pageSize, CancellationToken cancellationToken = default)
        {
            PageCalls++;
            return Inner.ListPageAsync(tenantId, since, until, after, pageSize, cancellationToken);
        }

        public ValueTask<UsageAggregateResult> AggregateAsync(
            string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, long maxRows = 5_000_000, CancellationToken cancellationToken = default)
        {
            AggregateCalls.Add((since, untilExclusive));
            return Inner.AggregateAsync(tenantId, since, untilExclusive, maxRows, cancellationToken);
        }
    }

    private sealed class CountingSessions(InMemoryChatStore inner) : IChatSessionStore
    {
        public InMemoryChatStore Inner { get; } = inner;

        public int CountCalls { get; private set; }

        public ValueTask<ChatSession?> GetAsync(Guid sessionId, string tenantId, CancellationToken cancellationToken = default)
            => Inner.GetAsync(sessionId, tenantId, cancellationToken);

        public ValueTask<IReadOnlyList<ChatSession>> ListAsync(
            string tenantId, string? userId = null, DateTimeOffset? since = null, DateTimeOffset? until = null, int limit = 100, int offset = 0,
            CancellationToken cancellationToken = default)
            => Inner.ListAsync(tenantId, userId, since, until, limit, offset, cancellationToken);

        public ValueTask UpsertAsync(ChatSession session, CancellationToken cancellationToken = default) => Inner.UpsertAsync(session, cancellationToken);

        public ValueTask DeleteAsync(Guid sessionId, string tenantId, CancellationToken cancellationToken = default)
            => Inner.DeleteAsync(sessionId, tenantId, cancellationToken);

        public ValueTask<ChatSession?> IncrementUsageAsync(
            Guid sessionId, string tenantId, string provider, string modelId, TokenUsage usageDelta, decimal costDelta, string? currency,
            CancellationToken cancellationToken = default)
            => Inner.IncrementUsageAsync(sessionId, tenantId, provider, modelId, usageDelta, costDelta, currency, cancellationToken);

        public ValueTask<IReadOnlyList<UsageRollupRow>> CountCreatedAsync(
            string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, CancellationToken cancellationToken = default)
        {
            CountCalls++;
            return Inner.CountCreatedAsync(tenantId, since, untilExclusive, cancellationToken);
        }
    }
}
