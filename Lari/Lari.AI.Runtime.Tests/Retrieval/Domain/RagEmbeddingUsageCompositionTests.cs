using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Documents;
using Lari.AI.VectorStorage.InMemory.DependencyInjection;
using Lari.AI.VectorStorage.InMemory.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// Composes the host the way <c>Lari.AI.Api</c> does (stores, billing, document, retrieval and tenant-aware provider services)
/// and drives the management service: the embedding usage of an ingest and of a search must reach the usage ledger.
/// </summary>
public sealed class RagEmbeddingUsageCompositionTests
{
    private const string Tenant = "tenant-a";

    [Fact]
    public async Task IngestAndSearch_ThroughTheHostComposition_RecordEmbeddingUsageInTheLedger()
    {
        var generator = new UsageReportingGenerator();
        using var provider = BuildHost(generator);
        var management = provider.GetRequiredService<IRagManagementService>();
        var ledger = provider.GetRequiredService<IEmbeddingUsageStore>();
        await provider.GetRequiredService<Lari.AI.Core.Modules.Ports.IModuleEnablementStore>().UpsertAsync(
            new Lari.AI.Core.Modules.Domain.ModuleEnablementRecord(Tenant, "in-memory-vector", true, DateTimeOffset.UtcNow, "test"),
            TestContext.Current.CancellationToken);

        var collection = await management.CreateCollectionAsync(
            Tenant,
            new SaveRagCollectionCommand("Policies", null, 2),
            cancellationToken: TestContext.Current.CancellationToken);
        await management.AddDocumentAsync(
            collection.Id,
            Tenant,
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.md", "text/markdown", "Refunds are possible within thirty days."),
            cancellationToken: TestContext.Current.CancellationToken);
        await management.SearchAsync(
            collection.Id,
            Tenant,
            "refund",
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = await ledger.ListAsync(Tenant, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(rows, row => row.Purpose == EmbeddingUsagePurpose.RagIngest && row.Tokens == 7);
        Assert.Contains(rows, row => row.Purpose == EmbeddingUsagePurpose.RagSearch && row.Tokens == 7);
    }

    [Fact]
    public async Task MemorySaveAndSearch_ThroughTheHostComposition_RecordMemoryPurposesNotRagPurposes()
    {
        var generator = new UsageReportingGenerator(1536);
        using var provider = BuildHost(generator);
        var ledger = provider.GetRequiredService<IEmbeddingUsageStore>();
        await provider.GetRequiredService<Lari.AI.Core.Modules.Ports.IModuleEnablementStore>().UpsertAsync(
            new Lari.AI.Core.Modules.Domain.ModuleEnablementRecord(Tenant, "in-memory-vector", true, DateTimeOffset.UtcNow, "test"),
            TestContext.Current.CancellationToken);
        var backend = provider.GetServices<Lari.AI.Core.Memory.Ports.IMemoryBackend>()
            .OfType<Lari.AI.Runtime.Memory.Application.VectorMemoryBackend>().Single();

        await backend.SaveAsync(
            new Lari.AI.Core.Memory.Domain.UserMemory(
                "mem-1", "The user plays guitar.", Tenant, "user-1", "session-1", "run-1", "general", 3, "test", DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);
        await backend.SearchAsync(Tenant, "user-1", "guitar", null, 5, TestContext.Current.CancellationToken);

        var rows = await ledger.ListAsync(Tenant, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(rows, row => row.Purpose == EmbeddingUsagePurpose.MemoryWrite && row.Tokens == 7);
        Assert.Contains(rows, row => row.Purpose == EmbeddingUsagePurpose.MemorySearch && row.Tokens == 7);
        Assert.DoesNotContain(rows, row => row.Purpose is EmbeddingUsagePurpose.RagIngest or EmbeddingUsagePurpose.RagSearch);
    }

    [Fact]
    public async Task ADefaultRagService_RecordsRagPurposesUnlessToldOtherwise()
    {
        var generator = new UsageReportingGenerator();
        using var provider = BuildHost(generator);
        var ledger = provider.GetRequiredService<IEmbeddingUsageStore>();
        var tracker = provider.GetRequiredService<IEmbeddingUsageTracker>();
        var store = provider.GetRequiredService<IVectorStore>();
        await store.CreateCollectionAsync("c", 2, cancellationToken: TestContext.Current.CancellationToken);

        var defaults = new Lari.AI.Runtime.Retrieval.Application.DefaultRagService(store, generator, tracker, Tenant);
        await defaults.IngestAsync("c", [new RagDocument("1", "text", new Dictionary<string, object>())], TestContext.Current.CancellationToken);
        await defaults.SearchAsync("c", "text", 3, TestContext.Current.CancellationToken);

        var rows = await ledger.ListAsync(Tenant, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(rows, row => row.Purpose == EmbeddingUsagePurpose.RagIngest);
        Assert.Contains(rows, row => row.Purpose == EmbeddingUsagePurpose.RagSearch);
        Assert.DoesNotContain(rows, row => row.Purpose is EmbeddingUsagePurpose.MemoryWrite or EmbeddingUsagePurpose.MemorySearch);
    }

    private static ServiceProvider BuildHost(IEmbeddingGenerator<string, Embedding<float>> generator)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["LARI_ENCRYPTION_KEY"] = new string('k', 40) })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddSingleton<Lari.AI.Core.Modules.Ports.IModuleRegistry, Lari.AI.Runtime.Modules.Infrastructure.InMemory.InMemoryModuleRegistry>();
        services.AddLariInMemoryCorePersistenceStores();
        services.AddLariInMemoryRagCatalogStore();
        services.AddLariInMemoryRuntimeStores();
        services.AddLariInMemoryMemoryDefaults();
        services.AddLariCoreBillingServices(configuration);
        services.AddLariCoreSecretServices();
        services.AddLariDocumentServices();
        services.AddLariCoreMemoryRetrievalServices(configuration);
        services.AddLariInMemoryVectorStore();
        services.AddSingleton<IVectorStore>(p => p.GetRequiredService<InMemoryVectorStore>());
        services.AddSingleton(generator);
        services.AddLariTenantAwareProviderServices();
        return services.BuildServiceProvider();
    }

    private sealed class UsageReportingGenerator(int dimensions = 2) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public EmbeddingGeneratorMetadata Metadata => new("fake");

        private float[] Vector()
        {
            var vector = new float[dimensions];
            vector[0] = 1f;
            return vector;
        }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(_ => new Embedding<float>(Vector()) { ModelId = "fake-embed" }).ToList())
            {
                Usage = new UsageDetails { InputTokenCount = 7, TotalTokenCount = 7 }
            });

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(EmbeddingGeneratorMetadata) ? Metadata : null;

        public void Dispose() { }
    }
}
