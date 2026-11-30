using Lari.AI.ContractTests.Retrieval;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Graph.Neo4j.Storage;
using Neo4j.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="KeywordRetrievalBackendContractTests"/> suite against a real Neo4j instance.</summary>
public sealed class Neo4jKeywordRetrievalBackendContractTests : KeywordRetrievalBackendContractTests
{
    private IDriver? _driver;

    protected override bool ExpectedDurable => true;

    protected override async Task<IKeywordRetrievalBackend?> CreateBackendAsync()
    {
        _driver = await IntegrationInfrastructure.TryConnectNeo4jAsync();
        return _driver is null ? null : new Neo4jKeywordRetrievalBackend(_driver);
    }

    protected override async ValueTask DisposeBackendAsync(IReadOnlyList<string> collectionNames)
    {
        if (_driver is null) return;
        await using (var session = _driver.AsyncSession())
        {
            await session.ExecuteWriteAsync(async tx =>
            {
                await tx.RunAsync(
                    "MATCH (k:KeywordChunk) WHERE k.collectionName IN $names DETACH DELETE k",
                    new { names = collectionNames.ToList() });
                return true;
            });
        }

        await _driver.DisposeAsync();
    }
}
