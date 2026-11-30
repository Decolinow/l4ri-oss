using Lari.AI.ContractTests.Integrations;
using Lari.AI.Core.Integrations.OAuth;
using Lari.AI.Persistence.MongoDB.Integrations;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="McpOAuthStoreContractTests"/> suite against a real MongoDB instance, plus the restart and expiry cases.</summary>
public sealed class MongoMcpOAuthStoreContractTests : McpOAuthStoreContractTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private IMongoDatabase? _database;

    protected override async Task<IMcpOAuthStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_mcp_oauth"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoMcpOAuthStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => store.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            return null;
        }

        return store;
    }

    [Fact]
    public async Task ConnectionAndPendingAttempt_SurviveANewStoreInstance_AndMigrationIsRepeatable()
    {
        Assert.SkipWhen(_database is null, "MongoDB is not available.");
        var ct = TestContext.Current.CancellationToken;
        var tenant = "tenant-" + Guid.NewGuid().ToString("N");
        var serverId = Guid.NewGuid();
        var first = new MongoMcpOAuthStore(_database!);
        await first.UpsertConnectionAsync(McpOAuthStoreTestData.Connection(tenant, serverId, Now), ct);
        await first.SaveAttemptAsync(McpOAuthStoreTestData.Attempt(tenant, serverId, "pending", Now.AddMinutes(10)), ct);

        var restarted = new MongoMcpOAuthStore(_database!);
        await restarted.MigrateAsync(ct);
        await restarted.MigrateAsync(ct);

        var connection = await restarted.GetConnectionAsync(tenant, serverId, tenant, ct);
        Assert.NotNull(connection);
        Assert.Equal(Now.AddHours(1), connection!.AccessTokenExpiresAt);
        var attempt = await restarted.TakeAttemptAsync(tenant, "pending", ct);
        Assert.NotNull(attempt);
        Assert.Equal(Now.AddMinutes(10), attempt!.ExpiresAt);
        Assert.Null(await first.TakeAttemptAsync(tenant, "pending", ct));
    }

    [Fact]
    public async Task DeleteExpiredAttempts_JudgesTheInstant_WhateverTheOffsetOfTheStoredValue()
    {
        Assert.SkipWhen(_database is null, "MongoDB is not available.");
        var ct = TestContext.Current.CancellationToken;
        var tenant = "tenant-" + Guid.NewGuid().ToString("N");
        var store = new MongoMcpOAuthStore(_database!);
        // One minute before and one minute after the cut-off, written through offsets of +9 and -9 hours.
        var expired = Now.AddMinutes(-1).ToOffset(TimeSpan.FromHours(9));
        var alive = Now.AddMinutes(1).ToOffset(TimeSpan.FromHours(-9));
        await store.SaveAttemptAsync(McpOAuthStoreTestData.Attempt(tenant, Guid.NewGuid(), "expired", expired), ct);
        await store.SaveAttemptAsync(McpOAuthStoreTestData.Attempt(tenant, Guid.NewGuid(), "alive", alive), ct);

        await store.DeleteExpiredAttemptsAsync(Now, ct);

        Assert.Null(await store.TakeAttemptAsync(tenant, "expired", ct));
        Assert.NotNull(await store.TakeAttemptAsync(tenant, "alive", ct));
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }
}
