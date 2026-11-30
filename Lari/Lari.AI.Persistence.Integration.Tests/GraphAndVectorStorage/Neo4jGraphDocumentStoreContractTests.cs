using Lari.AI.ContractTests.Retrieval;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Graph.Neo4j.Storage;
using Neo4j.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="GraphDocumentStoreContractTests"/> suite against a real Neo4j instance.</summary>
public sealed class Neo4jGraphDocumentStoreContractTests : GraphDocumentStoreContractTests
{
    private IDriver? _driver;

    protected override async Task<IGraphDocumentStore?> CreateStoreAsync()
    {
        _driver = await IntegrationInfrastructure.TryConnectNeo4jAsync();
        return _driver is null ? null : new Neo4jGraphDocumentStore(_driver);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_driver is null) return;
        await using (var session = _driver.AsyncSession())
        {
            await session.ExecuteWriteAsync(async tx =>
            {
                await tx.RunAsync(
                    "MATCH (n) WHERE n.tenantId CONTAINS $marker DETACH DELETE n",
                    new { marker = RunMarker });
                return true;
            });
        }

        await _driver.DisposeAsync();
    }
}
