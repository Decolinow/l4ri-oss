using Lari.AI.ContractTests.Billing;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Persistence.MongoDB.Billing;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="BudgetReservationStoreContractTests"/> suite against a real MongoDB instance (skipped when none is reachable).</summary>
public sealed class MongoBudgetReservationStoreContractTests : BudgetReservationStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IBudgetReservationStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_budget_hold_store_contract"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoBudgetReservationStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => store.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            return null;
        }

        return store;
    }

    // Another replica: a second store object over the same database (no state is shared in the process).
    protected override Task<IBudgetReservationStore?> CreateSecondInstanceAsync(IBudgetReservationStore first)
        => Task.FromResult<IBudgetReservationStore?>(new MongoBudgetReservationStore(_database!));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BudgetHold Hold(string tenant, decimal amount)
        => new(Guid.NewGuid(), tenant, "user-1", null, BudgetHoldUnit.Tokens, "", amount, DateTimeOffset.UtcNow.AddMinutes(10));

    private IMongoDatabase Database()
    {
        if (_database is null)
        {
            Assert.Skip("MongoDB is not reachable.");
        }

        return _database!;
    }

    private static async Task<BsonDocument> DocumentAsync(IMongoDatabase database, string tenant)
        => await database.GetCollection<BsonDocument>("budget_holds")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", tenant))
            .SingleAsync(Ct);

    [Fact]
    public async Task HeavyContentionOnOneTenant_AdmitsExactlyTheHeadroomWithoutErrors()
    {
        var database = Database();
        var stores = Enumerable.Range(0, 4).Select(_ => new MongoBudgetReservationStore(database)).ToArray();
        var tenant = "tenant-contended";

        var results = await Task.WhenAll(Enumerable.Range(0, 256).Select(index => Task.Run(async () =>
            await stores[index % stores.Length].TryHoldAsync(
                Hold(tenant, 1), [new BudgetHoldConstraint(null, null, 200)], BudgetHoldMode.Exact, 1, Ct), Ct)));

        Assert.Equal(200, results.Count(result => result.Accepted));
        Assert.All(results.Where(result => !result.Accepted), result => Assert.Equal(200m, result.HeldAtDecision));
        Assert.Equal(
            Enumerable.Range(0, 200).Select(room => (decimal?)room),
            results.Where(result => result.Accepted).Select(result => result.RoomAfter).Order());
        Assert.Equal(200, (await DocumentAsync(database, tenant))["holds"].AsBsonArray.Count);
    }

    [Fact]
    public async Task ARefusedHold_LeavesTheDocumentUnchanged()
    {
        var database = Database();
        var store = new MongoBudgetReservationStore(database);
        await store.TryHoldAsync(Hold("tenant-refused", 60), [new BudgetHoldConstraint(null, null, 100)], BudgetHoldMode.Exact, 60, Ct);
        var before = await DocumentAsync(database, "tenant-refused");

        var result = await store.TryHoldAsync(Hold("tenant-refused", 60), [new BudgetHoldConstraint(null, null, 100)], BudgetHoldMode.Exact, 60, Ct);

        Assert.False(result.Accepted);
        Assert.Equal(before, await DocumentAsync(database, "tenant-refused"));
    }

    [Fact]
    public async Task ARefusedFirstHold_LeavesAnEmptyDocumentThatExpires()
    {
        var database = Database();
        var store = new MongoBudgetReservationStore(database);

        var result = await store.TryHoldAsync(Hold("tenant-first", 60), [new BudgetHoldConstraint(null, null, 10)], BudgetHoldMode.Exact, 60, Ct);

        Assert.False(result.Accepted);
        Assert.Empty(await store.ListLiveAsync("tenant-first", DateTimeOffset.UtcNow, Ct));
        Assert.True((await DocumentAsync(database, "tenant-first"))["expireAt"].ToUniversalTime() > DateTime.UtcNow);
    }

    [Fact]
    public async Task ParallelCallersOverTheTenantCap_AreRefusedAsBudgetExceeded()
    {
        var database = Database();
        var store = new MongoBudgetReservationStore(database, new BudgetHoldStoreSettings { MaxPerTenant = 5 });

        var errors = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(async () =>
            await Record.ExceptionAsync(async () =>
                await store.TryHoldAsync(Hold("tenant-capped", 1), [], BudgetHoldMode.Exact, 1, Ct)), Ct)));

        Assert.Equal(5, errors.Count(error => error is null));
        Assert.All(errors.OfType<Exception>(), error => Assert.Equal(LariErrorCategory.BudgetExceeded, Assert.IsType<LariException>(error).Category));
        Assert.Equal(5, (await store.ListLiveAsync("tenant-capped", DateTimeOffset.UtcNow, Ct)).Count);
    }

    [Fact]
    public async Task ACancelledCaller_GetsTheCancellationAndNoHold()
    {
        var database = Database();
        var store = new MongoBudgetReservationStore(database);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await store.TryHoldAsync(Hold("tenant-cancelled", 1), [], BudgetHoldMode.Exact, 1, cancelled.Token));

        Assert.Empty(await store.ListLiveAsync("tenant-cancelled", DateTimeOffset.UtcNow, Ct));
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }
}
