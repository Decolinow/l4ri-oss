using Lari.AI.Api.DependencyInjection;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Persistence.MongoDB.Identity;
using Lari.AI.Persistence.MongoDB.Migrations;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// Host configuration of the MongoDB persistence: the switch, its failure modes and what ends up registered. These tests
/// build service collections only; nothing connects (the driver is lazy and the host name is reserved as invalid).
/// A real MongoDB is exercised by the Docker-backed restart journey in <c>Lari.AI.Persistence.Integration.Tests</c>.
/// </summary>
public sealed class CoreApiMongoPersistenceTests
{
    private const string MongoSecret = "s3cr3t-pa55word";
    private const string MongoConnection = $"mongodb://lari:{MongoSecret}@mongo.invalid/?authSource=admin&serverSelectionTimeoutMS=500";

    private static IConfiguration Configuration(params (string Key, string? Value)[] settings)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(setting => setting.Key, setting => setting.Value))
            .Build();

    [Fact]
    public void RequiredWithoutConnectionString_FailsStartupNamingTheKey()
    {
        var configuration = Configuration(("Lari:Persistence:Mongo:Required", "true"));

        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiCorePersistenceStores(configuration));

        Assert.Contains("ConnectionStrings:Mongo", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RequiredWithAnEmptyConnectionString_FailsLikeAMissingOne()
    {
        // Compose passes the setting through as an empty string when it is not provided.
        var configuration = Configuration(
            ("ConnectionStrings:Mongo", ""),
            ("Lari:Persistence:Mongo:Required", "true"));

        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiCorePersistenceStores(configuration));
    }

    [Fact]
    public void EmptyConnectionStringWithoutRequired_KeepsTheInMemoryProfile()
    {
        var services = new ServiceCollection();

        var persistence = services.AddLariApiCorePersistenceStores(Configuration(("ConnectionStrings:Mongo", "")));

        Assert.Equal(CoreApiPersistence.InMemory, persistence);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(MongoDB.Driver.IMongoClient));
    }

    [Fact]
    public void MalformedConnectionString_FailsWithoutEchoingIt()
    {
        var malformed = "not-a-mongo-url-" + MongoSecret;

        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiCorePersistenceStores(
                Configuration(("ConnectionStrings:Mongo", malformed))));

        Assert.Contains("ConnectionStrings:Mongo", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(MongoSecret, error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("a.b")]
    [InlineData("a/b")]
    public void InvalidDatabaseName_FailsStartup(string database)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiCorePersistenceStores(Configuration(
                ("ConnectionStrings:Mongo", MongoConnection),
                ("Lari:Persistence:Mongo:Database", database))));

        Assert.Contains("Lari:Persistence:Mongo:Database", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DatabaseNameDefaultsToLariAndIsConfigurable()
    {
        Assert.Equal("lari", DatabaseNameOf(Configuration(("ConnectionStrings:Mongo", MongoConnection))));
        Assert.Equal("lari_prod", DatabaseNameOf(Configuration(
            ("ConnectionStrings:Mongo", MongoConnection),
            ("Lari:Persistence:Mongo:Database", " lari_prod "))));

        static string DatabaseNameOf(IConfiguration configuration)
        {
            var services = new ServiceCollection();
            services.AddLariApiCorePersistenceStores(configuration);
            using var provider = services.BuildServiceProvider();
            return provider.GetRequiredService<MongoDB.Driver.IMongoDatabase>().DatabaseNamespace.DatabaseName;
        }
    }

    [Fact]
    public void MongoConfigured_SelectsMongoForCoreStoresAndDescribesItAsThePersistence()
    {
        var services = new ServiceCollection();

        var persistence = services.AddLariApiCorePersistenceStores(
            Configuration(("ConnectionStrings:Mongo", MongoConnection)));

        Assert.Equal(CoreApiPersistence.Mongo, persistence);
        using var provider = services.BuildServiceProvider();
        var userStore = provider.GetRequiredService<IUserAccessStore>();
        Assert.Equal(typeof(MongoUserAccessStore), Lari.AI.Runtime.Modules.Application.HostPersistence.StoreTypeOf(userStore));
        Assert.IsType<MongoLoginAttemptStore>(provider.GetRequiredService<ILoginAttemptStore>());
        Assert.IsType<Lari.AI.Persistence.MongoDB.Identity.MongoUserPreferencesStore>(provider.GetRequiredService<IUserPreferencesStore>());
        var info = HostPersistence.Describe(Lari.AI.Runtime.Modules.Application.HostPersistence.StoreTypeOf(userStore)!);
        Assert.Equal("mongodb", info.Backend);
        Assert.True(info.IsDurable);
        Assert.Equal("ConnectionStrings:Mongo", info.ConfigurationKey);

        var descriptor = Assert.Single(Descriptors(services), module => module.Name == "mongodb");
        Assert.True(descriptor.IsCore);
        Assert.Equal(ModuleCategory.Persistence, descriptor.Category);
        Assert.Equal("ConnectionStrings:Mongo", descriptor.HostConfigurationKey);
        Assert.DoesNotContain(Descriptors(services), module => module.Name == "redis");

        // The RAG catalog module is part of the selected persistence too: host-configured, not a switch.
        var rag = Assert.Single(Descriptors(services), module => module.Name == "mongodb-rag");
        Assert.True(rag.IsCore);
        Assert.Equal("ConnectionStrings:Mongo", rag.HostConfigurationKey);
        Assert.NotEmpty(rag.Collections);
    }

    [Fact]
    public void MongoConfigured_RunsItsMigrationsBeforeBootstrapInsteadOfAsAHostedService()
    {
        var services = new ServiceCollection();

        services.AddLariApiCorePersistenceStores(Configuration(("ConnectionStrings:Mongo", MongoConnection)));

        Assert.DoesNotContain(services, descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(MongoIndexMigrationService));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IMongoCollectionMigration));
    }

    [Fact]
    public async Task MongoConfigured_AddsAReadinessCheckThatFailsWithoutRevealingTheServer()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariApiCorePersistenceStores(Configuration(("ConnectionStrings:Mongo", MongoConnection)));
        await using var provider = services.BuildServiceProvider();
        var health = provider.GetRequiredService<HealthCheckService>();

        var report = await health.CheckHealthAsync(
            registration => registration.Tags.Contains("ready"),
            TestContext.Current.CancellationToken);

        var entry = Assert.Single(report.Entries, pair => pair.Key == "mongodb");
        Assert.Equal(HealthStatus.Unhealthy, entry.Value.Status);
        Assert.DoesNotContain("mongo.invalid", entry.Value.Description ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(MongoSecret, entry.Value.ToString(), StringComparison.Ordinal);
        Assert.Equal(HealthStatus.Unhealthy, report.Status);
    }

    [Fact]
    public void WithoutMongo_NoMongoReadinessCheckIsRegistered()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariApiCorePersistenceStores(Configuration());
        services.AddHealthChecks();
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions>>().Value;

        Assert.DoesNotContain(options.Registrations, registration => registration.Name == "mongodb");
    }

    [Fact]
    public void MongoWithRedis_UsesMongoAndRedisForLocks()
    {
        var services = new ServiceCollection();

        var persistence = services.AddLariApiCorePersistenceStores(Configuration(
            ("ConnectionStrings:Mongo", MongoConnection),
            ("ConnectionStrings:Redis", "redis.invalid:6379,abortConnect=false")));

        Assert.Equal(CoreApiPersistence.Mongo, persistence);
        using var provider = services.BuildServiceProvider();
        // With Redis the access cache wraps the account store (invalidation on every access-relevant write); the data stays in MongoDB.
        var users = provider.GetRequiredService<IUserAccessStore>();
        Assert.IsType<Lari.AI.Runtime.Identity.Caching.InvalidatingUserAccessStore>(users);
        Assert.Equal(typeof(MongoUserAccessStore), Lari.AI.Runtime.Modules.Application.HostPersistence.StoreTypeOf(users));
        Assert.IsType<Lari.AI.Distribution.Redis.Locks.RedisDistributedLockService>(provider.GetRequiredService<Lari.AI.Core.Shared.Concurrency.IDistributedLockService>());
        var redis = Assert.Single(Descriptors(services), module => module.Name == "redis");
        Assert.False(redis.IsCore);
        Assert.Equal(ModuleCategory.Cache, redis.Category);
        Assert.Equal(
            ["mongodb", "mongodb-rag"],
            Descriptors(services).Where(module => module.IsCore).Select(module => module.Name).Order().ToArray());
    }

    [Fact]
    public void RedisRequiredStillFailsWhenItsStringIsMissingEvenWithMongoConfigured()
    {
        var configuration = Configuration(
            ("ConnectionStrings:Mongo", MongoConnection),
            ("Lari:Persistence:Redis:Required", "true"));

        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiCorePersistenceStores(configuration));
    }

    [Fact]
    public void RegistryFactories_PickTheMongoAgentAndRagCatalogStores()
    {
        var services = new ServiceCollection();
        services.AddLariApiCorePersistenceStores(Configuration(("ConnectionStrings:Mongo", MongoConnection)));
        using var provider = services.BuildServiceProvider();

        Assert.IsType<Lari.AI.Persistence.MongoDB.Agents.MongoAgentRegistry>(
            CoreApiRegistryExtensions.CreateAgentRegistryFactory(CoreApiPersistence.Mongo)(provider));
        Assert.IsType<Lari.AI.Persistence.MongoDB.Rag.MongoRagCatalogStore>(
            CoreApiRegistryExtensions.CreateRagCatalogStoreFactory(CoreApiPersistence.Mongo)(provider));
    }

    private static IEnumerable<ModuleDescriptor> Descriptors(IServiceCollection services)
        => services
            .Where(descriptor => descriptor.ServiceType == typeof(ModuleDescriptor))
            .Select(descriptor => descriptor.ImplementationInstance)
            .OfType<ModuleDescriptor>();
}
