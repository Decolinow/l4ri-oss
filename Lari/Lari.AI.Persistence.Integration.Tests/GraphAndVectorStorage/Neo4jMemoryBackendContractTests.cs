using Lari.AI.ContractTests.Memory;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Graph.Neo4j.Storage;
using Neo4j.Driver;
using Xunit;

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

    [Fact]
    public async Task ThePrivateNeighbourOfASharedMemory_DoesNotBringItsReferencedChunk()
    {
        var backend = await CreateBackendAsync();
        Assert.SkipUnless(backend is not null, "Neo4j is not available in this environment.");
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"tenant-{RunMarker}-chunk";
        await using (var session = _driver!.AsyncSession())
        {
            var cursor = await session.RunAsync(
                "CREATE (:Chunk {id: $id, tenantId: $tenant, content: 'the private figure', documentId: 'd', chunkIndex: 0})",
                new { id = $"{RunMarker}-chunk", tenant });
            await cursor.ConsumeAsync();
        }

        var shared = new UserMemory($"{RunMarker}-s", "zephyr basalt", tenant, "u", "s1", "run", "fact", 3, "why", DateTimeOffset.UtcNow);
        await backend!.SaveAsync(shared, ct);
        await backend.SaveAsync(
            shared with { Id = $"{RunMarker}-p", Content = "quartz", AgentScope = "agent-a", References = [$"{RunMarker}-chunk"] }, ct);

        var other = Assert.Single(await backend.SearchVisibleAsync(tenant, "u", "zephyr", null, 5, "agent-b", ct));
        var own = Assert.Single(await backend.SearchVisibleAsync(tenant, "u", "zephyr", null, 5, "agent-a", ct));

        Assert.Empty(other.ReferencedChunks!);
        Assert.Single(own.ReferencedChunks!);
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
