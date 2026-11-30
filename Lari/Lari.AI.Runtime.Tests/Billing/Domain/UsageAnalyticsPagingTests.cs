using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Domain;

/// <summary>Keyset paging of the stores and the bounded, aggregated reads of the usage report.</summary>
public class UsageAnalyticsPagingTests
{
    private const string Tenant = "tenant-1";
    private static readonly DateTimeOffset Since = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Until = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);

    private static EmbeddingUsageRecord Row(DateTimeOffset at, int tokens = 3, decimal cost = 0.5m,
        EmbeddingUsagePurpose purpose = EmbeddingUsagePurpose.RagIngest, string tenant = Tenant)
        => new(Guid.CreateVersion7(), tenant, purpose, tokens, Timestamp: at, Cost: cost);

    [Fact]
    public async Task LedgerBeyondTheOldCapMatchesANaiveSum()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var rows = Enumerable.Range(0, 12_000)
            .Select(i => Row(Since.AddHours(i % 500).AddSeconds(i), tokens: 1 + i % 7, cost: 0.01m * (1 + i % 3),
                purpose: i % 2 == 0 ? EmbeddingUsagePurpose.RagIngest : EmbeddingUsagePurpose.RagSearch))
            .ToArray();
        foreach (var row in rows) await store.RecordAsync(row, TestContext.Current.CancellationToken);
        var service = new UsageAnalyticsService(new InMemoryChatStore(), store);

        var report = await service.GetReportAsync(Tenant, Since, Until, TestContext.Current.CancellationToken);

        Assert.Equal(rows.Sum(r => (long)r.Tokens), report.TotalTokens);
        Assert.Equal(rows.Sum(r => r.Cost!.Value), report.TotalCost);
        Assert.Equal(rows.Sum(r => (long)r.Tokens), report.DailyBuckets.Sum(b => b.TotalTokens));
        Assert.Equal(rows.Sum(r => r.Cost!.Value), report.DailyBuckets.Sum(b => b.TotalCost));
        foreach (var purpose in new[] { EmbeddingUsagePurpose.RagIngest, EmbeddingUsagePurpose.RagSearch })
        {
            var expected = rows.Where(r => r.Purpose == purpose).Sum(r => (long)r.Tokens);
            Assert.Equal(expected, report.EmbeddingByPurpose.Single(p => p.Purpose == purpose.ToString()).Tokens);
        }

        Assert.False(report.LedgerTruncated);
    }

    [Fact]
    public async Task RowsSharingOneTimestampAreCountedExactlyOnce()
    {
        var at = Since.AddDays(3);
        var sessions = new InMemoryChatStore();
        for (var i = 0; i < 3_000; i++)
        {
            await sessions.UpsertAsync(new ChatSession(Guid.CreateVersion7(), Tenant, at, "u")
            {
                DefaultAgentId = AgentId.Create(), TotalUsage = new TokenUsage(2, 0), TotalCost = 0.1m
            }, TestContext.Current.CancellationToken);
        }

        var ledger = new InMemoryEmbeddingUsageStore();
        for (var i = 0; i < 3_000; i++) await ledger.RecordAsync(Row(at, tokens: 5), TestContext.Current.CancellationToken);
        var service = new UsageAnalyticsService(sessions, ledger);

        var report = await service.GetReportAsync(Tenant, Since, Until, TestContext.Current.CancellationToken);

        Assert.Equal(3_000, report.SessionCount);
        // Sessions are only counted; the usage is the ledger's.
        Assert.Equal(3_000 * 5, report.TotalTokens);
        Assert.Equal(3_000 * 0.5m, report.TotalCost);
    }

    [Fact]
    public async Task TheServiceReadsPagesOnlyAndNeverMoreThanOnePageSize()
    {
        var inner = new InMemoryEmbeddingUsageStore();
        for (var i = 0; i < 4_321; i++) await inner.RecordAsync(Row(Since.AddSeconds(i)), TestContext.Current.CancellationToken);
        var store = new SpyLedger(inner);
        var service = new UsageAnalyticsService(new InMemoryChatStore(), store);

        var report = await service.GetReportAsync(Tenant, Since, Until, TestContext.Current.CancellationToken);

        Assert.Equal(4_321 * 3, report.TotalTokens);
        Assert.Equal(0, store.ListAsyncCalls);
        Assert.Equal(5, store.PageCalls);
        Assert.True(store.MaxRowsReturned <= 1_000);
    }

    [Fact]
    public async Task AHostStoreWithOnlyListAsyncStillWorksThroughTheDefaultFallback()
    {
        var rows = Enumerable.Range(0, 2_300).Select(i => Row(Since.AddSeconds(i % 10), tokens: 2)).ToArray();
        var service = new UsageAnalyticsService(new InMemoryChatStore(), new ListOnlyLedger(rows));

        var report = await service.GetReportAsync(Tenant, Since, Until, TestContext.Current.CancellationToken);

        Assert.Equal(4_600, report.TotalTokens);
    }

    [Fact]
    public async Task LedgerTruncationIsReportedOnlyWhenTheBoundIsReached()
    {
        var store = new InMemoryEmbeddingUsageStore();
        for (var i = 0; i < 3_000; i++) await store.RecordAsync(Row(Since.AddSeconds(i), tokens: 1), TestContext.Current.CancellationToken);

        var capped = await new UsageAnalyticsService(new InMemoryChatStore(), store, options: new UsageAnalyticsOptions { MaxLedgerRows = 2_500 })
            .GetReportAsync(Tenant, Since, Until, TestContext.Current.CancellationToken);
        var roomy = await new UsageAnalyticsService(new InMemoryChatStore(), store, options: new UsageAnalyticsOptions { MaxLedgerRows = 3_500 })
            .GetReportAsync(Tenant, Since, Until, TestContext.Current.CancellationToken);

        Assert.True(capped.LedgerTruncated);
        Assert.Equal(2_500, capped.TotalTokens);
        Assert.False(roomy.LedgerTruncated);
        Assert.Equal(3_000, roomy.TotalTokens);
    }

    [Fact]
    public async Task LedgerCursorOrdersByTimestampThenIdAndIsolatesTenants()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var at = Since.AddDays(1);
        var tied = Enumerable.Range(0, 25).Select(_ => Row(at)).ToArray();
        foreach (var row in tied) await store.RecordAsync(row, TestContext.Current.CancellationToken);
        await store.RecordAsync(Row(at.AddDays(1)), TestContext.Current.CancellationToken);
        await store.RecordAsync(Row(at, tenant: "other"), TestContext.Current.CancellationToken);

        var seen = new List<EmbeddingUsageRecord>();
        UsagePageCursor? cursor = null;
        for (;;)
        {
            var page = await store.ListPageAsync(Tenant, Since, Until, cursor, 10, TestContext.Current.CancellationToken);
            seen.AddRange(page);
            if (page.Count < 10) break;
            cursor = new UsagePageCursor(page[^1].Timestamp, page[^1].Id);
        }

        Assert.Equal(26, seen.Count);
        Assert.Equal(seen.Select(r => r.Id).Distinct().Count(), seen.Count);
        Assert.Equal(tied.Select(r => r.Id).Order(), seen.Take(25).Select(r => r.Id));
        Assert.All(seen, r => Assert.Equal(Tenant, r.TenantId));
    }

    [Fact]
    public async Task SessionCursorOrdersNewestFirstWithIdTieBreak()
    {
        var store = new InMemoryChatStore();
        var at = Since.AddDays(1);
        var ids = new List<Guid>();
        for (var i = 0; i < 25; i++)
        {
            var session = new ChatSession(Guid.CreateVersion7(), Tenant, at, "u");
            ids.Add(session.Id);
            await store.UpsertAsync(session, TestContext.Current.CancellationToken);
        }

        var newest = new ChatSession(Guid.CreateVersion7(), Tenant, at.AddDays(1), "u");
        await store.UpsertAsync(newest, TestContext.Current.CancellationToken);

        var seen = new List<ChatSession>();
        UsagePageCursor? cursor = null;
        for (;;)
        {
            var page = await store.ListPageAsync(Tenant, Since, Until, cursor, 10, TestContext.Current.CancellationToken);
            seen.AddRange(page);
            if (page.Count < 10) break;
            cursor = new UsagePageCursor(page[^1].CreatedAt, page[^1].Id);
        }

        Assert.Equal(26, seen.Count);
        Assert.Equal(newest.Id, seen[0].Id);
        Assert.Equal(ids.OrderDescending(), seen.Skip(1).Select(s => s.Id));
    }

    private sealed class SpyLedger(InMemoryEmbeddingUsageStore inner) : IEmbeddingUsageStore
    {
        public int ListAsyncCalls { get; private set; }
        public int PageCalls { get; private set; }
        public int MaxRowsReturned { get; private set; }

        public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default)
            => inner.RecordAsync(record, cancellationToken);

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(string tenantId, string? userId = null, string? agentId = null,
            DateTimeOffset? since = null, DateTimeOffset? until = null, int limit = 5000, CancellationToken cancellationToken = default)
        {
            ListAsyncCalls++;
            return inner.ListAsync(tenantId, userId, agentId, since, until, limit, cancellationToken);
        }

        public async ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListPageAsync(string tenantId, DateTimeOffset? since,
            DateTimeOffset? until, UsagePageCursor? after, int pageSize, CancellationToken cancellationToken = default)
        {
            PageCalls++;
            var page = await inner.ListPageAsync(tenantId, since, until, after, pageSize, cancellationToken);
            MaxRowsReturned = Math.Max(MaxRowsReturned, page.Count);
            return page;
        }
    }

    private sealed class ListOnlyLedger(IReadOnlyList<EmbeddingUsageRecord> rows) : IEmbeddingUsageStore
    {
        public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(string tenantId, string? userId = null, string? agentId = null,
            DateTimeOffset? since = null, DateTimeOffset? until = null, int limit = 5000, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<EmbeddingUsageRecord>>(
                rows.Where(r => r.TenantId == tenantId && (since is null || r.Timestamp >= since) && (until is null || r.Timestamp <= until))
                    .OrderBy(r => r.Timestamp).Take(limit).ToArray());
    }
}
