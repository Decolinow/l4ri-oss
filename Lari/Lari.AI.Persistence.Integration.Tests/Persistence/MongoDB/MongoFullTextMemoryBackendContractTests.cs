using Lari.AI.ContractTests.Memory;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.MongoDB.Memory;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="MemoryBackendContractTests"/> suite against a real MongoDB instance.</summary>
public sealed class MongoFullTextMemoryBackendContractTests : MemoryBackendContractTests
{
    private IMongoDatabase? _database;

    protected override bool SupportsContentLookup => true;

    protected override bool RefusesDuplicateContent => true;

    protected override async Task<IMemoryBackend?> CreateBackendAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_memory_contract"));
        if (_database is null)
        {
            return null;
        }

        var backend = new MongoFullTextMemoryBackend(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => backend.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            return null;
        }

        return backend;
    }

    protected override async ValueTask DisposeBackendAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }
}
