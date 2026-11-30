using Lari.AI.Api.DependencyInjection;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Persistence.MongoDB.Identity;
using Lari.AI.Persistence.PostgreSql.Identity;
using Lari.AI.Distribution.Redis.Identity;
using Lari.AI.Distribution.Redis.Locks;
using Lari.AI.Distribution.Redis.Runs;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>The explicit <c>Lari:Persistence:Provider</c> selector, Redis as locks and cache, and the coverage summary.</summary>
public sealed class CoreApiPersistenceProviderTests
{
    private const string Secret = "s3cr3t-pa55word";
    private const string Mongo = $"mongodb://lari:{Secret}@mongo.invalid/?authSource=admin&serverSelectionTimeoutMS=500";
    private const string Postgres = $"Host=postgres.invalid;Database=lari;Username=lari;Password={Secret};Timeout=1";
    private const string Redis = "redis.invalid:6379,abortConnect=false";

    private static IConfiguration Config(params (string Key, string? Value)[] settings)
        => new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => s.Value)).Build();

    [Theory]
    [InlineData("mongodb", "ConnectionStrings:Mongo")]
    [InlineData("postgresql", "ConnectionStrings:Postgres")]
    [InlineData("MongoDB", "ConnectionStrings:Mongo")]
    public void ExplicitProviderWithoutItsConnectionString_FailsNamingTheKey(string provider, string key)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiCorePersistenceStores(Config(("Lari:Persistence:Provider", provider))));

        Assert.Contains(key, error.Message, StringComparison.Ordinal);
        Assert.Contains("Lari:Persistence:Provider", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MongoTlsCaFileThatDoesNotExist_FailsAtStartupWithoutNamingThePathOrThePassword()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiCorePersistenceStores(Config(
                ("Lari:Persistence:Provider", "mongodb"), ("ConnectionStrings:Mongo", Mongo),
                ("Lari:Persistence:Mongo:TlsCaFile", "/no/such/dir/ca.pem"))));

        Assert.Contains("Lari:Persistence:Mongo:TlsCaFile", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("/no/such", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownProvider_FailsListingTheAllowedValues()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiCorePersistenceStores(Config(("Lari:Persistence:Provider", "sqlite"))));

        Assert.Contains("sqlite", error.Message, StringComparison.Ordinal);
        Assert.Contains("mongodb, postgresql, memory", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ProviderMemory_IgnoresEveryConnectionString()
    {
        var services = new ServiceCollection();

        var selected = services.AddLariApiCorePersistenceStores(Config(
            ("Lari:Persistence:Provider", "memory"), ("ConnectionStrings:Mongo", Mongo), ("ConnectionStrings:Postgres", Postgres)));

        Assert.Equal(CoreApiPersistence.InMemory, selected);
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(MongoDB.Driver.IMongoClient));
        Assert.DoesNotContain(services, d => d.ImplementationType == typeof(PostgresUserAccessStore));
    }

    [Fact]
    public void ProviderExplicit_WinsOverAnotherConfiguredConnectionString()
    {
        var services = new ServiceCollection();

        var selected = services.AddLariApiCorePersistenceStores(Config(
            ("Lari:Persistence:Provider", "postgresql"), ("ConnectionStrings:Mongo", Mongo), ("ConnectionStrings:Postgres", Postgres)));

        Assert.Equal(CoreApiPersistence.PostgreSql, selected);
        using var provider = services.BuildServiceProvider();
        Assert.Equal(typeof(PostgresUserAccessStore), HostPersistence.StoreTypeOf(provider.GetRequiredService<IUserAccessStore>()));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(MongoDB.Driver.IMongoClient));
    }

    [Theory]
    [InlineData(new[] { "Mongo" }, "Mongo")]
    [InlineData(new[] { "Postgres" }, "PostgreSql")]
    [InlineData(new[] { "Redis" }, "InMemory")]
    [InlineData(new[] { "Mongo", "Redis" }, "Mongo")]
    [InlineData(new[] { "Postgres", "Redis" }, "PostgreSql")]
    [InlineData(new string[0], "InMemory")]
    public void WithoutAProvider_TheInferenceNeverPicksRedis(string[] configured, string expected)
    {
        var values = new Dictionary<string, string> { ["Mongo"] = Mongo, ["Postgres"] = Postgres, ["Redis"] = Redis };
        var settings = configured.Select(name => ($"ConnectionStrings:{name}", (string?)values[name])).ToArray();

        Assert.Equal(expected, CoreApiPersistenceSelection.ResolveProvider(Config(settings)).ToString());
    }

    [Fact]
    public void PostgreSql_RegistersTheCatalogGovernanceAndLoginCounterStores()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariApiCorePersistenceStores(Config(
            ("Lari:Persistence:Provider", "postgresql"), ("ConnectionStrings:Postgres", Postgres)));
        using var provider = services.BuildServiceProvider();

        Assert.IsType<Lari.AI.Persistence.PostgreSql.Retrieval.PostgresRagCatalogStore>(
            CoreApiRegistryExtensions.CreateRagCatalogStoreFactory(CoreApiPersistence.PostgreSql)(provider));
        Assert.IsType<Lari.AI.Persistence.PostgreSql.Retrieval.PostgresRagCatalogStore>(provider.GetRequiredService<Lari.AI.Core.Retrieval.Ports.IRagCatalogStore>());
        Assert.IsType<Lari.AI.Persistence.PostgreSql.Retrieval.PostgresRagCleanupStore>(provider.GetRequiredService<Lari.AI.Core.Retrieval.Ports.IRagCleanupStore>());
        Assert.IsType<Lari.AI.Persistence.PostgreSql.Integrations.PostgresIntegrationCatalogStore>(provider.GetRequiredService<Lari.AI.Core.Integrations.Ports.IIntegrationCatalogStore>());
        Assert.IsType<Lari.AI.Persistence.PostgreSql.Memory.PostgresMemoryPolicyStore>(provider.GetRequiredService<Lari.AI.Core.Memory.Ports.IMemoryPolicyStore>());
        Assert.IsType<Lari.AI.Persistence.PostgreSql.Memory.PostgresMemoryAuditStore>(provider.GetRequiredService<Lari.AI.Core.Memory.Ports.IMemoryAuditStore>());
        Assert.IsType<PostgresLoginAttemptStore>(provider.GetRequiredService<ILoginAttemptStore>());
        Assert.IsType<Lari.AI.Persistence.PostgreSql.Identity.PostgresUserPreferencesStore>(provider.GetRequiredService<IUserPreferencesStore>());
    }

    [Fact]
    public async Task PostgreSql_RegistersItsStoresDescriptorAndReadinessWithoutLeakingTheString()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariApiCorePersistenceStores(Config(
            ("Lari:Persistence:Provider", "postgresql"), ("ConnectionStrings:Postgres", Postgres)));
        await using var provider = services.BuildServiceProvider();

        var descriptor = Assert.Single(services.Select(d => d.ImplementationInstance).OfType<ModuleDescriptor>(), m => m.Name == "postgresql");
        Assert.True(descriptor.IsCore);
        Assert.Equal("postgresql", HostPersistence.Describe(HostPersistence.StoreTypeOf(provider.GetRequiredService<IUserAccessStore>())!).Backend);
        Assert.IsType<Lari.AI.Persistence.PostgreSql.Agents.PostgresAgentRegistry>(
            CoreApiRegistryExtensions.CreateAgentRegistryFactory(CoreApiPersistence.PostgreSql)(provider));
        var report = await provider.GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(r => r.Tags.Contains("ready"), TestContext.Current.CancellationToken);
        var entry = Assert.Single(report.Entries, e => e.Key == "postgresql");
        Assert.Equal(HealthStatus.Unhealthy, entry.Value.Status);
        Assert.DoesNotContain(Secret, entry.Value.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("postgres.invalid", entry.Value.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void PostgreSql_MalformedConnectionString_FailsWithoutEchoingIt()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiCorePersistenceStores(Config(
                ("Lari:Persistence:Provider", "postgresql"), ("ConnectionStrings:Postgres", "Hos t=;bogus=" + Secret))));

        Assert.Contains("ConnectionStrings:Postgres", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("mongodb")]
    [InlineData("postgresql")]
    [InlineData("memory")]
    public void RedisNextToAnotherProvider_RegistersLocksAndCacheAndNothingElse(string provider)
    {
        var services = new ServiceCollection();

        services.AddLariApiCorePersistenceStores(Config(
            ("Lari:Persistence:Provider", provider), ("ConnectionStrings:Mongo", Mongo), ("ConnectionStrings:Postgres", Postgres),
            ("ConnectionStrings:Redis", Redis)));

        using var built = services.BuildServiceProvider();
        Assert.IsType<RedisDistributedLockService>(built.GetRequiredService<IDistributedLockService>());
        Assert.IsType<RedisRunCancellationStore>(built.GetRequiredService<IRunCancellationStore>());
        var redis = Assert.Single(services.Select(d => d.ImplementationInstance).OfType<ModuleDescriptor>(), m => m.Name == "redis");
        Assert.Equal(ModuleCategory.Cache, redis.Category);
        Assert.False(redis.IsCore);
        Assert.Equal("Redis (locks and cache)", redis.DisplayName);
        Assert.DoesNotContain(services.Select(d => d.ImplementationInstance).OfType<ModuleDescriptor>(), m => m.Name == "redis-lock");
    }

    [Fact]
    public void PostgresHostWithRedis_UsesTheRedisFirstLoginCounter()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariApiCorePersistenceStores(Config(
            ("Lari:Persistence:Provider", "postgresql"), ("ConnectionStrings:Postgres", Postgres), ("ConnectionStrings:Redis", Redis)));
        using var provider = services.BuildServiceProvider();

        Assert.IsType<RedisFirstLoginAttemptStore>(provider.GetRequiredService<ILoginAttemptStore>());
        Assert.IsType<PostgresLoginAttemptStore>(
            provider.GetRequiredKeyedService<ILoginAttemptStore>(LoginAttemptStoreSelection.DurableKey));
        Assert.Single(services, d => d.ServiceType == typeof(ILoginAttemptStore) && !d.IsKeyedService);
    }

    [Theory]
    [InlineData("memory", typeof(Lari.AI.Runtime.Identity.Infrastructure.InMemory.InMemoryLoginAttemptStore))]
    [InlineData("mongodb", typeof(MongoLoginAttemptStore))]
    public void EveryProviderWithRedis_KeepsItsOwnCounterAsTheFallback(string provider, Type durable)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariApiCorePersistenceStores(Config(
            ("Lari:Persistence:Provider", provider), ("ConnectionStrings:Mongo", Mongo), ("ConnectionStrings:Redis", Redis)));
        using var built = services.BuildServiceProvider();

        Assert.IsType<RedisFirstLoginAttemptStore>(built.GetRequiredService<ILoginAttemptStore>());
        Assert.IsType(durable, built.GetRequiredKeyedService<ILoginAttemptStore>(LoginAttemptStoreSelection.DurableKey));
    }

    [Fact]
    public void WithoutRedis_TheProvidersCounterIsTheCounter()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariApiCorePersistenceStores(Config(
            ("Lari:Persistence:Provider", "postgresql"), ("ConnectionStrings:Postgres", Postgres)));
        using var built = services.BuildServiceProvider();

        Assert.IsType<PostgresLoginAttemptStore>(built.GetRequiredService<ILoginAttemptStore>());
        Assert.DoesNotContain(services, d => d.IsKeyedService && Equals(d.ServiceKey, LoginAttemptStoreSelection.DurableKey));
    }

    [Fact]
    public void LoginCounterSelection_IsIdempotentAndIndependentOfARegistrationAfterIt()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariApiCorePersistenceStores(Config(
            ("Lari:Persistence:Provider", "postgresql"), ("ConnectionStrings:Postgres", Postgres), ("ConnectionStrings:Redis", Redis)));

        services.UseRedisFirstLoginAttemptStore(Redis);
        // The Redis registration of the host cannot replace the counter: the port has one registration.
        Lari.AI.Distribution.Redis.DependencyInjection.LariRedisDistributionExtensions.AddLariRedisLoginAttemptStore(services, Redis);
        using var built = services.BuildServiceProvider();

        Assert.IsType<RedisFirstLoginAttemptStore>(built.GetRequiredService<ILoginAttemptStore>());
        Assert.Single(services, d => d.IsKeyedService && Equals(d.ServiceKey, LoginAttemptStoreSelection.DurableKey));
    }

    [Fact]
    public async Task RedisConfigured_RegistersTheMemoryProbeAndAHealthCheckThatIsNotPartOfReadiness()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariApiCorePersistenceStores(Config(("ConnectionStrings:Redis", Redis), ("Lari:Redis:Memory:WarnPercent", "70")));
        await using var provider = services.BuildServiceProvider();

        Assert.Contains(provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), service => service is Lari.AI.Distribution.Redis.Monitoring.RedisMemoryProbe);
        Assert.NotNull(provider.GetRequiredService<Lari.AI.Distribution.Redis.Monitoring.IRedisMemoryPressure>());
        var registration = Assert.Single(
            provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<HealthCheckServiceOptions>>().Value.Registrations,
            r => r.Name == "redis-memory");
        Assert.Contains("redis", registration.Tags);
        Assert.DoesNotContain("ready", registration.Tags);
        Assert.Equal(70, provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Lari.AI.Distribution.Redis.Monitoring.RedisMemoryHealthOptions>>().Value.WarnPercent);
    }

    [Fact]
    public async Task RedisDownAtStart_DoesNotStopTheHostAndSignInFallsBackAndCountsIt()
    {
        // Without abortConnect=false the connection is opened when the multiplexer is first built, and that throws when Redis is down.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(_ => throw new DownRedisException());
        services.AddLariApiCorePersistenceStores(Config(("ConnectionStrings:Redis", "redis.invalid:6379")));
        await using var provider = services.BuildServiceProvider();
        var fallbacks = 0L;
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "lari.login_attempts.fallback") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref fallbacks, value));
        listener.Start();

        // The hosted services (the memory probe among them) build without opening a connection.
        var hosted = provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().ToList();
        var store = provider.GetRequiredService<ILoginAttemptStore>();
        await store.SetAsync("default:alice", new Lari.AI.Core.Identity.Domain.LoginAttemptState(3, null), TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync("default:alice", TestContext.Current.CancellationToken);

        Assert.Contains(hosted, service => service is Lari.AI.Distribution.Redis.Monitoring.RedisMemoryProbe);
        Assert.Equal(3, loaded!.FailureCount);
        Assert.True(Interlocked.Read(ref fallbacks) >= 2);
    }

    private sealed class DownRedisException() : StackExchange.Redis.RedisException("Redis is down.");

    [Fact]
    public void RedisBusOptionsOutOfRange_StopTheStartAndNameTheKeys()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiCorePersistenceStores(Config(
                ("ConnectionStrings:Redis", Redis), ("Lari:Redis:EventBus:FeedPartitions", "0"), ("Lari:Redis:EventBus:HighWatermarkPercent", "10"))));

        Assert.Contains("FeedPartitions", error.Message, StringComparison.Ordinal);
        Assert.Contains("HighWatermarkPercent", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ProviderRedis_IsNotSupportedAndNamesTheAllowedValues()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddLariApiCorePersistenceStores(Config(
                ("Lari:Persistence:Provider", "redis"), ("ConnectionStrings:Redis", Redis))));

        Assert.Contains("'redis' is not supported", error.Message, StringComparison.Ordinal);
        Assert.Contains("Allowed values: mongodb, postgresql, memory.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RedisConnectionStringAlone_ResolvesToMemoryWithTheLockServiceRegistered()
    {
        var services = new ServiceCollection();

        var selected = services.AddLariApiCorePersistenceStores(Config(("ConnectionStrings:Redis", Redis)));

        Assert.Equal(CoreApiPersistence.InMemory, selected);
        using var built = services.BuildServiceProvider();
        Assert.IsType<RedisDistributedLockService>(built.GetRequiredService<IDistributedLockService>());
        Assert.IsType<RedisRunCancellationStore>(built.GetRequiredService<IRunCancellationStore>());
        Assert.Contains(services, d => d.ImplementationType?.Name == "RedisWithoutPersistenceProviderWarning");
        Assert.Single(services.Select(d => d.ImplementationInstance).OfType<ModuleDescriptor>(), m => m.Name == "redis" && !m.IsCore);
    }

    [Fact]
    public void WithoutRedis_NoLockOrCacheRegistrationExists()
    {
        var services = new ServiceCollection();

        services.AddLariApiCorePersistenceStores(Config(("Lari:Persistence:Provider", "mongodb"), ("ConnectionStrings:Mongo", Mongo)));

        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IDistributedLockService));
        Assert.DoesNotContain(services.Select(d => d.ImplementationInstance).OfType<ModuleDescriptor>(), m => m.Name == "redis");
    }

    [Theory]
    [InlineData("mongodb", "Agents", true)]
    [InlineData("mongodb", "RAG catalog", true)]
    [InlineData("mongodb", "RAG cleanup tasks", true)]
    [InlineData("postgresql", "RAG cleanup tasks", true)]
    [InlineData("memory", "RAG cleanup tasks", false)]
    [InlineData("mongodb", "Chat sessions and messages", true)]
    [InlineData("postgresql", "Agents", true)]
    [InlineData("postgresql", "Failed-login counters", true)]
    [InlineData("postgresql", "RAG catalog", true)]
    [InlineData("postgresql", "Integration catalogs", true)]
    [InlineData("postgresql", "Memory governance", true)]
    [InlineData("postgresql", "Runs, events and checkpoints", true)]
    [InlineData("postgresql", "Background tool actions", true)]
    [InlineData("postgresql", "Budgets and usage ledgers", true)]
    [InlineData("mongodb", "Failed-login counters", true)]
    [InlineData("memory", "Users, tenants and settings", false)]
    public void WholeHost_CoverageReportsWhatEachProviderKeepsDurably(string provider, string area, bool durable)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Lari:Persistence:Provider"] = provider,
            ["ConnectionStrings:Mongo"] = Mongo,
            ["ConnectionStrings:Postgres"] = Postgres,
            ["ConnectionStrings:Redis"] = Redis,
        };
        var services = CoreApiMongoHostCompositionTests.CaptureHostServices(settings);
        using var provider2 = services.BuildServiceProvider();

        var coverage = HostPersistence.DescribeCoverage(provider2);

        Assert.True(durable ? coverage.Durable.Contains(area) : coverage.InMemory.Contains(area),
            $"{provider}/{area}: durable=[{string.Join("; ", coverage.Durable)}] inMemory=[{string.Join("; ", coverage.InMemory)}]");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostgreSqlHost_ReportsNothingInMemory(bool withRedis)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Lari:Persistence:Provider"] = "postgresql",
            ["ConnectionStrings:Postgres"] = Postgres,
        };
        if (withRedis)
        {
            settings["ConnectionStrings:Redis"] = Redis;
        }

        var services = CoreApiMongoHostCompositionTests.CaptureHostServices(settings);
        using var built = services.BuildServiceProvider();

        var coverage = HostPersistence.DescribeCoverage(built);

        Assert.True(coverage.InMemory.Count == 0, $"in memory on PostgreSQL: {string.Join("; ", coverage.InMemory)}");
    }
}
