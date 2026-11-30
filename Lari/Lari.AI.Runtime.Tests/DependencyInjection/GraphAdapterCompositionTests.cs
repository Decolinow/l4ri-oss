using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Graph.Neo4j.DependencyInjection;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.Extensions.DependencyInjection;
using Neo4j.Driver;
using Xunit;

namespace Lari.AI.Runtime.Tests.DependencyInjection;

public sealed class GraphAdapterCompositionTests
{
    [Fact]
    public void Neo4jAdapterCanLeaveTheGenericRuntimeGraphHandleAsDefault()
    {
        var services = new ServiceCollection();
        services.AddLariNeo4jMemory(
            uri: "bolt://neo4j.internal:7687",
            registerDefaultGraphStoreHandle: false);
        services.AddLariInMemoryMemoryDefaults();
        services.AddLariRetrievalRuntimeServices();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IDriver));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IGraphStoreFactory));
        Assert.Equal(2, services.Count(descriptor => descriptor.ServiceType == typeof(IMemoryBackend)));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IGraphStoreHandle));

        using var provider = services.BuildServiceProvider();
        Assert.IsType<DefaultGraphStoreHandle>(provider.GetRequiredService<IGraphStoreHandle>());
    }
}
