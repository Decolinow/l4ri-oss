using Lari.AI.ContractTests.Integrations;
using Lari.AI.Core.Integrations.OAuth;
using Lari.AI.Persistence.PostgreSql.Integrations;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="McpOAuthStoreContractTests"/> suite against a real PostgreSQL instance, plus the restart and expiry cases.</summary>
[Collection(PostgresStoreTables.CollectionName)]
public sealed class PostgresMcpOAuthStoreContractTests : McpOAuthStoreContractTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private NpgsqlDataSource? _dataSource;

    protected override async Task<IMcpOAuthStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresMcpOAuthStore(_dataSource);
    }

    [Fact]
    public async Task ConnectionAndPendingAttempt_SurviveANewStoreInstance_AndTableCreationIsRepeatable()
    {
        Assert.SkipWhen(_dataSource is null, "PostgreSQL is not available.");
        var ct = TestContext.Current.CancellationToken;
        var tenant = "tenant-" + Guid.NewGuid().ToString("N");
        var serverId = Guid.NewGuid();
        var first = new PostgresMcpOAuthStore(_dataSource!);
        await first.UpsertConnectionAsync(McpOAuthStoreTestData.Connection(tenant, serverId, Now), ct);
        await first.SaveAttemptAsync(McpOAuthStoreTestData.Attempt(tenant, serverId, "pending", Now.AddMinutes(10)), ct);

        var restarted = new PostgresMcpOAuthStore(_dataSource!);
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
        Assert.SkipWhen(_dataSource is null, "PostgreSQL is not available.");
        var ct = TestContext.Current.CancellationToken;
        var tenant = "tenant-" + Guid.NewGuid().ToString("N");
        var store = new PostgresMcpOAuthStore(_dataSource!);
        var expired = Now.AddMinutes(-1).ToOffset(TimeSpan.FromHours(9));
        var alive = Now.AddMinutes(1).ToOffset(TimeSpan.FromHours(-9));
        await store.SaveAttemptAsync(McpOAuthStoreTestData.Attempt(tenant, Guid.NewGuid(), "expired", expired), ct);
        await store.SaveAttemptAsync(McpOAuthStoreTestData.Attempt(tenant, Guid.NewGuid(), "alive", alive), ct);

        await store.DeleteExpiredAttemptsAsync(Now.ToOffset(TimeSpan.FromHours(3)), ct);

        Assert.Null(await store.TakeAttemptAsync(tenant, "expired", ct));
        Assert.NotNull(await store.TakeAttemptAsync(tenant, "alive", ct));
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is not null)
        {
            await PostgresStoreTables.DropAsync(_dataSource);
            await _dataSource.DisposeAsync();
        }
    }
}
