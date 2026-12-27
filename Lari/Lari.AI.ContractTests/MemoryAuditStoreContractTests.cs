using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IMemoryAuditStore"/> adapter must
/// satisfy: newest-first ordering, per-user filtering, and the
/// write/expiry/deletion lifecycle the retention sweep depends on. See
/// <see cref="RunCheckpointStoreContractTests"/> for the subclassing pattern.
/// </summary>
public abstract class MemoryAuditStoreContractTests : IAsyncLifetime
{
    private IMemoryAuditStore? _store;

    protected abstract Task<IMemoryAuditStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task ListAsync_OrdersNewestFirst_AndSupportsUserFilter()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var now = Now();
        var e1 = Entry(tenantId, "user-a", MemoryAuditAction.Write, now.AddMinutes(-2), memoryId: "m-1");
        var e2 = Entry(tenantId, "user-b", MemoryAuditAction.Search, now.AddMinutes(-1));
        var e3 = Entry(tenantId, "user-a", MemoryAuditAction.Delete, now);
        await store.RecordAsync(e1, TestContext.Current.CancellationToken);
        await store.RecordAsync(e2, TestContext.Current.CancellationToken);
        await store.RecordAsync(e3, TestContext.Current.CancellationToken);

        var all = await store.ListAsync(tenantId, userId: null, 10, TestContext.Current.CancellationToken);
        var userA = await store.ListAsync(tenantId, "user-a", 10, TestContext.Current.CancellationToken);

        Assert.Equal([e3.Id, e2.Id, e1.Id], all.Select(entry => entry.Id));
        Assert.Equal([e3.Id, e1.Id], userA.Select(entry => entry.Id));
    }

    [Fact]
    public async Task ListPageAsync_WalksEveryEntryOnce_EvenWhenTimestampsTie()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var tied = Now();
        var entries = Enumerable.Range(0, 5)
            .Select(i => Entry(tenantId, "user-a", MemoryAuditAction.Search, i < 3 ? tied : tied.AddMinutes(-1)))
            .ToList();
        foreach (var entry in entries)
        {
            await store.RecordAsync(entry, TestContext.Current.CancellationToken);
        }

        await store.RecordAsync(Entry(tenantId, "user-b", MemoryAuditAction.Search, tied), TestContext.Current.CancellationToken);
        await store.RecordAsync(Entry(NewTenantId(), "user-a", MemoryAuditAction.Search, tied), TestContext.Current.CancellationToken);

        var seen = new List<Guid>();
        Lari.AI.Core.Billing.Domain.UsagePageCursor? cursor = null;
        for (var guard = 0; guard < 10; guard++)
        {
            var page = await store.ListPageAsync(tenantId, "user-a", cursor, 2, TestContext.Current.CancellationToken);
            if (page.Count == 0) break;
            seen.AddRange(page.Select(entry => entry.Id));
            cursor = new(page[^1].Timestamp, page[^1].Id);
        }

        Assert.Equal(entries.Count, seen.Distinct().Count());
        Assert.Equal(entries.Select(entry => entry.Id).Order(), seen.Order());
        var timestamps = entries.ToDictionary(entry => entry.Id, entry => entry.Timestamp);
        Assert.Equal(seen.Select(id => timestamps[id]).OrderByDescending(value => value), seen.Select(id => timestamps[id]));
    }

    [Fact]
    public async Task ListAsync_RespectsLimit()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var now = Now();
        for (var i = 0; i < 5; i++)
        {
            await store.RecordAsync(
                Entry(tenantId, "user-a", MemoryAuditAction.Search, now.AddMinutes(-i)),
                TestContext.Current.CancellationToken);
        }

        var limited = await store.ListAsync(tenantId, userId: null, 2, TestContext.Current.CancellationToken);

        Assert.Equal(2, limited.Count);
    }

    [Fact]
    public async Task ListExpiredWritesAsync_AndMarkDeletedAsync_WorkTogether()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var now = Now();
        var writeToExpire = Entry(tenantId, "user-a", MemoryAuditAction.Write, now.AddDays(-2), memoryId: "memory-expired");
        var writeToKeep = Entry(tenantId, "user-a", MemoryAuditAction.Write, now, memoryId: "memory-fresh");
        var searchOld = Entry(tenantId, "user-a", MemoryAuditAction.Search, now.AddDays(-3));
        await store.RecordAsync(writeToExpire, TestContext.Current.CancellationToken);
        await store.RecordAsync(writeToKeep, TestContext.Current.CancellationToken);
        await store.RecordAsync(searchOld, TestContext.Current.CancellationToken);

        var threshold = now.AddDays(-1);
        var expiredBeforeDelete = await store.ListExpiredWritesAsync(tenantId, threshold, TestContext.Current.CancellationToken);
        Assert.Equal([writeToExpire.Id], expiredBeforeDelete.Select(entry => entry.Id));

        var deletedAt = now.AddMinutes(5);
        await store.MarkDeletedAsync(tenantId, "memory-expired", deletedAt, TestContext.Current.CancellationToken);

        var expiredAfterDelete = await store.ListExpiredWritesAsync(tenantId, threshold, TestContext.Current.CancellationToken);
        Assert.Empty(expiredAfterDelete);

        var listed = await store.ListAsync(tenantId, "user-a", 10, TestContext.Current.CancellationToken);
        var writeEntry = Assert.Single(listed, entry => entry.Id == writeToExpire.Id);
        Assert.Equal(deletedAt, writeEntry.DeletedAt);
    }

    [Fact]
    public async Task ListExpiredWritesPageAsync_WalksEveryExpiredWriteOnceInKeysetOrder()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var now = Now();
        var expected = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            var entry = Entry(tenantId, "user-a", MemoryAuditAction.Write, now.AddDays(-5).AddMinutes(i / 2), memoryId: $"memory-{i}");
            await store.RecordAsync(entry, TestContext.Current.CancellationToken);
            expected.Add(entry.Id);
        }

        await store.RecordAsync(Entry(tenantId, "user-a", MemoryAuditAction.Write, now, memoryId: "fresh"), TestContext.Current.CancellationToken);
        await store.RecordAsync(Entry(tenantId, "user-a", MemoryAuditAction.Search, now.AddDays(-6)), TestContext.Current.CancellationToken);

        var seen = new List<Guid>();
        DateTimeOffset? afterTimestamp = null;
        Guid? afterId = null;
        while (true)
        {
            var page = await store.ListExpiredWritesPageAsync(tenantId, now.AddDays(-1), 2, afterTimestamp, afterId, TestContext.Current.CancellationToken);
            Assert.True(page.Count <= 2);
            seen.AddRange(page.Select(entry => entry.Id));
            if (page.Count < 2) break;
            afterTimestamp = page[^1].Timestamp;
            afterId = page[^1].Id;
        }

        Assert.Equal(5, seen.Count);
        Assert.Equal(expected.Order(), seen.Order());
    }

    [Fact]
    public async Task MarkDeletedAsync_RedactsTheWriteDetail()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var now = Now();
        var write = Entry(tenantId, "user-a", MemoryAuditAction.Write, now.AddDays(-2), memoryId: "memory-secret") with { Detail = "secret text" };
        await store.RecordAsync(write, TestContext.Current.CancellationToken);

        var deletedAt = now.AddMinutes(5);
        await store.MarkDeletedAsync(tenantId, "memory-secret", deletedAt, TestContext.Current.CancellationToken);

        var listed = await store.ListAsync(tenantId, "user-a", 10, TestContext.Current.CancellationToken);
        var entry = Assert.Single(listed, e => e.Id == write.Id);
        Assert.Equal(deletedAt, entry.DeletedAt);
        Assert.Equal("[deleted]", entry.Detail);
    }

    [Fact]
    public async Task MarkTierWrittenAsync_AddsTheTierOnceToTheWriteOfThatMemory()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var ct = TestContext.Current.CancellationToken;
        await store.RecordAsync(
            new MemoryAuditEntry(Guid.CreateVersion7(), tenantId, "user-1", MemoryAuditAction.Write, "likes tea", Now())
            {
                MemoryId = "memory-late",
                Tiers = [MemoryTierKind.FullText]
            },
            ct);

        await store.MarkTierWrittenAsync(tenantId, "memory-late", MemoryTierKind.Vector, ct);
        await store.MarkTierWrittenAsync(tenantId, "memory-late", MemoryTierKind.Vector, ct);
        await store.MarkTierWrittenAsync(NewTenantId(), "memory-late", MemoryTierKind.Graph, ct);

        var entry = await store.GetWriteEntryAsync(tenantId, "memory-late", ct);
        Assert.Equal([MemoryTierKind.FullText, MemoryTierKind.Vector], entry!.Tiers);
        Assert.Equal("likes tea", entry.Detail);
    }

    [Fact]
    public async Task MarkDeletedAsync_ForUnknownMemoryId_DoesNotThrow()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();

        var exception = await Record.ExceptionAsync(
            () => store.MarkDeletedAsync(tenantId, "no-such-memory", Now(), TestContext.Current.CancellationToken).AsTask());

        Assert.Null(exception);
    }

    [Fact]
    public async Task RecordAsync_RoundTripsTheCategoryAndTheTiersAndLeavesThemAbsentOnOtherEntries()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var now = Now();
        var write = Entry(tenantId, "user-a", MemoryAuditAction.Write, now, memoryId: "memory-tiers") with
        {
            Category = "preference",
            Tiers = [MemoryTierKind.FullText, MemoryTierKind.Graph]
        };
        var plain = Entry(tenantId, "user-a", MemoryAuditAction.Write, now.AddMinutes(-1), memoryId: "memory-plain");
        await store.RecordAsync(write, TestContext.Current.CancellationToken);
        await store.RecordAsync(plain, TestContext.Current.CancellationToken);

        var listed = await store.ListAsync(tenantId, "user-a", 10, TestContext.Current.CancellationToken);

        var persisted = Assert.Single(listed, entry => entry.Id == write.Id);
        Assert.Equal("preference", persisted.Category);
        Assert.Equal([MemoryTierKind.FullText, MemoryTierKind.Graph], persisted.Tiers);
        var other = Assert.Single(listed, entry => entry.Id == plain.Id);
        Assert.Null(other.Category);
        Assert.Null(other.Tiers);
    }

    [Fact]
    public async Task RecordAsync_RoundTripsTheWritingAgentAndLeavesItAbsentOnOldEntries()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var agentId = AgentId.Create();
        var now = Now();
        var withAgent = Entry(tenantId, "user-a", MemoryAuditAction.Write, now.AddMinutes(-1), memoryId: "memory-agent") with { AgentId = agentId };
        var withoutAgent = Entry(tenantId, "user-a", MemoryAuditAction.Write, now, memoryId: "memory-old");
        await store.RecordAsync(withAgent, TestContext.Current.CancellationToken);
        await store.RecordAsync(withoutAgent, TestContext.Current.CancellationToken);

        var listed = await store.ListAsync(tenantId, "user-a", 10, TestContext.Current.CancellationToken);

        Assert.Equal(agentId, Assert.Single(listed, entry => entry.Id == withAgent.Id).AgentId);
        Assert.Null(Assert.Single(listed, entry => entry.Id == withoutAgent.Id).AgentId);
    }

    [Fact]
    public async Task RecordAsync_RoundTripsTheScopeOfAPrivateMemory()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var tenant = NewTenantId();
        var entry = Entry(tenant, "user-1", MemoryAuditAction.Write, DateTimeOffset.UtcNow, "m-private") with { AgentScope = "agent-a" };

        await store.RecordAsync(entry, ct);
        await store.RecordAsync(Entry(tenant, "user-1", MemoryAuditAction.Write, DateTimeOffset.UtcNow, "m-shared"), ct);

        Assert.Equal("agent-a", (await store.GetWriteEntryAsync(tenant, "m-private", ct))!.AgentScope);
        Assert.Null((await store.GetWriteEntryAsync(tenant, "m-shared", ct))!.AgentScope);
    }

    [Fact]
    public async Task GetDeletedMemoryIdsAsync_NamesOnlyTheDeletedMemoriesOfTheTenant()
    {
        var store = RequireStore();
        var tenant = NewTenantId();
        var other = NewTenantId();
        var now = Now();
        var ct = TestContext.Current.CancellationToken;
        await store.RecordAsync(Entry(tenant, "user-a", MemoryAuditAction.Write, now, memoryId: "gone"), ct);
        await store.RecordAsync(Entry(tenant, "user-a", MemoryAuditAction.Write, now, memoryId: "kept"), ct);
        await store.RecordAsync(Entry(other, "user-a", MemoryAuditAction.Write, now, memoryId: "kept"), ct);
        await store.MarkDeletedAsync(tenant, "gone", now.AddMinutes(1), ct);
        await store.MarkDeletedAsync(other, "kept", now.AddMinutes(1), ct);

        var deleted = await store.GetDeletedMemoryIdsAsync(tenant, ["gone", "kept", "never-seen"], ct);

        Assert.Equal(["gone"], deleted);
        Assert.Empty(await store.GetDeletedMemoryIdsAsync(tenant, [], ct));
    }

    [Fact]
    public async Task GetWriteEntryAsync_ReturnsTheWriteEntryOfTheMemoryWithinTheTenantOnly()
    {
        var store = RequireStore();
        var tenantA = NewTenantId();
        var tenantB = NewTenantId();
        var agentId = AgentId.Create();
        var now = Now();
        var write = Entry(tenantA, "user-a", MemoryAuditAction.Write, now, memoryId: "memory-shared-id") with { AgentId = agentId };
        await store.RecordAsync(write, TestContext.Current.CancellationToken);
        await store.RecordAsync(
            Entry(tenantA, "user-a", MemoryAuditAction.Search, now.AddMinutes(1), memoryId: "memory-shared-id"),
            TestContext.Current.CancellationToken);

        var found = await store.GetWriteEntryAsync(tenantA, "memory-shared-id", TestContext.Current.CancellationToken);
        var otherTenant = await store.GetWriteEntryAsync(tenantB, "memory-shared-id", TestContext.Current.CancellationToken);
        var unknown = await store.GetWriteEntryAsync(tenantA, "no-such-memory", TestContext.Current.CancellationToken);

        Assert.NotNull(found);
        Assert.Equal(write.Id, found.Id);
        Assert.Equal(agentId, found.AgentId);
        Assert.Null(otherTenant);
        Assert.Null(unknown);
    }

    [Fact]
    public async Task RedactSearchDetailsAsync_ForAUser_RedactsOnlyThatUsersSearchEntriesOfTheTenant()
    {
        var store = RequireStore();
        var tenantA = NewTenantId();
        var tenantB = NewTenantId();
        var now = Now();
        var mine = Entry(tenantA, "user-a", MemoryAuditAction.Search, now.AddMinutes(-3)) with { Detail = "my query" };
        var theirs = Entry(tenantA, "user-b", MemoryAuditAction.Search, now.AddMinutes(-2)) with { Detail = "their query" };
        var elsewhere = Entry(tenantB, "user-a", MemoryAuditAction.Search, now.AddMinutes(-1)) with { Detail = "other tenant query" };
        var write = Entry(tenantA, "user-a", MemoryAuditAction.Write, now, memoryId: "m-1") with { Detail = "memory excerpt" };
        foreach (var entry in new[] { mine, theirs, elsewhere, write })
        {
            await store.RecordAsync(entry, TestContext.Current.CancellationToken);
        }

        var redactedAt = now.AddMinutes(5);
        var changed = await store.RedactSearchDetailsAsync(tenantA, "user-a", olderThan: null, redactedAt, TestContext.Current.CancellationToken);

        Assert.Equal(1, changed);
        var minePersisted = await FindAsync(store, mine);
        Assert.Equal("[redacted]", minePersisted.Detail);
        Assert.Equal(redactedAt, minePersisted.DeletedAt);
        Assert.Equal("their query", (await FindAsync(store, theirs)).Detail);
        Assert.Equal("other tenant query", (await FindAsync(store, elsewhere)).Detail);
        var writePersisted = await FindAsync(store, write);
        Assert.Equal("memory excerpt", writePersisted.Detail);
        Assert.Null(writePersisted.DeletedAt);
    }

    [Fact]
    public async Task PurgeSearchEntriesAsync_DeletesOnlyOldSearchEntries()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var now = Now();
        var oldSearch = Entry(tenantId, "user-a", MemoryAuditAction.Search, now.AddDays(-3000)) with { Detail = "sha256:0;length:1" };
        var oldWrite = Entry(tenantId, "user-a", MemoryAuditAction.Write, now.AddDays(-3000), memoryId: "m-old") with { Detail = "memory excerpt" };
        var freshSearch = Entry(tenantId, "user-a", MemoryAuditAction.Search, now.AddDays(-1)) with { Detail = "sha256:1;length:2" };
        foreach (var entry in new[] { oldSearch, oldWrite, freshSearch })
        {
            await store.RecordAsync(entry, TestContext.Current.CancellationToken);
        }

        var purged = await store.PurgeSearchEntriesAsync(now.AddDays(-2000), TestContext.Current.CancellationToken);

        Assert.True(purged >= 1);
        var left = await store.ListAsync(tenantId, "user-a", 50, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(left, entry => entry.Id == oldSearch.Id);
        Assert.Contains(left, entry => entry.Id == oldWrite.Id);
        Assert.Contains(left, entry => entry.Id == freshSearch.Id);
    }

    [Fact]
    public async Task RedactSearchDetailsAsync_ForATenantWithACutoff_RedactsOnlyOlderEntriesAndIsIdempotent()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var now = Now();
        var old = Entry(tenantId, "user-a", MemoryAuditAction.Search, now.AddDays(-40)) with { Detail = "old query" };
        var oldOtherUser = Entry(tenantId, "user-b", MemoryAuditAction.Search, now.AddDays(-35)) with { Detail = "old query b" };
        var fresh = Entry(tenantId, "user-a", MemoryAuditAction.Search, now.AddDays(-5)) with { Detail = "fresh query" };
        foreach (var entry in new[] { old, oldOtherUser, fresh })
        {
            await store.RecordAsync(entry, TestContext.Current.CancellationToken);
        }

        var cutoff = now.AddDays(-30);
        var first = await store.RedactSearchDetailsAsync(tenantId, userId: null, cutoff, now, TestContext.Current.CancellationToken);
        var second = await store.RedactSearchDetailsAsync(tenantId, userId: null, cutoff, now.AddMinutes(1), TestContext.Current.CancellationToken);

        Assert.Equal(2, first);
        Assert.Equal(0, second);
        Assert.Equal("[redacted]", (await FindAsync(store, old)).Detail);
        Assert.Equal("[redacted]", (await FindAsync(store, oldOtherUser)).Detail);
        Assert.Equal("fresh query", (await FindAsync(store, fresh)).Detail);
        Assert.Equal(now, (await FindAsync(store, old)).DeletedAt);
    }

    [Fact]
    public async Task RedactSearchDetailsAsync_KeepsStrategyScoresSessionAndTimestamp()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var timestamp = Now().AddHours(-2);
        var entry = Entry(tenantId, "user-a", MemoryAuditAction.Search, timestamp) with
        {
            Detail = "query text",
            ResolvedStrategy = "ReciprocalRankFusion",
            PerBackendScores = new Dictionary<string, double> { ["fulltext"] = 0.5, ["vector"] = 0.75 },
            FusedScore = 0.61,
            FinalScore = 0.9,
            ReturnedCount = 2
        };
        await store.RecordAsync(entry, TestContext.Current.CancellationToken);

        await store.RedactSearchDetailsAsync(tenantId, "user-a", olderThan: null, Now(), TestContext.Current.CancellationToken);

        var persisted = await FindAsync(store, entry);
        Assert.Equal("[redacted]", persisted.Detail);
        Assert.Equal(entry.ResolvedStrategy, persisted.ResolvedStrategy);
        Assert.Equal(entry.FusedScore, persisted.FusedScore);
        Assert.Equal(entry.FinalScore, persisted.FinalScore);
        Assert.Equal(entry.ReturnedCount, persisted.ReturnedCount);
        Assert.Equal(entry.PerBackendScores, persisted.PerBackendScores);
        Assert.Equal(entry.SessionId, persisted.SessionId);
        Assert.Equal(entry.Timestamp.ToUnixTimeMilliseconds(), persisted.Timestamp.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task QueryLiveWritesAsync_PagesByKeyset_ExcludesDeleted_AndFiltersByTagCategoryAndAgent()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var otherTenantId = NewTenantId();
        var now = Now();
        var agent = new AgentId(Guid.NewGuid());
        for (var i = 0; i < 5; i++)
        {
            await store.RecordAsync(
                Entry(tenantId, "user-a", MemoryAuditAction.Write, now.AddMinutes(-i), memoryId: $"m-{i}")
                    .WithMap(i % 2 == 0 ? "preference" : "decision", i < 3 ? ["billing"] : ["ops"], i == 0 ? agent : null),
                TestContext.Current.CancellationToken);
        }

        await store.RecordAsync(Entry(tenantId, "user-b", MemoryAuditAction.Write, now, memoryId: "m-other-user"), TestContext.Current.CancellationToken);
        await store.RecordAsync(Entry(otherTenantId, "user-a", MemoryAuditAction.Write, now, memoryId: "m-other-tenant"), TestContext.Current.CancellationToken);
        await store.RecordAsync(Entry(tenantId, "user-a", MemoryAuditAction.Search, now), TestContext.Current.CancellationToken);
        await store.MarkDeletedAsync(tenantId, "m-4", now, TestContext.Current.CancellationToken);

        var first = await store.QueryLiveWritesAsync(tenantId, new MemoryMapQuery("user-a", Limit: 2), TestContext.Current.CancellationToken);
        Assert.Equal(["m-0", "m-1"], first.Items.Select(entry => entry.MemoryId));
        Assert.True(first.Truncated);
        Assert.NotNull(first.Next);

        var second = await store.QueryLiveWritesAsync(
            tenantId, new MemoryMapQuery("user-a", Limit: 2, After: first.Next), TestContext.Current.CancellationToken);
        Assert.Equal(["m-2", "m-3"], second.Items.Select(entry => entry.MemoryId));
        Assert.False(second.Truncated);

        var billing = await store.QueryLiveWritesAsync(
            tenantId, new MemoryMapQuery("user-a", Tags: ["billing"]), TestContext.Current.CancellationToken);
        Assert.Equal(["m-0", "m-1", "m-2"], billing.Items.Select(entry => entry.MemoryId));

        var decisions = await store.QueryLiveWritesAsync(
            tenantId, new MemoryMapQuery("user-a", Category: "decision"), TestContext.Current.CancellationToken);
        Assert.Equal(["m-1", "m-3"], decisions.Items.Select(entry => entry.MemoryId));

        var byAgent = await store.QueryLiveWritesAsync(
            tenantId, new MemoryMapQuery("user-a", AgentId: agent.Value), TestContext.Current.CancellationToken);
        Assert.Equal(["m-0"], byAgent.Items.Select(entry => entry.MemoryId));

        var ranged = await store.QueryLiveWritesAsync(
            tenantId, new MemoryMapQuery("user-a", From: now.AddMinutes(-2), To: now.AddMinutes(-1)), TestContext.Current.CancellationToken);
        Assert.Equal(["m-1", "m-2"], ranged.Items.Select(entry => entry.MemoryId));
    }

    [Fact]
    public async Task QueryLiveWritesAsync_WhenTheScanCapIsHitInARunOfEqualTimestamps_KeepsTheSmallestMemoryIdsAndPagesInOrder()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var now = Now();
        // One more live write than the scan reads, all with the same timestamp: the order inside the tie decides which row is left out.
        var total = MemoryMapQueryEvaluator.MaximumScan + 1;
        for (var i = 0; i < total; i++)
        {
            await store.RecordAsync(
                Entry(tenantId, "user-a", MemoryAuditAction.Write, now, memoryId: $"m-{i:D5}"),
                TestContext.Current.CancellationToken);
        }

        var first = await store.QueryLiveWritesAsync(tenantId, new MemoryMapQuery("user-a", Limit: 3), TestContext.Current.CancellationToken);
        Assert.Equal(["m-00000", "m-00001", "m-00002"], first.Items.Select(entry => entry.MemoryId));
        Assert.NotNull(first.Next);

        var second = await store.QueryLiveWritesAsync(
            tenantId, new MemoryMapQuery("user-a", Limit: 3, After: first.Next), TestContext.Current.CancellationToken);
        Assert.Equal(["m-00003", "m-00004", "m-00005"], second.Items.Select(entry => entry.MemoryId));
    }

    [Fact]
    public async Task CountLiveWritesAsync_GroupsLiveWritesOfTheTenantOnly()
    {
        var store = RequireStore();
        var tenantId = NewTenantId();
        var now = Now();
        await store.RecordAsync(
            Entry(tenantId, "user-a", MemoryAuditAction.Write, now, memoryId: "c-1").WithMap("preference", ["billing", "ops"], null),
            TestContext.Current.CancellationToken);
        await store.RecordAsync(
            Entry(tenantId, "user-a", MemoryAuditAction.Write, now.AddMinutes(-1), memoryId: "c-2").WithMap("preference", ["billing"], null),
            TestContext.Current.CancellationToken);
        await store.RecordAsync(
            Entry(tenantId, "user-b", MemoryAuditAction.Write, now.AddMinutes(-2), memoryId: "c-3").WithMap("decision", [], null),
            TestContext.Current.CancellationToken);
        await store.RecordAsync(
            Entry(NewTenantId(), "user-a", MemoryAuditAction.Write, now, memoryId: "c-4").WithMap("preference", ["billing"], null),
            TestContext.Current.CancellationToken);

        var byCategory = await store.CountLiveWritesAsync(
            tenantId, new MemoryMapQuery("user-a"), MemoryMapGroupBy.Category, TestContext.Current.CancellationToken);
        Assert.Equal([new MemoryMapGroup("preference", 2)], byCategory.Groups);

        var byTag = await store.CountLiveWritesAsync(
            tenantId, new MemoryMapQuery("user-a"), MemoryMapGroupBy.Tag, TestContext.Current.CancellationToken);
        Assert.Equal([new MemoryMapGroup("billing", 2), new MemoryMapGroup("ops", 1)], byTag.Groups);

        var byUser = await store.CountLiveWritesAsync(
            tenantId, new MemoryMapQuery(null), MemoryMapGroupBy.User, TestContext.Current.CancellationToken);
        Assert.Equal([new MemoryMapGroup("user-a", 2), new MemoryMapGroup("user-b", 1)], byUser.Groups);
        Assert.False(byUser.Truncated);
    }

    private static async Task<MemoryAuditEntry> FindAsync(IMemoryAuditStore store, MemoryAuditEntry entry)
        => Assert.Single(
            await store.ListAsync(entry.TenantId, entry.UserId, 100, TestContext.Current.CancellationToken),
            candidate => candidate.Id == entry.Id);

    private static string NewTenantId() => $"tenant-contract-{Guid.NewGuid():N}";

    // A relational store keeps timestamps to the microsecond; the contract does not ask for the 100 ns ticks of DateTimeOffset.UtcNow.
    private static DateTimeOffset Now() => new(DateTimeOffset.UtcNow.UtcTicks / 10 * 10, TimeSpan.Zero);

    private static MemoryAuditEntry Entry(
        string tenantId,
        string userId,
        MemoryAuditAction action,
        DateTimeOffset timestamp,
        string? memoryId = null)
        => new(Guid.CreateVersion7(), tenantId, userId, action, Detail: action.ToString(), timestamp)
        {
            MemoryId = memoryId,
            SessionId = "session-contract",
            RunId = AgentRunId.Create().Value.ToString()
        };

    private IMemoryAuditStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}

internal static class MemoryAuditEntryMapExtensions
{
    public static MemoryAuditEntry WithMap(this MemoryAuditEntry entry, string category, string[] tags, AgentId? agent)
        => entry with { Category = category, Tags = tags, AgentId = agent };
}
