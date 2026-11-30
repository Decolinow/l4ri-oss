using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Persistence.MongoDB.DependencyInjection;
using Lari.AI.Persistence.MongoDB.Modules;
using Lari.AI.Persistence.PostgreSql.DependencyInjection;
using Lari.AI.Persistence.PostgreSql.Modules;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Simulated restarts (a second store instance on the same database) for the
/// durable <see cref="IStoragePreferenceStore"/> adapters, plus the storage
/// usage resolver over the persisted preference. MongoDB cases skip when no
/// MongoDB is reachable.
/// </summary>
public sealed class StoragePreferenceRestartTests
{
    private static readonly DateTimeOffset UpdatedAt = new(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Mongo_PreferenceSurvivesANewStoreInstance()
    {
        var database = await RequireMongoAsync();
        try
        {
            var tenantId = NewTenantId();
            var other = NewTenantId();
            var first = await CreateMongoStoreAsync(database);
            await first.UpsertAsync(new StoragePreferenceRecord(tenantId, "channel-media", "aws-s3", UpdatedAt, "admin"), Ct);
            await first.UpsertAsync(new StoragePreferenceRecord(tenantId, "avatars", "azure-blob", UpdatedAt, "admin"), Ct);
            await first.DeleteAsync(tenantId, "avatars", Ct);

            var second = await CreateMongoStoreAsync(database);
            var loaded = await second.GetAsync(tenantId, "channel-media", Ct);

            Assert.NotNull(loaded);
            Assert.Equal("aws-s3", loaded!.ProviderName);
            Assert.Equal(UpdatedAt, loaded.UpdatedAt);
            Assert.Equal("admin", loaded.UpdatedBy);
            Assert.Null(await second.GetAsync(tenantId, "avatars", Ct));
            Assert.Null(await second.GetAsync(other, "channel-media", Ct));
            Assert.Empty(await second.ListAsync(other, Ct));
            Assert.False(await second.DeleteAsync(other, "channel-media", Ct));
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, Ct);
        }
    }

    [Fact]
    public async Task Mongo_Migrate_RunTwice_DoesNotThrowAndCreatesTheUniqueIndex()
    {
        var database = await RequireMongoAsync();
        try
        {
            var store = new MongoStoragePreferenceStore(database);

            await store.MigrateAsync(Ct);
            await store.MigrateAsync(Ct);

            var cursor = await database
                .GetCollection<global::MongoDB.Bson.BsonDocument>("storage_preferences")
                .Indexes.ListAsync(Ct);
            var indexes = await cursor.ToListAsync(Ct);
            Assert.Contains(
                indexes,
                index => index["name"] == "tenant_usage"
                    && index.Contains("unique")
                    && index["unique"].AsBoolean);
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, Ct);
        }
    }

    [Fact]
    public async Task Resolver_UsesThePersistedPreferenceAfterRestart_AndStillGatesOnEnablement()
    {
        var database = await RequireMongoAsync();
        try
        {
            var tenantId = NewTenantId();
            var first = await CreateMongoStoreAsync(database);
            await first.UpsertAsync(
                new StoragePreferenceRecord(tenantId, "channel-media", "storage-other", UpdatedAt, "admin"), Ct);

            var restarted = await CreateMongoStoreAsync(database);
            var enablement = new MongoModuleEnablementStore(database);
            await enablement.MigrateAsync(Ct);
            var resolver = CreateResolver(restarted, enablement);

            await Assert.ThrowsAsync<ModuleNotEnabledException>(
                () => resolver.ResolveAsync("channel-media", tenantId, Ct));

            await enablement.UpsertAsync(
                new ModuleEnablementRecord(tenantId, "storage-other", true, UpdatedAt, "admin"), Ct);
            var storage = await resolver.ResolveAsync("channel-media", tenantId, Ct);

            Assert.Equal("storage-other", storage.ProviderName);
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, Ct);
        }
    }

    [Fact]
    public async Task Mongo_AddLariMongoStoragePreferenceStore_WinsOverAddLariStorageInEitherOrder_AndAHostStoreRegisteredFirstWins()
    {
        var database = await RequireMongoAsync();
        try
        {
            foreach (var durableFirst in new[] { true, false })
            {
                var services = new ServiceCollection();
                services.AddSingleton(database);
                if (durableFirst)
                {
                    services.AddLariMongoStoragePreferenceStore();
                    services.AddLariStorage();
                }
                else
                {
                    services.AddLariStorage();
                    services.AddLariMongoStoragePreferenceStore();
                }

                using var provider = services.BuildServiceProvider();
                Assert.IsType<MongoStoragePreferenceStore>(
                    provider.GetRequiredService<IStoragePreferenceStore>());
            }

            var custom = new InMemoryStoragePreferenceStore();
            var hostFirst = new ServiceCollection();
            hostFirst.AddSingleton<IStoragePreferenceStore>(custom);
            hostFirst.AddLariStorage();
            using var hostProvider = hostFirst.BuildServiceProvider();
            Assert.Same(custom, hostProvider.GetRequiredService<IStoragePreferenceStore>());
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, Ct);
        }
    }

    internal static IStorageUsageResolver CreateResolver(
        IStoragePreferenceStore preferences,
        IModuleEnablementStore enablement)
    {
        IObjectStorage[] providers = [new FakeStorage("storage-local"), new FakeStorage("storage-other")];
        var descriptors = providers
            .Select(provider => new ModuleDescriptor(provider.ProviderName, ModuleCategory.Storage, provider.ProviderName))
            .ToArray();
        var configuration = new ConfigurationBuilder().Build();
        var layout = Lari.AI.Storage.Configuration.StorageLayoutOptions.FromConfiguration(configuration);
        return new StorageUsageResolver(
            configuration,
            new StorageProviderRegistry(providers, layout),
            new InMemoryModuleRegistry(descriptors),
            enablement,
            preferences,
            new StorageLayoutVerifier(providers, layout));
    }

    private static async Task<MongoStoragePreferenceStore> CreateMongoStoreAsync(IMongoDatabase database)
    {
        var store = new MongoStoragePreferenceStore(database);
        await store.MigrateAsync(Ct);
        return store;
    }

    private static async Task<IMongoDatabase> RequireMongoAsync()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_storage_pref_restart"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        return database;
    }

    internal static string NewTenantId() => $"tenant-storage-pref-restart-{Guid.NewGuid():N}";

    private sealed class FakeStorage(string providerName) : IObjectStorage
    {
        public string ProviderName { get; } = providerName;

        public Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default)
            => Task.FromResult(obj.Key);

        public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult<StoredObject?>(null);

        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyCollection<string>>([]);
    }
}

/// <summary>
/// PostgreSQL counterparts of <see cref="StoragePreferenceRestartTests"/>; the
/// fixed <c>lari_storage_preferences</c> table is dropped when each test ends.
/// </summary>
[Collection(PostgresStoragePreferenceTable.CollectionName)]
public sealed class PostgresStoragePreferenceRestartTests : IAsyncLifetime
{
    private static readonly DateTimeOffset UpdatedAt = new(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NpgsqlDataSource? _dataSource;

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is null)
        {
            return;
        }

        await PostgresStoragePreferenceTable.DropAsync(_dataSource);
        await _dataSource.DisposeAsync();
    }

    [Fact]
    public async Task Postgres_PreferenceSurvivesANewStoreInstance()
    {
        var dataSource = RequireDataSource();
        var tenantId = StoragePreferenceRestartTests.NewTenantId();
        var other = StoragePreferenceRestartTests.NewTenantId();
        var first = new PostgresStoragePreferenceStore(dataSource);
        await first.UpsertAsync(new StoragePreferenceRecord(tenantId, "channel-media", "aws-s3", UpdatedAt, "admin"), Ct);
        await first.UpsertAsync(new StoragePreferenceRecord(tenantId, "avatars", "azure-blob", UpdatedAt, "admin"), Ct);
        await first.DeleteAsync(tenantId, "avatars", Ct);

        var second = new PostgresStoragePreferenceStore(dataSource);
        var loaded = await second.GetAsync(tenantId, "channel-media", Ct);

        Assert.NotNull(loaded);
        Assert.Equal("aws-s3", loaded!.ProviderName);
        Assert.Equal(UpdatedAt, loaded.UpdatedAt);
        Assert.Equal("admin", loaded.UpdatedBy);
        Assert.Null(await second.GetAsync(tenantId, "avatars", Ct));
        Assert.Null(await second.GetAsync(other, "channel-media", Ct));
        Assert.Empty(await second.ListAsync(other, Ct));
        Assert.False(await second.DeleteAsync(other, "channel-media", Ct));
    }

    [Fact]
    public async Task Resolver_UsesThePersistedPreferenceAfterRestart_AndStillGatesOnEnablement()
    {
        var dataSource = RequireDataSource();
        var tenantId = StoragePreferenceRestartTests.NewTenantId();
        await new PostgresStoragePreferenceStore(dataSource).UpsertAsync(
            new StoragePreferenceRecord(tenantId, "channel-media", "storage-other", UpdatedAt, "admin"), Ct);

        var enablement = new InMemoryModuleEnablementStore();
        var resolver = StoragePreferenceRestartTests.CreateResolver(
            new PostgresStoragePreferenceStore(dataSource),
            enablement);

        await Assert.ThrowsAsync<ModuleNotEnabledException>(
            () => resolver.ResolveAsync("channel-media", tenantId, Ct));

        await enablement.UpsertAsync(
            new ModuleEnablementRecord(tenantId, "storage-other", true, UpdatedAt, "admin"), Ct);
        var storage = await resolver.ResolveAsync("channel-media", tenantId, Ct);

        Assert.Equal("storage-other", storage.ProviderName);
    }

    private NpgsqlDataSource RequireDataSource()
    {
        if (_dataSource is null)
        {
            Assert.Skip($"PostgreSQL at {IntegrationInfrastructure.PostgresEndpointForDiagnostics} is not reachable.");
        }

        return _dataSource;
    }
}
