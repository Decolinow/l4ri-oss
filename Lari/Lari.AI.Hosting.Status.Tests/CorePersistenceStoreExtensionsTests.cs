using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Hosting;
using Lari.AI.Persistence.MongoDB.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Lari.AI.Hosting.Status.Tests;

/// <summary>
/// <see cref="CorePersistenceStoreExtensions.AddLariApiCorePersistenceStores"/>: registration only. Every connection is lazy, so
/// no test needs a database, and nothing here resolves a store.
/// </summary>
public sealed class CorePersistenceStoreExtensionsTests
{
    private const string Mongo = "mongodb://synthetic-user:synthetic-secret@mongo.invalid:27017";
    private const string Redis = "redis.invalid:6379,abortConnect=false";

    private static IConfiguration Config(params (string Key, string Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public void NothingConfigured_IsInMemoryWithoutAnyAdapter()
    {
        var services = new ServiceCollection();

        var selected = services.AddLariApiCorePersistenceStores(Config());

        Assert.Equal(CoreApiPersistence.InMemory, selected);
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(ModuleDescriptor) && d.ImplementationInstance is ModuleDescriptor { Name: "redis" });
        Assert.Contains(services, d => d.ServiceType == typeof(ILoginAttemptStore));
    }

    [Fact]
    public void WithMongo_TheMongoSelectionIsReturned_TheRagModuleIsCore_AndNoMigrationHostedServiceRemains()
    {
        var services = new ServiceCollection();

        var selected = services.AddLariApiCorePersistenceStores(Config(("ConnectionStrings:Mongo", Mongo)));

        Assert.Equal(CoreApiPersistence.Mongo, selected);
        var rag = Assert.Single(services.Select(d => d.ImplementationInstance).OfType<ModuleDescriptor>(), m => m.Name == "mongodb-rag");
        Assert.True(rag.IsCore);
        Assert.Equal("ConnectionStrings:Mongo", rag.HostConfigurationKey);
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(MongoIndexMigrationService));
        Assert.Contains(services, d => d.ServiceType == typeof(IMongoCollectionMigration));
    }

    [Fact]
    public void WithMongoAndRedis_RedisFirstIsTheOnlyUnkeyedLoginCounter()
    {
        var services = new ServiceCollection();

        services.AddLariApiCorePersistenceStores(Config(("ConnectionStrings:Mongo", Mongo), ("ConnectionStrings:Redis", Redis)));

        Assert.Single(services, d => d.ServiceType == typeof(ILoginAttemptStore) && !d.IsKeyedService);
        Assert.Single(services, d => d.ServiceType == typeof(ILoginAttemptStore)
            && d.IsKeyedService && Equals(d.ServiceKey, LoginAttemptStoreSelection.DurableKey));
        Assert.Single(services.Select(d => d.ImplementationInstance).OfType<ModuleDescriptor>(), m => m.Name == "redis" && !m.IsCore);
    }

    [Fact]
    public void RedisAlone_IsInMemoryAndWarnsAtStart()
    {
        var services = new ServiceCollection();

        var selected = services.AddLariApiCorePersistenceStores(Config(("ConnectionStrings:Redis", Redis)));

        Assert.Equal(CoreApiPersistence.InMemory, selected);
        Assert.Contains(services, d => d.ImplementationType?.Name == "RedisWithoutPersistenceProviderWarning");
    }

    [Fact]
    public void ADatabaseNameOverride_IsAccepted_AndAnInvalidOneStopsTheStart()
    {
        new ServiceCollection().AddLariApiCorePersistenceStores(
            Config(("ConnectionStrings:Mongo", Mongo), ("Lari:Persistence:Mongo:Database", "tenant_data")));

        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddLariApiCorePersistenceStores(
            Config(("ConnectionStrings:Mongo", Mongo), ("Lari:Persistence:Mongo:Database", "bad name"))));
        Assert.Contains("Lari:Persistence:Mongo:Database", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMalformedMongoConnectionString_NamesTheKeyAndNeverEchoesTheValue()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection()
            .AddLariApiCorePersistenceStores(Config(("ConnectionStrings:Mongo", "not-a-mongo-url-synthetic-secret"))));

        Assert.Contains("ConnectionStrings:Mongo", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-secret", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Lari:Persistence:Mongo:Required", "ConnectionStrings:Mongo")]
    [InlineData("Lari:Persistence:Redis:Required", "ConnectionStrings:Redis")]
    public void ARequiredStoreThatIsMissing_StopsTheStartNamingBothKeys(string requiredKey, string connectionKey)
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => new ServiceCollection().AddLariApiCorePersistenceStores(Config((requiredKey, "true"))));

        Assert.Contains(connectionKey, error.Message, StringComparison.Ordinal);
        Assert.Contains(requiredKey, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMalformedRedisConnectionString_IsRefusedWithoutEchoingIt()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection()
            .AddLariApiCorePersistenceStores(Config(("ConnectionStrings:Redis", "redis.invalid:6379,password=synthetic-secret,unknownoption=1"))));

        Assert.Contains("ConnectionStrings:Redis", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-secret", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WithPostgres_ThePostgresSelectionIsReturned()
    {
        var services = new ServiceCollection();

        var selected = services.AddLariApiCorePersistenceStores(
            Config(("ConnectionStrings:Postgres", "Host=postgres.invalid;Database=lari;Username=u;Password=synthetic-secret")));

        Assert.Equal(CoreApiPersistence.PostgreSql, selected);
    }

    [Fact]
    public void AMalformedPostgresConnectionString_NamesTheKeyAndNeverEchoesTheValue()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection()
            .AddLariApiCorePersistenceStores(Config(("ConnectionStrings:Postgres", "garbage synthetic-secret"))));

        Assert.Contains("ConnectionStrings:Postgres", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-secret", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ANullArgument_IsRefused()
    {
        Assert.Throws<ArgumentNullException>(() => CorePersistenceStoreExtensions.AddLariApiCorePersistenceStores(null!, Config()));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddLariApiCorePersistenceStores(null!));
    }
}
