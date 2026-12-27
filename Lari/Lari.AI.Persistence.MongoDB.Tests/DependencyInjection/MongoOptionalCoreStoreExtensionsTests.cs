using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Persistence.MongoDB.Auditing;
using Lari.AI.Persistence.MongoDB.DependencyInjection;
using Lari.AI.Persistence.MongoDB.Migrations;
using Lari.AI.Persistence.MongoDB.Modules;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests.DependencyInjection;

public sealed class MongoOptionalCoreStoreExtensionsTests
{
    [Fact]
    public void RegistersSecurityAuditStoreAndMigration()
    {
        var services = new ServiceCollection();

        services.AddLariMongoSecurityAuditStore();

        AssertStoreRegistration<ISecurityAuditStore, MongoSecurityAuditStore>(services);
    }

    [Fact]
    public void RegistersModuleEnablementStoreAndMigration()
    {
        var services = new ServiceCollection();

        services.AddLariMongoModuleEnablementStore();

        AssertStoreRegistration<IModuleEnablementStore, MongoModuleEnablementStore>(services);
    }

    [Fact]
    public void RegistersStoragePreferenceStoreAndMigration()
    {
        var services = new ServiceCollection();

        services.AddLariMongoStoragePreferenceStore();

        AssertStoreRegistration<IStoragePreferenceStore, MongoStoragePreferenceStore>(services);
    }

    [Fact]
    public void RegistersUserMediaRecordStoreAndMigration()
    {
        var services = new ServiceCollection();

        services.AddLariMongoUserMediaRecordStore();

        AssertStoreRegistration<Lari.AI.Core.UserMedia.Ports.IUserMediaRecordStore, Lari.AI.Persistence.MongoDB.UserMedia.MongoUserMediaRecordStore>(services);
    }

    private static void AssertStoreRegistration<TService, TImplementation>(IServiceCollection services)
        where TService : class
        where TImplementation : class, TService, IMongoCollectionMigration
    {
        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(TImplementation)
            && descriptor.ImplementationType == typeof(TImplementation));
        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(TService)
            && descriptor.ImplementationFactory is not null);
        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(IMongoCollectionMigration)
            && descriptor.ImplementationFactory is not null);
    }
}
