using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.MongoDB.Integrations;
using Lari.AI.Persistence.MongoDB.Migrations;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Service-collection checks for <c>AddLariMongoMemoryPolicyStores()</c>. No
/// database is contacted: the Mongo client connects lazily and is never used.
/// </summary>
public sealed class MongoMemoryPolicyStoresRegistrationTests
{
    [Fact]
    public void AddLariMongoMemoryPolicyStores_RegistersPortsConcreteTypesAndMigrations()
    {
        var services = new ServiceCollection();

        services.AddLariMongoMemoryPolicyStores();

        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(IMemoryPolicyTemplateStore));
        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(IMemoryRankingPolicyStore));
        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(MongoMemoryPolicyTemplateStore));
        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(MongoMemoryRankingPolicyStore));
        Assert.Equal(
            2,
            services.Count(descriptor => descriptor.ServiceType == typeof(IMongoCollectionMigration)));
    }

    [Fact]
    public void DurableStores_WinOverTheInMemoryDefaults_InEitherCallOrder()
    {
        foreach (var durableFirst in new[] { true, false })
        {
            var services = new ServiceCollection();
            services.AddSingleton(
                new MongoClient("mongodb://127.0.0.1:1").GetDatabase("lari_registration_only"));
            if (durableFirst)
            {
                services.AddLariMongoMemoryPolicyStores();
                services.AddLariInMemoryMemoryDefaults();
            }
            else
            {
                services.AddLariInMemoryMemoryDefaults();
                services.AddLariMongoMemoryPolicyStores();
            }

            using var provider = services.BuildServiceProvider();

            Assert.IsType<MongoMemoryPolicyTemplateStore>(
                provider.GetRequiredService<IMemoryPolicyTemplateStore>());
            Assert.IsType<MongoMemoryRankingPolicyStore>(
                provider.GetRequiredService<IMemoryRankingPolicyStore>());
        }
    }
}
