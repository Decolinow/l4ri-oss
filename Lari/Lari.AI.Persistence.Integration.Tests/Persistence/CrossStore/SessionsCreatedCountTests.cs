using Lari.AI.ContractTests;
using Lari.AI.Persistence.MongoDB.Conversations;
using Lari.AI.Persistence.PostgreSql.Conversations;
using MongoDB.Driver;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// <c>IChatSessionStore.CountCreatedAsync</c>: the store's own count of the sessions created in a window equals the fold over the
/// sessions (tenant isolation, the edges of midnight UTC, sessions without a user or a default agent).
/// </summary>
[Collection("MongoDB usage paging")]
public sealed class MongoSessionsCreatedCountTests : IAsyncLifetime
{
    private IMongoDatabase? _database;
    private MongoChatSessionStore? _sessions;

    public async ValueTask InitializeAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(IntegrationInfrastructure.UniqueDatabaseName("lari_it_sessions_created"));
        if (_database is null) return;
        _sessions = new MongoChatSessionStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => _sessions.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            _sessions = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null) await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
    }

    [Fact]
    public async Task CountsEqualTheFold()
    {
        if (_sessions is null) Assert.Skip("MongoDB is not reachable.");
        await UsageAggregationContract.SessionsCreatedEqualsTheFoldAsync(_sessions);
    }
}

[Collection(PostgresUsageAndChatTables.CollectionName)]
public sealed class PostgresSessionsCreatedCountTests : IAsyncLifetime
{
    private NpgsqlDataSource? _dataSource;

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
    }

    [Fact]
    public async Task CountsEqualTheFold()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await UsageAggregationContract.SessionsCreatedEqualsTheFoldAsync(new PostgresChatSessionStore(_dataSource));
    }
}
