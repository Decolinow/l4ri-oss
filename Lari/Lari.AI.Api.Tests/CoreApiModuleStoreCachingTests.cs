using Lari.AI.Api.DependencyInjection;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Modules.DependencyInjection;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// The module enablement and configuration stores are read on every request; the community host puts a short read cache in front
/// of both. These tests pin that the real composition ends with BOTH ports wrapped, for every persistence profile: a store registered
/// after the wrapper would silently replace it and leave the reads uncached.
/// </summary>
public sealed class CoreApiModuleStoreCachingTests
{
    private const string MongoConnection = "mongodb://lari:pw@mongo.invalid/?authSource=admin&serverSelectionTimeoutMS=500";
    private const string PostgresConnection = "Host=postgres.invalid;Database=lari;Username=lari;Password=pw;Timeout=1";

    private static IConfiguration Configuration(params (string Key, string? Value)[] settings)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(setting => setting.Key, setting => setting.Value))
            .Build();

    /// <summary>The order of <c>Program.cs</c>: persistence, the in-memory fallbacks, the module gates, then the cache.</summary>
    private static ServiceProvider Compose(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var persistence = services.AddLariApiCorePersistenceStores(configuration);
        services.AddLariInMemoryRuntimeStores();
        services.AddLariApiModuleGatedRegistries(persistence);
        services.AddLariModuleStoreCaching();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Mongo_BothPortsAreWrapped()
    {
        using var provider = Compose(Configuration(("ConnectionStrings:Mongo", MongoConnection)));

        var enablement = Assert.IsType<CachingModuleEnablementStore>(provider.GetRequiredService<IModuleEnablementStore>());
        var config = Assert.IsType<CachingModuleConfigStore>(provider.GetRequiredService<IModuleConfigStore>());
        Assert.IsType<Lari.AI.Persistence.MongoDB.Modules.MongoModuleEnablementStore>(Inner(enablement));
        Assert.IsType<Lari.AI.Persistence.MongoDB.Modules.MongoModuleConfigStore>(Inner(config));
    }

    private static object Inner(object cachingStore)
        => cachingStore.GetType()
            .GetField("_inner", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(cachingStore)!;

    [Fact]
    public void PostgreSql_BothPortsAreWrapped()
    {
        using var provider = Compose(Configuration(("Lari:Persistence:Provider", "postgresql"), ("ConnectionStrings:Postgres", PostgresConnection)));

        Assert.IsType<CachingModuleEnablementStore>(provider.GetRequiredService<IModuleEnablementStore>());
        Assert.IsType<CachingModuleConfigStore>(provider.GetRequiredService<IModuleConfigStore>());
    }

    [Fact]
    public void InMemory_BothPortsAreWrapped()
    {
        using var provider = Compose(Configuration());

        Assert.IsType<CachingModuleEnablementStore>(provider.GetRequiredService<IModuleEnablementStore>());
        Assert.IsType<CachingModuleConfigStore>(provider.GetRequiredService<IModuleConfigStore>());
    }

    [Fact]
    public async Task TheRealHostResolvesBothPortsThroughTheCache()
    {
        await using var factory = new CoreApiFactory();

        Assert.IsType<CachingModuleEnablementStore>(factory.Services.GetRequiredService<IModuleEnablementStore>());
        Assert.IsType<CachingModuleConfigStore>(factory.Services.GetRequiredService<IModuleConfigStore>());
        Assert.Equal(ModuleStoreCacheOptions.DefaultTtl, factory.Services.GetRequiredService<ModuleStoreCacheOptions>().Ttl);
    }

    [Fact]
    public async Task TheHostSwitchLeavesTheStoresUncached()
    {
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?> { ["Lari:Modules:StoreCache:Enabled"] = "false" },
        };

        Assert.IsType<InMemoryModuleEnablementStore>(factory.Services.GetRequiredService<IModuleEnablementStore>());
        Assert.IsType<InMemoryModuleConfigStore>(factory.Services.GetRequiredService<IModuleConfigStore>());
    }

    [Fact]
    public async Task TheHostTtlIsReadFromConfiguration()
    {
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?> { ["Lari:Modules:StoreCache:TtlSeconds"] = "2" },
        };

        Assert.Equal(TimeSpan.FromSeconds(2), factory.Services.GetRequiredService<ModuleStoreCacheOptions>().Ttl);
    }
}
