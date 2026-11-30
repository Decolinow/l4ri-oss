using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Graph.Neo4j;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Microsoft.Extensions.Configuration;
using Neo4j.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Phase 6.2 (the distribution contract §3.2):
/// end-to-end capability-scoped graph-store resolution against a real Neo4j
/// instance. Two named instances ("neo4j-rag", "neo4j-memory") are registered as
/// distinct factories; the same tenant resolves each via a different capability
/// and gets two independent <see cref="Neo4jGraphStoreHandle"/>s, each owning its
/// own driver. Skips (rather than fails) when Neo4j isn't reachable, same
/// pattern as <see cref="Neo4jGraphDocumentStoreTests"/>.
/// </summary>
public sealed class Neo4jGraphStoreFactoryResolverTests : IAsyncLifetime
{
    private static string Sealed(AesEncryptionService encryption, string plainText)
    {
        var (encryptedValue, iv) = encryption.Encrypt(plainText);
        return iv + "." + encryptedValue;
    }

    private readonly string _tenantId = IntegrationInfrastructure.UniqueDatabaseName("tenant");
    private readonly string _otherTenantId = IntegrationInfrastructure.UniqueDatabaseName("tenant");
    private IDriver? _cleanupDriver;
    private Neo4jGraphStoreHandle? _ragHandle;
    private Neo4jGraphStoreHandle? _memoryHandle;

    public async ValueTask InitializeAsync()
    {
        _cleanupDriver = await IntegrationInfrastructure.TryConnectNeo4jAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_cleanupDriver is not null)
        {
            await using var session = _cleanupDriver.AsyncSession();
            await session.ExecuteWriteAsync(async tx =>
            {
                await tx.RunAsync(
                    "MATCH (d:Document) WHERE d.tenantId IN [$tenantA, $tenantB] DETACH DELETE d",
                    new { tenantA = _tenantId, tenantB = _otherTenantId });
                return true;
            });
            await _cleanupDriver.DisposeAsync();
        }

        if (_ragHandle is not null)
        {
            await _ragHandle.DisposeAsync();
        }

        if (_memoryHandle is not null)
        {
            await _memoryHandle.DisposeAsync();
        }
    }

    [Fact]
    public async Task ResolveAsync_CapabilityScopedInstances_IndexIntoIndependentTenantNamespaces()
    {
        if (_cleanupDriver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var configStore = new InMemoryModuleConfigStore();
        var encryption = new AesEncryptionService(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LARI_ENCRYPTION_KEY"] = "integration-test-encryption-key-with-enough-entropy"
            })
            .Build());
        var now = DateTimeOffset.UtcNow;
        await configStore.UpsertAsync(new ModuleConfigValue(
            _tenantId, "neo4j-rag", "Uri", IntegrationInfrastructure.Neo4jUri, IsSecret: false, now, "test"), cancellationToken: TestContext.Current.CancellationToken);
        await configStore.UpsertAsync(new ModuleConfigValue(
            _tenantId, "neo4j-rag", "User", "neo4j", IsSecret: false, now, "test"), cancellationToken: TestContext.Current.CancellationToken);
        await configStore.UpsertAsync(new ModuleConfigValue(
            _tenantId, "neo4j-rag", "Password", Sealed(encryption, IntegrationInfrastructure.Neo4jPassword), IsSecret: true, now, "test"), cancellationToken: TestContext.Current.CancellationToken);
        await configStore.UpsertAsync(new ModuleConfigValue(
            _tenantId, "neo4j-memory", "Uri", IntegrationInfrastructure.Neo4jUri, IsSecret: false, now, "test"), cancellationToken: TestContext.Current.CancellationToken);
        await configStore.UpsertAsync(new ModuleConfigValue(
            _tenantId, "neo4j-memory", "User", "neo4j", IsSecret: false, now, "test"), cancellationToken: TestContext.Current.CancellationToken);
        await configStore.UpsertAsync(new ModuleConfigValue(
            _tenantId, "neo4j-memory", "Password", Sealed(encryption, IntegrationInfrastructure.Neo4jPassword), IsSecret: true, now, "test"), cancellationToken: TestContext.Current.CancellationToken);

        var neo4jFactory = new Neo4jGraphStoreFactory();
        var resolver = new TenantAwareGraphStoreResolver(
            defaultStore: CreateInMemoryDefault(),
            activeGraphStoreProvider: new CapabilityToNamedInstanceProvider(),
            factories:
            [
                new NamedNeo4jFactory("neo4j-rag", neo4jFactory),
                new NamedNeo4jFactory("neo4j-memory", neo4jFactory)
            ],
            configStore,
            encryption);

        var retrievalHandle = await resolver.ResolveAsync(_tenantId, "retrieval", TestContext.Current.CancellationToken);
        var memoryHandle = await resolver.ResolveAsync(_tenantId, "memory", TestContext.Current.CancellationToken);
        var retrievalCached = await resolver.ResolveAsync(_tenantId, "retrieval", TestContext.Current.CancellationToken);

        Assert.IsType<Neo4jGraphStoreHandle>(retrievalHandle);
        Assert.IsType<Neo4jGraphStoreHandle>(memoryHandle);
        Assert.NotSame(retrievalHandle, memoryHandle);
        Assert.Same(retrievalHandle, retrievalCached);

        _ragHandle = Assert.IsType<Neo4jGraphStoreHandle>(retrievalHandle);
        _memoryHandle = Assert.IsType<Neo4jGraphStoreHandle>(memoryHandle);

        await _ragHandle.DocumentStore.IndexDocumentAsync(
            CreateDocument(_tenantId, "rag-doc.md"), cancellationToken: TestContext.Current.CancellationToken);
        await _memoryHandle.DocumentStore.IndexDocumentAsync(
            CreateDocument(_otherTenantId, "memory-doc.md"), cancellationToken: TestContext.Current.CancellationToken);

        await using var session = _cleanupDriver.AsyncSession();
        var documents = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (d:Document)
                WHERE d.tenantId IN [$tenantA, $tenantB]
                RETURN d.tenantId AS tenantId, count(DISTINCT d) AS documents
                """,
                new { tenantA = _tenantId, tenantB = _otherTenantId });
            return await cursor.ToListAsync();
        });

        Assert.Equal(2, documents.Count);
        Assert.Contains(documents, r => r["tenantId"].As<string>() == _tenantId && r["documents"].As<int>() == 1);
        Assert.Contains(documents, r => r["tenantId"].As<string>() == _otherTenantId && r["documents"].As<int>() == 1);
    }

    private static IGraphStoreHandle CreateInMemoryDefault()
        => new DefaultGraphStoreHandle(new InMemoryGraphDocumentStore(), new GraphRetrievalBackend(new InMemoryGraphDocumentStore()));

    private static GraphDocument CreateDocument(string tenantId, string fileName)
    {
        var id = Guid.CreateVersion7();
        return new GraphDocument(
            id,
            tenantId,
            "Capability-bound policy",
            fileName,
            [
                new GraphChunk($"{id}-0", 0, "A document bound to one graph namespace.", "Policies", "paragraph")
            ]);
    }

    private sealed class CapabilityToNamedInstanceProvider : IActiveGraphStoreProvider
    {
        public ValueTask<string?> GetActiveGraphStoreAsync(
            string tenantId, string capability, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<string?>(capability == "memory" ? "neo4j-memory" : "neo4j-rag");
    }

    private sealed class NamedNeo4jFactory(string moduleName, Neo4jGraphStoreFactory inner) : IGraphStoreFactory
    {
        public string ModuleName => moduleName;

        public IGraphStoreHandle CreateStore(string moduleName, IReadOnlyDictionary<string, string> config)
            => inner.CreateStore(moduleName, config);
    }
}
