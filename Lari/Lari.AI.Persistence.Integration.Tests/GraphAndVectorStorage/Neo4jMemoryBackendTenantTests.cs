using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Graph.Neo4j;
using Lari.AI.Graph.Neo4j.Storage;
using Neo4j.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The memory tier keys a memory by tenant and id (a constraint and an index back it), and it writes to the cluster the tenant's graph
/// storage binding resolves rather than to the host default. Skips without a reachable Neo4j.
/// </summary>
public sealed class Neo4jMemoryBackendTenantTests : IAsyncLifetime
{
    private readonly string _marker = IntegrationInfrastructure.UniqueDatabaseName("tenantkey");
    private IDriver? _driver;

    public async ValueTask InitializeAsync() => _driver = await IntegrationInfrastructure.TryConnectNeo4jAsync();

    public async ValueTask DisposeAsync()
    {
        if (_driver is null)
        {
            return;
        }

        await using (var session = _driver.AsyncSession())
        {
            await session.ExecuteWriteAsync(async tx =>
            {
                await tx.RunAsync("MATCH (n) WHERE n.tenantId STARTS WITH $marker DETACH DELETE n", new { marker = _marker });
                return true;
            });
        }

        await _driver.DisposeAsync();
    }

    private static UserMemory Memory(string tenant, string user, string id, string content)
        => new(id, content, tenant, user, "session-1", "run-1", "fact", 3, "test", DateTimeOffset.UtcNow);

    [Fact]
    public async Task TheSameMemoryIdInTwoTenants_IsTwoMemories()
    {
        if (_driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var backend = new Neo4jMemoryBackend(_driver);
        var ct = TestContext.Current.CancellationToken;
        var a = _marker + "-a";
        var b = _marker + "-b";

        await backend.SaveAsync(Memory(a, "user-1", "shared-id", "Prefers short answers."), ct);
        await backend.SaveAsync(Memory(b, "user-2", "shared-id", "Prefers long answers."), ct);

        Assert.Contains(await backend.SearchAsync(a, "user-1", "short answers", null, 5, ct), result => result.Id == "shared-id");
        Assert.Contains(await backend.SearchAsync(b, "user-2", "long answers", null, 5, ct), result => result.Id == "shared-id");
        Assert.Empty(await backend.SearchAsync(a, "user-2", "long answers", null, 5, ct));
        Assert.True(await backend.DeleteAsync(a, "user-1", "shared-id", ct));
        Assert.True(await backend.ExistsAsync(b, "user-2", "shared-id", ct));
    }

    [Fact]
    public async Task AnotherUserOfTheSameTenantCannotOverwriteAMemory()
    {
        if (_driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var backend = new Neo4jMemoryBackend(_driver);
        var ct = TestContext.Current.CancellationToken;
        var tenant = _marker + "-c";
        await backend.SaveAsync(Memory(tenant, "user-1", "mine", "Prefers short answers."), ct);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => backend.SaveAsync(Memory(tenant, "user-2", "mine", "Overwritten."), ct));
    }

    [Fact]
    public async Task TheMemoryUniquenessConstraintAndIndexExist()
    {
        if (_driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var backend = new Neo4jMemoryBackend(_driver);
        await backend.SaveAsync(Memory(_marker + "-d", "user-1", "m", "Anything."), TestContext.Current.CancellationToken);

        await using var session = _driver.AsyncSession();
        var constraints = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync("SHOW CONSTRAINTS YIELD name RETURN name");
            return await cursor.ToListAsync(record => record["name"].As<string>());
        });
        var indexes = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync("SHOW INDEXES YIELD name RETURN name");
            return await cursor.ToListAsync(record => record["name"].As<string>());
        });

        Assert.Contains("memory_tenant_id", constraints);
        Assert.Contains("memory_tenant_user", indexes);
    }

    [Fact]
    public async Task TheTierWritesToTheClusterTheTenantResolves()
    {
        if (_driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        // The host-default driver is unusable on purpose: a write that reaches the resolved cluster proves it was not used.
        await using var unusable = GraphDatabase.Driver("bolt://127.0.0.1:1", AuthTokens.None);
        var documents = new Neo4jGraphDocumentStore(_driver);
        var handle = new Neo4jGraphStoreHandle(documents, new EntityGraphRetrievalBackend(_driver, documents, null), _driver);
        var backend = new Neo4jMemoryBackend(unusable, new FixedResolver(handle));
        var tenant = _marker + "-e";
        var ct = TestContext.Current.CancellationToken;

        await backend.SaveAsync(Memory(tenant, "user-1", "routed", "Prefers short answers."), ct);

        Assert.True(await backend.ExistsAsync(tenant, "user-1", "routed", ct));
    }

    private sealed class FixedResolver(IGraphStoreHandle handle) : IGraphStoreResolver
    {
        public ValueTask<IGraphStoreHandle> ResolveAsync(string tenantId, string capability, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(handle);
    }
}
