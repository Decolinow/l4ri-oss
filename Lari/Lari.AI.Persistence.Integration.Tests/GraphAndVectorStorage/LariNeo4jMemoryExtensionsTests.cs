using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Graph.Neo4j;
using Lari.AI.Graph.Neo4j.DependencyInjection;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.Extensions.DependencyInjection;
using Neo4j.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Phase 6.4 (the distribution contract §6.4):
/// <c>AddLariNeo4jMemory</c>'s optional <c>name</c> parameter registers additional,
/// independently-scaled Neo4j clusters as named modules while the unnamed
/// (canonical <c>"neo4j"</c>) registration keeps today's single-instance behavior.
/// The end-to-end case resolves two named registrations through
/// <see cref="TenantAwareGraphStoreResolver"/> against a real Neo4j instance and
/// skips (rather than fails) when Neo4j isn't reachable — same pattern as
/// <see cref="Neo4jGraphStoreFactoryResolverTests"/>.
/// </summary>
public sealed class LariNeo4jMemoryExtensionsTests : IAsyncLifetime
{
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
    public void AddLariNeo4jMemory_DefaultName_PreservesCanonicalSingleInstanceBehavior()
    {
        var services = new ServiceCollection();
        services.AddLariNeo4jMemory(uri: "bolt://neo4j.invalid:7687", user: "neo4j", password: "pw");

        using var provider = services.BuildServiceProvider();

        // Canonical instance keeps the eager graph tier + default handle the
        // resolver falls back to when nothing is bound, plus exactly one
        // descriptor and one factory for the "neo4j" module.
        Assert.NotNull(provider.GetService<IMemoryBackend>());
        Assert.NotNull(provider.GetService<IQueryLogStore>());
        Assert.NotNull(provider.GetService<IKeywordRetrievalBackend>());
        Assert.NotNull(provider.GetService<IGraphStoreHandle>());
        var factory = Assert.IsAssignableFrom<IGraphStoreFactory>(provider.GetService<IGraphStoreFactory>());
        Assert.Equal("neo4j", factory.ModuleName);

        var descriptor = Assert.Single(provider.GetServices<ModuleDescriptor>());
        Assert.Equal("neo4j", descriptor.Name);
        Assert.Equal(ModuleCategory.GraphStorage, descriptor.Category);
        Assert.Equal("Neo4j", descriptor.DisplayName);
        // Canonical declared defaults stay static regardless of the wired args.
        Assert.Equal("bolt://neo4j.invalid:7687", Assert.Single(descriptor.Parameters, p => p.Name == "Uri").DefaultValue);
        Assert.Null(Assert.Single(descriptor.Parameters, p => p.Name == "Password").DefaultValue);
    }

    [Fact]
    public void AddLariNeo4jMemory_NamedRegistrations_RegisterIndependentFactoriesAndDescriptors()
    {
        var services = new ServiceCollection();
        services.AddLariNeo4jMemory(uri: "bolt://neo4j-rag:7687", user: "neo4j", password: "pw-rag", name: "neo4j-rag");
        services.AddLariNeo4jMemory(uri: "bolt://neo4j-memory:7687", user: "neo4j", password: "pw-memory", name: "neo4j-memory");

        using var provider = services.BuildServiceProvider();

        // Named-only registrations must NOT claim the eager graph tier or the
        // default handle — they are pure factory/descriptor registrations.
        Assert.Null(provider.GetService<IMemoryBackend>());
        Assert.Null(provider.GetService<IQueryLogStore>());
        Assert.Null(provider.GetService<IKeywordRetrievalBackend>());
        Assert.Null(provider.GetService<IGraphStoreHandle>());

        var factories = provider.GetServices<IGraphStoreFactory>()
            .OrderBy(factory => factory.ModuleName, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(2, factories.Length);
        Assert.Equal(new[] { "neo4j-memory", "neo4j-rag" }, factories.Select(factory => factory.ModuleName));

        var descriptors = provider.GetServices<ModuleDescriptor>()
            .OrderBy(descriptor => descriptor.Name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(2, descriptors.Length);
        Assert.Equal(new[] { "neo4j-memory", "neo4j-rag" }, descriptors.Select(descriptor => descriptor.Name));
        Assert.All(descriptors, descriptor => Assert.Equal(ModuleCategory.GraphStorage, descriptor.Category));

        // Named descriptors expose non-secret connection defaults. Credentials
        // are wired into the factory but must never be returned as defaults.
        var rag = Assert.Single(descriptors, descriptor => descriptor.Name == "neo4j-rag");
        Assert.Equal("bolt://neo4j-rag:7687", Assert.Single(rag.Parameters, p => p.Name == "Uri").DefaultValue);
        Assert.Null(Assert.Single(rag.Parameters, p => p.Name == "Password").DefaultValue);
        var memory = Assert.Single(descriptors, descriptor => descriptor.Name == "neo4j-memory");
        Assert.Equal("bolt://neo4j-memory:7687", Assert.Single(memory.Parameters, p => p.Name == "Uri").DefaultValue);
        Assert.Null(Assert.Single(memory.Parameters, p => p.Name == "Password").DefaultValue);
    }

    [Fact]
    public void AddLariNeo4jMemory_ExplicitNeo4jName_IsTreatedAsCanonical()
    {
        var services = new ServiceCollection();
        services.AddLariNeo4jMemory(name: "neo4j");

        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetService<IMemoryBackend>());
        Assert.NotNull(provider.GetService<IGraphStoreHandle>());
        Assert.Equal("neo4j", Assert.Single(provider.GetServices<IGraphStoreFactory>()).ModuleName);
        Assert.Single(provider.GetServices<ModuleDescriptor>());
    }

    [Fact]
    public async Task NamedRegistrations_ResolveCapabilityScopedInstances_AgainstRealNeo4j()
    {
        if (_cleanupDriver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var services = new ServiceCollection();
        services.AddLariNeo4jMemory(
            uri: IntegrationInfrastructure.Neo4jUri,
            user: "neo4j",
            password: IntegrationInfrastructure.Neo4jPassword,
            name: "neo4j-rag");
        services.AddLariNeo4jMemory(
            uri: IntegrationInfrastructure.Neo4jUri,
            user: "neo4j",
            password: IntegrationInfrastructure.Neo4jPassword,
            name: "neo4j-memory");

        using var provider = services.BuildServiceProvider();

        var moduleRegistry = new InMemoryModuleRegistry(provider.GetServices<ModuleDescriptor>());
        var resolver = new TenantAwareGraphStoreResolver(
            defaultStore: CreateInMemoryDefault(),
            activeGraphStoreProvider: new CapabilityToNamedInstanceProvider(),
            factories: provider.GetServices<IGraphStoreFactory>(),
            moduleRegistry: moduleRegistry);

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
}
