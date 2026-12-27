using Lari.AI.ContractTests;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Persistence.MongoDB.UserMedia;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Runs the shared <see cref="UserMediaRecordStoreContractTests"/> suite against a real MongoDB instance.
/// </summary>
public sealed class MongoUserMediaRecordStoreContractTests : UserMediaRecordStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IUserMediaRecordStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_user_media"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoUserMediaRecordStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                () => store.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            return null;
        }

        return store;
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }
}
