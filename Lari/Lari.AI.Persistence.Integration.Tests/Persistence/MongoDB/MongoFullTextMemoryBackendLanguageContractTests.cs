using Lari.AI.ContractTests.Memory;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.MongoDB.Memory;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Opens a MongoDB full-text backend whose text index is built with the default language of the setting.</summary>
internal sealed class MongoLanguageBackendHost
{
    private IMongoDatabase? _database;

    public async Task<IMemoryBackend?> CreateAsync(MemoryFullTextOptions options)
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_memory_language"));
        if (_database is null)
        {
            return null;
        }

        var backend = new MongoFullTextMemoryBackend(_database, options);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => backend.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            return null;
        }

        return backend;
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }
}

/// <summary>Runs the Portuguese language contract against a real MongoDB instance.</summary>
public sealed class MongoFullTextPortugueseContractTests : PortugueseMemoryBackendContractTests
{
    private readonly MongoLanguageBackendHost _host = new();

    protected override Task<IMemoryBackend?> CreateBackendAsync(MemoryFullTextOptions options) => _host.CreateAsync(options);

    protected override ValueTask DisposeBackendAsync() => _host.DisposeAsync();
}

/// <summary>Runs the English language contract against a real MongoDB instance.</summary>
public sealed class MongoFullTextEnglishContractTests : EnglishMemoryBackendContractTests
{
    private readonly MongoLanguageBackendHost _host = new();

    protected override Task<IMemoryBackend?> CreateBackendAsync(MemoryFullTextOptions options) => _host.CreateAsync(options);

    protected override ValueTask DisposeBackendAsync() => _host.DisposeAsync();
}
