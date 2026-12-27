using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.MongoDB.Billing;
using Lari.AI.Persistence.PostgreSql.Billing;
using MongoDB.Driver;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The pending-job ledger contract against a real database: registration is idempotent, closing keeps the first state and drops the
/// encrypted provider data, and the conditional replacement used by the secret re-encryption only applies to a pending job whose
/// stored cipher text still is the expected one.
/// </summary>
public abstract class GenerationJobLedgerStoreTests : IAsyncLifetime
{
    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => DisposeLedgerAsync();

    private static readonly DateTimeOffset Submitted = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

    protected abstract Task<IGenerationJobLedger?> CreateLedgerAsync();

    protected abstract ValueTask DisposeLedgerAsync();

    private static GenerationJobRecord Job(string tenant, string request, string? data = "cipher-1", DateTimeOffset? expires = null) => new(
        tenant, "provider-a", request, "video", "model-x", 2, Submitted, Quantity: 8.5m, ProtectedProviderData: data,
        ProviderDataIv: data is null ? null : "iv-1", ExpiresAt: expires ?? Submitted.AddDays(365000), Variant: "720p");

    private async Task<(IGenerationJobLedger Ledger, string Tenant)> StartAsync()
    {
        var ledger = await CreateLedgerAsync();
        if (ledger is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return (ledger, $"tenant-job-{Guid.NewGuid():N}");
    }

    [Fact]
    public async Task Register_RoundTripsEveryFieldAndKeepsTheFirstRecord()
    {
        var (ledger, tenant) = await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        var job = Job(tenant, "r1");

        await ledger.RegisterAsync(job, ct);
        await ledger.RegisterAsync(job with { Kind = "image", Quantity = 1m, ProtectedProviderData = "other" }, ct);
        var read = await ledger.GetAsync(tenant, "provider-a", "r1", ct);

        Assert.Equal(job, read);
        Assert.Null(await ledger.GetAsync(tenant, "provider-a", "unknown", ct));
        Assert.Null(await ledger.GetAsync("another-tenant", "provider-a", "r1", ct));
    }

    [Fact]
    public async Task Register_Concurrently_StoresOneRecord()
    {
        var (ledger, tenant) = await StartAsync();
        var ct = TestContext.Current.CancellationToken;

        await Task.WhenAll(Enumerable.Range(0, 16).Select(i =>
            ledger.RegisterAsync(Job(tenant, "same") with { Quantity = i }, ct).AsTask()));

        var pending = await ledger.ListPendingAsync(tenant, Submitted.AddDays(1), 50, ct);
        Assert.Single(pending);
    }

    [Fact]
    public async Task Close_DropsProviderDataKeepsTheFirstStateAndAnswersForUnknown()
    {
        var (ledger, tenant) = await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        await ledger.RegisterAsync(Job(tenant, "r1"), ct);

        Assert.True(await ledger.CloseAsync(tenant, "provider-a", "r1", GenerationJobLedgerState.Failed, Submitted.AddMinutes(5), ct));
        Assert.True(await ledger.MarkFetchedAsync(tenant, "provider-a", "r1", Submitted.AddMinutes(9), ct));
        Assert.False(await ledger.MarkFetchedAsync(tenant, "provider-a", "nope", Submitted.AddMinutes(9), ct));

        var read = await ledger.GetAsync(tenant, "provider-a", "r1", ct);
        Assert.NotNull(read);
        Assert.Equal(GenerationJobLedgerState.Failed, read.State);
        Assert.Equal(Submitted.AddMinutes(5), read.FetchedAt);
        Assert.Null(read.ProtectedProviderData);
        Assert.Null(read.ProviderDataIv);
        Assert.Empty(await ledger.ListPendingAsync(tenant, Submitted.AddDays(1), 50, ct));
    }

    [Fact]
    public async Task ListPending_FiltersByTenantAndAgeOldestFirstWithinTheLimit()
    {
        var (ledger, tenant) = await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        await ledger.RegisterAsync(Job(tenant, "late") with { SubmittedAt = Submitted.AddHours(3) }, ct);
        await ledger.RegisterAsync(Job(tenant, "early") with { SubmittedAt = Submitted.AddHours(1) }, ct);
        await ledger.RegisterAsync(Job(tenant, "middle") with { SubmittedAt = Submitted.AddHours(2) }, ct);
        await ledger.RegisterAsync(Job($"{tenant}-other", "other"), ct);

        var all = await ledger.ListPendingAsync(tenant, Submitted.AddHours(10), 50, ct);
        var limited = await ledger.ListPendingAsync(tenant, Submitted.AddHours(10), 2, ct);
        var older = await ledger.ListPendingAsync(tenant, Submitted.AddHours(2.5), 50, ct);

        Assert.Equal(["early", "middle", "late"], all.Select(j => j.ProviderRequestId));
        Assert.Equal(["early", "middle"], limited.Select(j => j.ProviderRequestId));
        Assert.Equal(["early", "middle"], older.Select(j => j.ProviderRequestId));
        Assert.Empty(await ledger.ListPendingAsync(tenant, Submitted.AddHours(10), 0, ct));
        var stale = await ledger.ListStalePendingAsync(Submitted.AddHours(10), 1000, ct);
        Assert.Contains(stale, j => j.TenantId == $"{tenant}-other");
        Assert.Equal(3, stale.Count(j => j.TenantId == tenant));
    }

    [Fact]
    public async Task ClearExpired_DropsOnlyDataPastItsExpiry()
    {
        var (ledger, tenant) = await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        var farFuture = DateTimeOffset.UtcNow.AddYears(50);
        await ledger.RegisterAsync(Job(tenant, "expired", expires: Submitted.AddHours(1)), ct);
        await ledger.RegisterAsync(Job(tenant, "alive", expires: farFuture), ct);
        await ledger.RegisterAsync(Job(tenant, "nodata", data: null), ct);

        var cleared = await ledger.ClearExpiredProviderDataAsync(Submitted.AddHours(2), ct);

        Assert.True(cleared >= 1);
        // The expired row is returned without its data whether or not it was cleared yet (the read masks it), so check the live ones.
        Assert.NotNull((await ledger.GetAsync(tenant, "provider-a", "alive", ct))!.ProtectedProviderData);
        Assert.Null((await ledger.GetAsync(tenant, "provider-a", "expired", ct))!.ProtectedProviderData);
        Assert.Equal(0, await ledger.ClearExpiredProviderDataAsync(Submitted.AddHours(2), ct));
    }

    [Fact]
    public async Task ReplaceProviderData_AppliesOnlyToAPendingJobWithTheExpectedCipherText()
    {
        var (ledger, tenant) = await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        await ledger.RegisterAsync(Job(tenant, "r1"), ct);
        await ledger.RegisterAsync(Job(tenant, "r2"), ct);

        Assert.False(await ledger.ReplaceProviderDataAsync(tenant, "provider-a", "r1", "stale", "cipher-2", "iv-2", ct));
        Assert.False(await ledger.ReplaceProviderDataAsync(tenant, "provider-a", "missing", "cipher-1", "cipher-2", "iv-2", ct));
        Assert.True(await ledger.ReplaceProviderDataAsync(tenant, "provider-a", "r1", "cipher-1", "cipher-2", "iv-2", ct));
        Assert.False(await ledger.ReplaceProviderDataAsync(tenant, "provider-a", "r1", "cipher-1", "cipher-3", "iv-3", ct));

        var r1 = await ledger.GetAsync(tenant, "provider-a", "r1", ct);
        Assert.Equal("cipher-2", r1!.ProtectedProviderData);
        Assert.Equal("iv-2", r1.ProviderDataIv);
        Assert.Equal("cipher-1", (await ledger.GetAsync(tenant, "provider-a", "r2", ct))!.ProtectedProviderData);

        // A closed job is left alone.
        await ledger.MarkFetchedAsync(tenant, "provider-a", "r2", Submitted.AddMinutes(1), ct);
        Assert.False(await ledger.ReplaceProviderDataAsync(tenant, "provider-a", "r2", "cipher-1", "cipher-9", "iv-9", ct));
        Assert.Null((await ledger.GetAsync(tenant, "provider-a", "r2", ct))!.ProtectedProviderData);
    }

    [Fact]
    public async Task ReplaceProviderData_ConcurrentWithClose_NeverLeavesDataOnAClosedJob()
    {
        var (ledger, tenant) = await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 20; i++)
        {
            var request = $"race-{i}";
            await ledger.RegisterAsync(Job(tenant, request), ct);
            await Task.WhenAll(
                ledger.ReplaceProviderDataAsync(tenant, "provider-a", request, "cipher-1", "cipher-2", "iv-2", ct).AsTask(),
                ledger.MarkFetchedAsync(tenant, "provider-a", request, Submitted.AddMinutes(1), ct).AsTask());

            var read = await ledger.GetAsync(tenant, "provider-a", request, ct);
            Assert.Equal(GenerationJobLedgerState.Fetched, read!.State);
            Assert.Null(read.ProtectedProviderData);
        }
    }
}

/// <summary>Runs <see cref="GenerationJobLedgerStoreTests"/> against a real MongoDB.</summary>
public sealed class MongoGenerationJobLedgerStoreTests : GenerationJobLedgerStoreTests
{
    private IMongoDatabase? _database;

    protected override async Task<IGenerationJobLedger?> CreateLedgerAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(IntegrationInfrastructure.UniqueDatabaseName("lari_it_genjobs"));
        if (_database is null)
        {
            return null;
        }

        var ledger = new MongoGenerationJobLedger(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => ledger.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            return null;
        }

        return ledger;
    }

    protected override async ValueTask DisposeLedgerAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }
}

/// <summary>Runs <see cref="GenerationJobLedgerStoreTests"/> against a real PostgreSQL.</summary>
[Collection(PostgresStoreTables.CollectionName)]
public sealed class PostgresGenerationJobLedgerStoreTests : GenerationJobLedgerStoreTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IGenerationJobLedger?> CreateLedgerAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresGenerationJobLedger(_dataSource);
    }

    protected override async ValueTask DisposeLedgerAsync()
    {
        if (_dataSource is not null)
        {
            await PostgresStoreTables.DropAsync(_dataSource);
            await _dataSource.DisposeAsync();
        }
    }
}
