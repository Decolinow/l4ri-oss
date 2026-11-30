using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.MongoDB.Identity;
using Lari.AI.Persistence.PostgreSql.Conversations;
using Lari.AI.Persistence.PostgreSql.Identity;
using Lari.AI.Persistence.PostgreSql.Runs;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Compare-and-set and transaction guarantees of the MongoDB and PostgreSQL stores that cannot be seen with one caller: concurrent writers
/// of the global system settings, the tenant membership creation time, a non-UTC chat session window and an all-or-nothing artifact batch.
/// Every test skips when its database is not reachable.
/// </summary>
public sealed class AtomicWriteIntegrationTests
{
    [Fact]
    public async Task Mongo_GlobalSystemSettings_OnlyOneOfTwoConcurrentWritersWins_ForTheFirstSaveAndForAnUpdate()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_global_cas"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        try
        {
            await AssertOnlyOneWinsAsync(new MongoGlobalSystemSettingsStore(database), TestContext.Current.CancellationToken);
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task PostgreSql_GlobalSystemSettings_OnlyOneOfTwoConcurrentWritersWins_ForTheFirstSaveAndForAnUpdate()
    {
        await using var dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        if (dataSource is null)
        {
            Assert.Skip($"PostgreSQL at {IntegrationInfrastructure.PostgresEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;
        await DropAsync(dataSource, "lari_global_system_settings", ct);
        try
        {
            await AssertOnlyOneWinsAsync(new PostgresGlobalSystemSettingsStore(dataSource), ct);
        }
        finally
        {
            await DropAsync(dataSource, "lari_global_system_settings", ct);
        }
    }

    [Fact]
    public async Task PostgreSql_TenantMembership_UpsertKeepsTheStoredCreationTimeAndReturnsTheStoredMembership()
    {
        await using var dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        if (dataSource is null)
        {
            Assert.Skip($"PostgreSQL at {IntegrationInfrastructure.PostgresEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;
        var store = new PostgresTenantMembershipStore(dataSource);
        var tenantId = $"atomic-{Guid.NewGuid():N}";
        var created = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        try
        {
            var first = await store.UpsertAsync(
                new TenantMembership(" USER-1 ", tenantId, ["Admin"], [], true, created, created), ct);
            var later = created.AddDays(30);
            var second = await store.UpsertAsync(
                new TenantMembership("user-1", tenantId, ["Viewer"], [], false, later, later), ct);

            Assert.Equal(created, first.CreatedAt);
            Assert.Equal(created, second.CreatedAt);
            Assert.Equal(later, second.UpdatedAt);
            Assert.Equal(["Viewer"], second.Roles);
            var stored = await store.GetAsync("user-1", tenantId, ct);
            Assert.NotNull(stored);
            Assert.Equal(created, stored.CreatedAt);
            Assert.False(stored.IsActive);
        }
        finally
        {
            await store.DeleteAsync("user-1", tenantId, ct);
        }
    }

    [Fact]
    public async Task PostgreSql_ChatSessions_AcceptAWindowAndACreationTimeWithANonZeroOffset()
    {
        await using var dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        if (dataSource is null)
        {
            Assert.Skip($"PostgreSQL at {IntegrationInfrastructure.PostgresEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;
        var store = new PostgresChatSessionStore(dataSource);
        var tenantId = $"atomic-{Guid.NewGuid():N}";
        // 10:00 in UTC-03:00 is 13:00 UTC; Npgsql refuses a DateTimeOffset with an offset unless it is converted first.
        var local = new DateTimeOffset(2026, 3, 4, 10, 0, 0, TimeSpan.FromHours(-3));
        var session = new ChatSession(Guid.NewGuid(), tenantId, local, "user-1");
        try
        {
            await store.UpsertAsync(session, ct);

            var listed = await store.ListAsync(
                tenantId, since: local.AddMinutes(-1), until: new DateTimeOffset(2026, 3, 4, 14, 0, 0, TimeSpan.FromHours(1)), cancellationToken: ct);
            Assert.Equal([session.Id], listed.Select(value => value.Id));

            var outside = await store.ListAsync(
                tenantId, since: new DateTimeOffset(2026, 3, 4, 14, 0, 0, TimeSpan.FromHours(1)), cancellationToken: ct);
            Assert.Empty(outside);
        }
        finally
        {
            await store.DeleteAsync(session.Id, tenantId, ct);
        }
    }

    [Fact]
    public async Task PostgreSql_RunArtifacts_ABatchWithAFailingRecordStoresNone()
    {
        await using var dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        if (dataSource is null)
        {
            Assert.Skip($"PostgreSQL at {IntegrationInfrastructure.PostgresEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;
        var store = new PostgresRunArtifactStore(dataSource);
        var tenantId = $"atomic-{Guid.NewGuid():N}";
        var runId = AgentRunId.Create();
        var now = DateTimeOffset.UtcNow;
        var good = new RunArtifactRecord(tenantId, runId, "file-1", "a.txt", "out/a.txt", 3, "00", "user-1", null, now);
        // A null name violates the NOT NULL column after the first record was written.
        var bad = good with { FileId = "file-2", Name = null! };
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(async () => await store.AddRangeAsync([good, bad], ct));
            Assert.Empty(await store.ListByRunAsync(tenantId, runId, ct));
        }
        finally
        {
            await using var connection = await dataSource.OpenConnectionAsync(ct);
            await using var cleanup = new NpgsqlCommand("DELETE FROM lari_run_artifacts WHERE tenant_id = $1", connection)
            { Parameters = { new() { Value = tenantId } } };
            await cleanup.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task AssertOnlyOneWinsAsync(Lari.AI.Core.Identity.Ports.IGlobalSystemSettingsStore store, CancellationToken ct)
    {
        var defaults = await store.GetAsync(ct);
        Assert.Equal(0, defaults.Version);

        // First save: both callers read version 0.
        var firstRound = await RaceAsync(store, defaults with { FirstTenantId = "default" }, 0, ct);
        Assert.Equal(1, firstRound);
        var afterFirst = await store.GetAsync(ct);
        Assert.Equal(1, afterFirst.Version);

        // Update: both callers read version 1.
        var secondRound = await RaceAsync(store, afterFirst, 1, ct);
        Assert.Equal(1, secondRound);
        Assert.Equal(2, (await store.GetAsync(ct)).Version);
    }

    private static async Task<int> RaceAsync(
        Lari.AI.Core.Identity.Ports.IGlobalSystemSettingsStore store, GlobalSystemSettings settings, long expectedVersion, CancellationToken ct)
    {
        var gate = new TaskCompletionSource();
        async Task<bool> TryWriteAsync()
        {
            await gate.Task;
            try
            {
                await store.UpsertAsync(settings, expectedVersion, ct);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        var first = Task.Run(TryWriteAsync, ct);
        var second = Task.Run(TryWriteAsync, ct);
        gate.SetResult();
        var results = await Task.WhenAll(first, second);
        return results.Count(won => won);
    }

    private static async Task DropAsync(NpgsqlDataSource dataSource, string table, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand($"DROP TABLE IF EXISTS {table}", connection);
        await command.ExecuteNonQueryAsync(ct);
    }
}
