using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.MongoDB.Billing;
using Lari.AI.Persistence.MongoDB.Conversations;
using Lari.AI.Persistence.MongoDB.Rag;
using Lari.AI.Persistence.MongoDB.Runs;
using Lari.AI.Persistence.MongoDB.Serialization;
using Lari.AI.Persistence.MongoDB.Integrations;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Every MongoDB store that judges a date (a window, a bound, a keyset cursor, a lease) must judge one instant the same whatever offset the
/// caller or the writer used. The serializer stores every DateTimeOffset as UTC; these tests write and query the same instants through
/// several offsets against a real server, and read documents an earlier version stored with a non-UTC offset.
/// </summary>
public sealed class MongoUtcTimestampTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset X = new(2026, 3, 1, 12, 0, 0, 250, TimeSpan.Zero);
    private static readonly TimeSpan[] Offsets = [TimeSpan.Zero, TimeSpan.FromHours(9), TimeSpan.FromHours(-8), TimeSpan.FromMinutes(330)];

    private static DateTimeOffset In(DateTimeOffset instant, int offsetIndex) => instant.ToOffset(Offsets[offsetIndex % Offsets.Length]);

    private static async Task<IMongoDatabase> CreateDatabaseAsync(string prefix)
    {
        LariMongoSerialization.Configure();
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(IntegrationInfrastructure.UniqueDatabaseName(prefix));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        return database;
    }

    private static BsonDocument Legacy(DateTimeOffset instant, TimeSpan offset) => new()
    {
        { "DateTime", new BsonDateTime(instant.UtcDateTime) },
        { "Ticks", instant.ToOffset(offset).Ticks },
        { "Offset", (int)offset.TotalMinutes }
    };

    private static async Task<List<EmbeddingUsageRecord>> ReadAllAsync(
        MongoEmbeddingUsageStore store, string tenant, DateTimeOffset? since, DateTimeOffset? until, int pageSize)
    {
        var all = new List<EmbeddingUsageRecord>();
        UsagePageCursor? cursor = null;
        for (var guard = 0; guard < 1_000; guard++)
        {
            var page = await store.ListPageAsync(tenant, since, until, cursor, pageSize, Ct);
            all.AddRange(page);
            if (page.Count < pageSize) return all;
            cursor = new UsagePageCursor(page[^1].Timestamp, page[^1].Id);
        }

        Assert.Fail("The cursor never reached the end of the data.");
        return all;
    }

    private static EmbeddingUsageRecord UsageRow(string tenant, DateTimeOffset at)
        => new(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.RagIngest, 4, Timestamp: at, Cost: 0.25m);

    [Fact]
    public async Task EmbeddingUsage_RowsOfOneInstantWrittenWithDifferentOffsets_PageExactlyOnce_WhateverThePageSize()
    {
        var database = await CreateDatabaseAsync("lari_it_utc_embedding");
        try
        {
            var store = new MongoEmbeddingUsageStore(database);
            await store.MigrateAsync(Ct);
            var tenant = $"t-{Guid.NewGuid():N}";
            var rows = new List<EmbeddingUsageRecord> { UsageRow(tenant, In(X.AddSeconds(-5), 1)) };
            for (var i = 0; i < 12; i++) rows.Add(UsageRow(tenant, In(X, i)));
            rows.Add(UsageRow(tenant, In(X.AddSeconds(5), 2)));
            foreach (var row in rows) await store.RecordAsync(row, Ct);

            foreach (var pageSize in new[] { 1, 3, 5, 100 })
            {
                var read = await ReadAllAsync(store, tenant, null, null, pageSize);
                Assert.Equal(rows.Count, read.Count);
                Assert.Equal(rows.Count, read.Select(r => r.Id).Distinct().Count());
                Assert.Equal(read.Select(r => r.Timestamp.UtcTicks).Order(), read.Select(r => r.Timestamp.UtcTicks));
            }

            // A window whose bounds are exactly the instant, written in two other offsets, holds exactly the twelve rows of that instant.
            var window = await ReadAllAsync(store, tenant, X.ToOffset(TimeSpan.FromHours(9)), X.ToOffset(TimeSpan.FromHours(-8)), 4);
            Assert.Equal(12, window.Count);
            Assert.All(window, r => Assert.Equal(X, r.Timestamp));
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, Ct);
        }
    }

    [Fact]
    public async Task ChatSessions_SessionsOfOneInstantWrittenWithDifferentOffsets_PageExactlyOnce_AndWindowBoundsAreInclusive()
    {
        var database = await CreateDatabaseAsync("lari_it_utc_sessions");
        try
        {
            var store = new MongoChatSessionStore(database);
            await store.MigrateAsync(Ct);
            var tenant = $"t-{Guid.NewGuid():N}";
            var sessions = new List<ChatSession> { new(Guid.NewGuid(), tenant, In(X.AddSeconds(-5), 2)) };
            for (var i = 0; i < 12; i++) sessions.Add(new ChatSession(Guid.NewGuid(), tenant, In(X, i)));
            sessions.Add(new ChatSession(Guid.NewGuid(), tenant, In(X.AddSeconds(5), 1)));
            foreach (var session in sessions) await store.UpsertAsync(session, Ct);

            foreach (var pageSize in new[] { 1, 4, 100 })
            {
                var seen = new List<ChatSession>();
                UsagePageCursor? cursor = null;
                for (var guard = 0; guard < 1_000; guard++)
                {
                    var page = await store.ListPageAsync(tenant, null, null, cursor, pageSize, Ct);
                    seen.AddRange(page);
                    if (page.Count < pageSize) break;
                    cursor = new UsagePageCursor(page[^1].CreatedAt, page[^1].Id);
                }

                Assert.Equal(sessions.Count, seen.Count);
                Assert.Equal(sessions.Count, seen.Select(s => s.Id).Distinct().Count());
                Assert.Equal(seen.Select(s => s.CreatedAt.UtcTicks).OrderDescending(), seen.Select(s => s.CreatedAt.UtcTicks));
            }

            var window = await store.ListPageAsync(tenant, In(X, 1), In(X, 2), null, 100, Ct);
            Assert.Equal(12, window.Count);
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, Ct);
        }
    }

    [Fact]
    public async Task GenerationUsage_AWindowWithTheExactInstantAsBothBounds_HoldsTheRowsOfThatInstant()
    {
        var database = await CreateDatabaseAsync("lari_it_utc_generation");
        try
        {
            var store = new MongoGenerationUsageStore(database);
            await store.MigrateAsync(Ct);
            var tenant = $"t-{Guid.NewGuid():N}";
            GenerationUsageRecord Row(DateTimeOffset at)
                => new(Guid.NewGuid(), tenant, new GenerationUsageLineItem("image", "p", 1, 1m, 1m), Timestamp: at);
            var rows = new[] { Row(In(X.AddSeconds(-1), 1)), Row(In(X, 1)), Row(In(X, 2)), Row(In(X, 3)), Row(In(X.AddSeconds(1), 2)) };
            foreach (var row in rows) await store.RecordAsync(row, Ct);

            var atX = await store.ListAsync(tenant, since: In(X, 2), until: In(X, 1), cancellationToken: Ct);
            var from = await store.ListAsync(tenant, since: In(X, 1), cancellationToken: Ct);
            var upTo = await store.ListAsync(tenant, until: In(X, 2), cancellationToken: Ct);

            Assert.Equal(3, atX.Count);
            Assert.Equal(4, from.Count);
            Assert.Equal(4, upTo.Count);
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, Ct);
        }
    }

    [Fact]
    public async Task Runs_AHeartbeatOrCreationAtExactlyTheCutoff_IsNotStale_WhateverTheOffsets()
    {
        var database = await CreateDatabaseAsync("lari_it_utc_runs");
        try
        {
            var store = new MongoRunStore(database);
            await store.MigrateAsync(Ct);
            AgentRun NewRun(DateTimeOffset createdAt) => new(
                AgentRunId.Create(), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()), AgentRunState.Running, "in", "tenant-utc", createdAt);

            var neverBeat = NewRun(In(X, 1));
            var beatAtCutoff = NewRun(In(X.AddHours(-3), 1));
            await store.CreateAsync(neverBeat, Ct);
            await store.CreateAsync(beatAtCutoff, Ct);
            await store.RecordHeartbeatAsync(beatAtCutoff.Id, In(X, 2), Ct);

            var atCutoff = await store.ListStaleByStateAsync(AgentRunState.Running, In(X, 3), null, 100, Ct);
            var justAfter = await store.ListStaleByStateAsync(AgentRunState.Running, In(X.AddMilliseconds(1), 3), null, 100, Ct);

            Assert.Empty(atCutoff);
            Assert.Equal(
                new[] { neverBeat.Id.Value, beatAtCutoff.Id.Value }.Order(),
                justAfter.Select(r => r.Id.Value).Order());
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, Ct);
        }
    }

    [Fact]
    public async Task MemoryAudit_AnEntryAtExactlyTheCutoff_IsNotExpired_WhateverTheOffsets()
    {
        var database = await CreateDatabaseAsync("lari_it_utc_memory_audit");
        try
        {
            var store = new MongoMemoryAuditStore(database);
            await store.MigrateAsync(Ct);
            var tenant = $"t-{Guid.NewGuid():N}";
            var entry = new MemoryAuditEntry(Guid.CreateVersion7(), tenant, "user", MemoryAuditAction.Write, Detail: "w", In(X, 1))
            {
                MemoryId = "m-1"
            };
            await store.RecordAsync(entry, Ct);

            Assert.Empty(await store.ListExpiredWritesAsync(tenant, In(X, 2), Ct));
            Assert.Single(await store.ListExpiredWritesAsync(tenant, In(X.AddMilliseconds(1), 2), Ct));
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, Ct);
        }
    }

    [Fact]
    public async Task RagClaims_ADocumentDueExactlyNow_IsClaimable_AndALeaseExpiringExactlyNowIsTakenOver()
    {
        var database = await CreateDatabaseAsync("lari_it_utc_rag_claim");
        try
        {
            var store = new MongoRagCatalogStore(database);
            await store.MigrateAsync(Ct);
            var tenant = $"t-{Guid.NewGuid():N}";
            var document = new RagDocumentRecord(
                Guid.NewGuid(), tenant, Guid.NewGuid(), "Title", "Description", ["tag"], 3, "file.txt", "text/plain", "content",
                RagDocumentStatus.Processing, [], null, X.AddHours(-1), X.AddHours(-1))
            {
                NextAttemptAt = In(X, 1)
            };
            await store.UpsertDocumentAsync(document, Ct);

            var first = await store.TryClaimDocumentAsync(document.Id, tenant, "worker-1", In(X, 2), TimeSpan.FromMinutes(2), Ct);
            var tooEarly = await store.TryClaimDocumentAsync(document.Id, tenant, "worker-2", In(X.AddMinutes(2).AddMilliseconds(-1), 1), TimeSpan.FromMinutes(2), Ct);
            var takeover = await store.TryClaimDocumentAsync(document.Id, tenant, "worker-3", In(X.AddMinutes(2), 3), TimeSpan.FromMinutes(2), Ct);

            Assert.NotNull(first);
            Assert.Null(tooEarly);
            Assert.NotNull(takeover);
            Assert.Equal("worker-3", takeover.ClaimedBy);
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, Ct);
        }
    }

    [Fact]
    public async Task NonUtcDocumentsStoredByAnEarlierVersion_ReadAsTheirInstant_SortByIt_AndBecomeExactAfterNormalization()
    {
        var database = await CreateDatabaseAsync("lari_it_utc_legacy");
        try
        {
            var store = new MongoEmbeddingUsageStore(database);
            await store.MigrateAsync(Ct);
            var tenant = $"t-{Guid.NewGuid():N}";
            // Distinct instants, each stored the way the driver wrote a non-UTC value before the serializer: Ticks of the local reading.
            var instants = Enumerable.Range(0, 6).Select(i => X.AddSeconds(i * 10)).ToArray();
            var rows = instants.Select(at => UsageRow(tenant, at)).ToArray();
            foreach (var row in rows) await store.RecordAsync(row, Ct);
            var raw = database.GetCollection<BsonDocument>("lari_embedding_usage");
            for (var i = 0; i < rows.Length; i++)
            {
                if (i % 3 == 0) continue; // leave some in UTC
                var offset = i % 3 == 1 ? TimeSpan.FromHours(9) : TimeSpan.FromHours(-8);
                await raw.UpdateOneAsync(
                    new BsonDocument("_id", new BsonBinaryData(rows[i].Id, GuidRepresentation.Standard)),
                    new BsonDocument("$set", new BsonDocument("Timestamp", Legacy(instants[i], offset))),
                    cancellationToken: Ct);
            }

            // Reads: the instant is right, the order follows the instant, and a window between two distinct instants is right. (A keyset cursor
            // taken from such a row is not exact until the document is normalized: its Ticks are those of another offset.)
            foreach (var pageSize in new[] { 100 })
            {
                var read = await ReadAllAsync(store, tenant, null, null, pageSize);
                Assert.Equal(rows.Select(r => r.Id), read.Select(r => r.Id));
                Assert.Equal(instants.Select(i => i.UtcTicks), read.Select(r => r.Timestamp.UtcTicks));
            }

            var window = await ReadAllAsync(store, tenant, instants[1].AddSeconds(-1), instants[4].AddSeconds(1), 100);
            Assert.Equal(rows[1..5].Select(r => r.Id), window.Select(r => r.Id));

            // Equal instants in a legacy and a UTC reading: after normalization every row pages exactly once, page size one included.
            var tied = Enumerable.Range(0, 6).Select(_ => UsageRow(tenant, X.AddMinutes(5))).ToArray();
            foreach (var row in tied) await store.RecordAsync(row, Ct);
            for (var i = 0; i < tied.Length; i++)
            {
                if (i % 3 == 0) continue;
                var offset = i % 3 == 1 ? TimeSpan.FromHours(9) : TimeSpan.FromHours(-8);
                await raw.UpdateOneAsync(
                    new BsonDocument("_id", new BsonBinaryData(tied[i].Id, GuidRepresentation.Standard)),
                    new BsonDocument("$set", new BsonDocument("Timestamp", Legacy(X.AddMinutes(5), offset))),
                    cancellationToken: Ct);
            }

            var normalized = await LariMongoDateNormalization.NormalizeAsync(database, "lari_embedding_usage", ["Timestamp"], Ct);
            var again = await LariMongoDateNormalization.NormalizeAsync(database, "lari_embedding_usage", ["Timestamp"], Ct);

            Assert.Equal(8, normalized); // 4 of the 6 distinct-instant rows and 4 of the 6 tied rows were non-UTC; 2 + 2 stayed UTC
            Assert.Equal(0, again);
            Assert.Empty(await raw.Find(new BsonDocument("Timestamp.Offset", new BsonDocument("$ne", 0))).ToListAsync(Ct));
            foreach (var pageSize in new[] { 1, 2, 7 })
            {
                var read = await ReadAllAsync(store, tenant, null, null, pageSize);
                Assert.Equal(rows.Length + tied.Length, read.Count);
                Assert.Equal(read.Count, read.Select(r => r.Id).Distinct().Count());
            }

            var atTie = await ReadAllAsync(store, tenant, X.AddMinutes(5), X.AddMinutes(5), 2);
            Assert.Equal(tied.Select(r => r.Id).Order(), atTie.Select(r => r.Id).Order());
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, Ct);
        }
    }
}
