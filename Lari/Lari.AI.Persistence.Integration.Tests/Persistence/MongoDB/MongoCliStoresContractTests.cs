using Lari.AI.ContractTests.Agents;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Persistence.MongoDB.Agents;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Runs the shared approval contract against a real MongoDB: exactly-once consumption and the single live record per
/// operation depend on conditional updates and the unique partial index, which a mock cannot verify.
/// </summary>
public sealed class MongoCliApprovalStoreContractTests : CliApprovalStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<ICliApprovalStore?> CreateStoreAsync(TimeProvider clock)
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(IntegrationInfrastructure.UniqueDatabaseName("lari_it_cli_approvals"));
        if (_database is null) return null;
        var store = new MongoCliApprovalStore(_database, clock);
        if (await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => store.MigrateAsync(CancellationToken.None))) return store;
        _database = null;
        return null;
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_database is not null) await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
    }
}

/// <summary>Runs the shared session-lease contract against a real MongoDB.</summary>
public sealed class MongoCliSessionStoreContractTests : CliSessionStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<ICliSessionStore?> CreateStoreAsync(TimeProvider clock)
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(IntegrationInfrastructure.UniqueDatabaseName("lari_it_cli_sessions"));
        if (_database is null) return null;
        var store = new MongoCliSessionStore(_database, clock);
        if (await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => store.MigrateAsync(CancellationToken.None))) return store;
        _database = null;
        return null;
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_database is not null) await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
    }
}
