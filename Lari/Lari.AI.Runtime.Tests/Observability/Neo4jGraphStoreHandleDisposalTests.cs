using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Graph.Neo4j;
using Moq;
using Neo4j.Driver;
using Xunit;

namespace Lari.AI.Runtime.Tests.Observability;

/// <summary>The Neo4j handle owns its driver and is disposable through the standard interface, so a container or <c>await using</c> closes it.</summary>
public sealed class Neo4jGraphStoreHandleDisposalTests
{
    [Fact]
    public async Task TheHandleIsAsyncDisposable_AndDisposingItDisposesTheDriver()
    {
        var driver = new Mock<IDriver>();
        var handle = new Neo4jGraphStoreHandle(
            Mock.Of<IGraphDocumentStore>(), Mock.Of<IGraphRetrievalBackend>(), driver.Object);

        Assert.IsAssignableFrom<IAsyncDisposable>(handle);
        await using (handle)
        {
        }

        driver.Verify(d => d.DisposeAsync(), Times.Once);
    }
}
