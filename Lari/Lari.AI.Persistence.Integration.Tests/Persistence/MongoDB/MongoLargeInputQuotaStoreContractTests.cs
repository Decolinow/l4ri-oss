using Lari.AI.ContractTests.Conversations;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Persistence.MongoDB.Conversations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="LargeInputQuotaStoreContractTests"/> suite against a real MongoDB instance (skipped when none is reachable).</summary>
public sealed class MongoLargeInputQuotaStoreContractTests : LargeInputQuotaStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<ILargeInputQuotaStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_chat_input_quota_contract"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoLargeInputQuotaStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => store.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            return null;
        }

        return store;
    }

    // Another replica: a second store object over the same database (no state is shared in the process).
    protected override Task<ILargeInputQuotaStore?> CreateSecondInstanceAsync(ILargeInputQuotaStore first)
        => Task.FromResult<ILargeInputQuotaStore?>(new MongoLargeInputQuotaStore(_database!));

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }
}
