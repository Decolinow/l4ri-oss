using Lari.AI.ContractTests;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Graph.Neo4j.Storage;
using Neo4j.Driver;
using Xunit;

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

    [Fact]
    public async Task ALaterExtractionUpdatesTheNameAndTypeOfTheEntityNode()
    {
        var driver = await IntegrationInfrastructure.TryConnectNeo4jAsync();
        await using var _ = driver!;
        var store = new Neo4jMemoryGraphStore(driver!);
        var tenant = NewTenant();
        var ct = TestContext.Current.CancellationToken;
        MemoryGraphWrite Write(string name, string type) => new(
            tenant, "u1",
            new MemoryGraphMemoryNode("m1", "fact", 3, DateTimeOffset.UtcNow, null, null, "s1", "r1", [], "text", "hash", "done"),
            [new ExtractedEntity("ent-1", name, type, "key", [], new Evidence(name, 0, name.Length, GroundingKind.Exact), 0.9)],
            [], "mg-ext/test", DateTimeOffset.UtcNow);

        await store.ReplaceMemoryGraphAsync(Write("acme", "other"), ct);
        await store.ReplaceMemoryGraphAsync(Write("Acme Ltd", "organization"), ct);

        await using var session = driver!.AsyncSession();
        var cursor = await session.RunAsync("MATCH (e:MgEntity {tenantId: $t}) RETURN e.name AS name, e.type AS type", new { t = tenant });
        var node = await cursor.SingleAsync(ct);
        Assert.Equal(("Acme Ltd", "organization"), (node["name"].As<string>(), node["type"].As<string>()));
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
