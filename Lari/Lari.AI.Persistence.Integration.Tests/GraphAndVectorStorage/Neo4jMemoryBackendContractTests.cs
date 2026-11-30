using Lari.AI.ContractTests.Memory;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Graph.Neo4j.Storage;
using Neo4j.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="MemoryBackendContractTests"/> suite against a real Neo4j instance.</summary>
public sealed class Neo4jMemoryBackendContractTests : MemoryBackendContractTests
{
    private IDriver? _driver;

    protected override async Task<IMemoryBackend?> CreateBackendAsync()
    {
        _driver = await IntegrationInfrastructure.TryConnectNeo4jAsync();
        return _driver is null ? null : new Neo4jMemoryBackend(_driver);
    }

    protected override async ValueTask DisposeBackendAsync()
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
