using Lari.AI.ContractTests;
using Lari.AI.Core.Voice.Ports;
using Lari.AI.Persistence.MongoDB.Voice;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="VoiceSettingsStoreContractTests"/> suite against a real MongoDB instance (Docker-backed).</summary>
public sealed class MongoVoiceSettingsStoreContractTests : VoiceSettingsStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IVoiceSettingsStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_voice_settings_contract"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoVoiceSettingsStore(_database);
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
