using Lari.AI.Core.Memory.Vector;
using Lari.AI.Persistence.MongoDB.Integrations;
using Lari.AI.Persistence.MongoDB.Migrations;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Service-collection checks for the vector job and embedding state stores that <c>AddLariMongoMemoryGovernanceStores()</c> registers.
/// No database is contacted: the Mongo client connects lazily and is never used.
/// </summary>
public sealed class MongoMemoryVectorStoresRegistrationTests
{
    [Fact]
    public void AddLariMongoMemoryGovernanceStores_RegistersTheVectorStoresAndTheirMigrations()
    {
        var services = new ServiceCollection();

        services.AddLariMongoMemoryGovernanceStores();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMemoryVectorJobStore));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMemoryEmbeddingStateStore));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(MongoMemoryVectorJobStore));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(MongoMemoryEmbeddingStateStore));
        Assert.Equal(
            5,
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
                services.AddLariMongoMemoryGovernanceStores();
                services.AddLariMemoryRuntimeServices();
            }
            else
            {
                services.AddLariMemoryRuntimeServices();
                services.AddLariMongoMemoryGovernanceStores();
            }

            using var provider = services.BuildServiceProvider();

            Assert.IsType<MongoMemoryVectorJobStore>(provider.GetRequiredService<IMemoryVectorJobStore>());
            Assert.Same(provider.GetRequiredService<IMemoryVectorJobStore>(), provider.GetRequiredService<IMemoryVectorJobQueue>());
            Assert.IsType<MongoMemoryEmbeddingStateStore>(provider.GetRequiredService<IMemoryEmbeddingStateStore>());
        }
    }
}
