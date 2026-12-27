using Lari.AI.ContractTests;
using Lari.AI.Core.Voice.Ports;
using Lari.AI.Persistence.MongoDB.Voice;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="VoiceActivityStoreContractTests"/> suite against a real MongoDB instance (Docker-backed).</summary>
public sealed class MongoVoiceActivityStoreContractTests : VoiceActivityStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IVoiceActivityStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_voice_activity_contract"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoVoiceActivityStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => store.MigrateAsync(CancellationToken.None)))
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
