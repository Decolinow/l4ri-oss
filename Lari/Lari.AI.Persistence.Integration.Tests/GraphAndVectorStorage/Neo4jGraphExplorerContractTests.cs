using Lari.AI.ContractTests.Retrieval;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Graph.Neo4j.Storage;
using Neo4j.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="GraphExplorerContractTests"/> suite against a real Neo4j instance (skipped without one).</summary>
public sealed class Neo4jGraphExplorerContractTests : GraphExplorerContractTests
{
    private IDriver? _driver;

    protected override async Task<(IGraphDocumentStore Store, IGraphExplorer Explorer)?> CreateAsync()
    {
        _driver = await IntegrationInfrastructure.TryConnectNeo4jAsync();
        if (_driver is null) return null;
        var store = new Neo4jGraphDocumentStore(_driver);
        return (store, store);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_driver is null) return;
        await using (var session = _driver.AsyncSession())
        {
            await session.ExecuteWriteAsync(async tx =>
            {
                await tx.RunAsync("MATCH (n) WHERE n.tenantId CONTAINS $marker DETACH DELETE n", new { marker = RunMarker });
                return true;
            });
        }

        await _driver.DisposeAsync();
    }
}
