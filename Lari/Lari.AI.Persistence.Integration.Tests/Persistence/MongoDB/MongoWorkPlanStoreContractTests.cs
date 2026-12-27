using Lari.AI.ContractTests.Plans;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Persistence.MongoDB.Plans;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="WorkPlanStoreContractTests"/> suite against a real MongoDB instance (skipped when none is reachable).</summary>
public sealed class MongoWorkPlanStoreContractTests : WorkPlanStoreContractTests
{
    private IMongoDatabase? _database;
    private MongoWorkPlanStore? _mongoStore;

    protected override async Task<IWorkPlanStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_work_plan_store_contract"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoWorkPlanStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => store.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            return null;
        }

        return _mongoStore = store;
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }

    [Fact]
    public async Task ConcurrentWriters_OneUpdateWinsAndEventSequencesHaveNoGap()
    {
        if (_mongoStore is null) Assert.Skip("MongoDB is not reachable.");
        await WorkPlanStoreRaces.AssertAsync(_mongoStore!, TestContext.Current.CancellationToken);
    }
}

/// <summary>The settings contract against a real MongoDB instance.</summary>
public sealed class MongoPlanSettingsStoreContractTests : PlanSettingsStoreContractTests, IAsyncDisposable
{
    private IMongoDatabase? _database;

    public async ValueTask DisposeAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }

    protected override async Task<IPlanSettingsStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_plan_settings_store_contract"));
        return _database is null ? null : new MongoPlanSettingsStore(_database);
    }
}
