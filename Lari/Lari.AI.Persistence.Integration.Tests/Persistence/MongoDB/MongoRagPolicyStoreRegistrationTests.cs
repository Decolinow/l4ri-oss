using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using Lari.AI.Persistence.MongoDB.Rag;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Service-collection checks for <c>AddLariMongoRagPolicyStore()</c>. No
/// database is contacted: the Mongo client connects lazily and is never used.
/// </summary>
public sealed class MongoRagPolicyStoreRegistrationTests
{
    [Fact]
    public void AddLariMongoRagPolicyStore_RegistersThePortAndAMigration()
    {
        var services = new ServiceCollection();

        services.AddLariMongoRagPolicyStore();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IRagPolicyStore));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(MongoRagPolicyStore));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMongoCollectionMigration));
    }

    [Fact]
    public void DurableStore_WinsOverTheInMemoryDefault_InEitherCallOrder()
    {
        foreach (var durableFirst in new[] { true, false })
        {
            var services = new ServiceCollection();
            services.AddSingleton(
                new MongoClient("mongodb://127.0.0.1:1").GetDatabase("lari_registration_only"));
            if (durableFirst)
            {
                services.AddLariMongoRagPolicyStore();
                services.AddLariInMemoryMemoryDefaults();
            }
            else
            {
                services.AddLariInMemoryMemoryDefaults();
                services.AddLariMongoRagPolicyStore();
            }

            using var provider = services.BuildServiceProvider();

            Assert.IsType<MongoRagPolicyStore>(provider.GetRequiredService<IRagPolicyStore>());
        }
    }
}
