using Lari.AI.ContractTests;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Graph.Neo4j.Storage;
using Neo4j.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="MemoryGraphStoreContractTests"/> suite against a real Neo4j instance (skipped without one).</summary>
public sealed class Neo4jMemoryGraphStoreContractTests : MemoryGraphStoreContractTests
{
    private IDriver? _driver;

    protected override async Task<(IMemoryGraphStore Store, IMemoryGraphRecordSource Records)?> CreateAsync()
    {
        _driver = await IntegrationInfrastructure.TryConnectNeo4jAsync();
        if (_driver is null)
        {
            return null;
        }

        var store = new Neo4jMemoryGraphStore(_driver);
        return (store, store);
    }

    protected override async ValueTask DisposeStoresAsync()
    {
        if (_driver is null)
        {
            return;
        }

        await using (var session = _driver.AsyncSession())
        {
            await session.ExecuteWriteAsync(async tx =>
            {
                // Every tenant of this suite starts with "mg-".
                await tx.RunAsync("MATCH (n) WHERE (n:MgMemory OR n:MgEntity) AND n.tenantId STARTS WITH 'mg-' DETACH DELETE n");
                return true;
            });
        }

        await _driver.DisposeAsync();
    }
}
