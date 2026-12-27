using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Documents;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Reflection;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

public sealed class RagManagementTests
{
    [Fact]
    public async Task InMemoryCatalog_IsolatesCollectionsAndDocumentsByTenant()
    {
        var store = new InMemoryRagCatalogStore();
        var collection = Collection("tenant-a");
        var document = Document(collection, "tenant-a");
        await store.UpsertCollectionAsync(collection, cancellationToken: TestContext.Current.CancellationToken);
        await store.UpsertDocumentAsync(document, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(await store.ListCollectionsAsync("tenant-a", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await store.ListCollectionsAsync("tenant-b", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await store.ListDocumentsAsync(collection.Id, "tenant-a", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await store.ListDocumentsAsync(collection.Id, "tenant-b", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Null(await store.GetDocumentAsync(document.Id, "tenant-b", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ManagementService_IndexesEnrichedMetadataAndTracksChunks()
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var embeddings = new CapturingEmbeddingGenerator();
        var rag = new DefaultRagService(vectors, embeddings);
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            rag,
            new MarkdownAwareChunker(),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 20);
        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Policies", "Company policies", 2), cancellationToken: TestContext.Current.CancellationToken);

        var document = await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand(
                "Refund policy",
                "Rules for customer refunds",
                ["finance", "customer"],
                5,
                "refunds.md",
                "text/markdown",
                "Customers can request a refund within thirty days."), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(RagDocumentStatus.Ready, document.Status);
        Assert.NotEmpty(document.ChunkIds);
        var record = Assert.Single(vectors.Records);
        Assert.Equal("Refund policy", record.Metadata![RagMetadataKeys.Title]);
        Assert.Equal(5, record.Metadata[RagMetadataKeys.Importance]);
        Assert.Contains("finance", record.Metadata[RagMetadataKeys.Tags].ToString());
        Assert.Contains("Title: Refund policy", Assert.Single(embeddings.InputBatches));
        Assert.Contains("Description: Rules for customer refunds", embeddings.InputBatches[0]);
        Assert.Contains("Tags: finance, customer", embeddings.InputBatches[0]);
    }

    [Fact]
    public async Task RagSearch_ReranksMatchingImportantMetadata()
    {
        var vectors = new TestVectorStore
        {
            SearchResults =
            [
                Result("one", 0.80, "Generic note", string.Empty, string.Empty, 1),
                Result("two", 0.78, "Critical refund policy", "Customer refunds", "finance", 5)
            ]
        };
        var rag = new DefaultRagService(
            vectors,
            new CapturingEmbeddingGenerator());

        var results = await rag.SearchAsync(
            "collection",
            "refund policy",
            limit: 2, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("two", results[0].Content);
        Assert.True(results[0].Score > results[1].Score);
        Assert.Equal(8, vectors.LastSearchLimit);
    }

    [Fact]
    public async Task Ingest_FiveThousandDocuments_IssuesBoundedBatches()
    {
        var vectors = new TestVectorStore();
        var embeddings = new CapturingEmbeddingGenerator();
        var rag = new DefaultRagService(vectors, embeddings);
        var documents = Enumerable.Range(0, 5000)
            .Select(index => new RagDocument($"chunk-{index}", $"Paragraph {index}.", null))
            .ToArray();

        await rag.IngestAsync("knowledge", documents, TestContext.Current.CancellationToken);

        Assert.All(embeddings.BatchSizes, size => Assert.InRange(size, 1, 64));
        Assert.Equal(5000, embeddings.BatchSizes.Sum());
        Assert.All(vectors.UpsertSizes, size => Assert.InRange(size, 1, 64));
        Assert.Equal(5000, vectors.UpsertSizes.Sum());
        Assert.Equal(5000, vectors.Records.Count);
        Assert.Equal(
            documents.Select(document => document.Id),
            vectors.Records.Select(record => record.Id));
    }

    [Fact]
    public async Task Ingest_WhenTheThirdBatchFails_ThrowsAndTheCallerCompensates()
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var embeddings = new CapturingEmbeddingGenerator { FailOnCall = 3 };
        var chunks = Enumerable.Range(0, 150)
            .Select(index => new TextChunk($"Paragraph {index}.", 3))
            .ToArray();
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(vectors, embeddings),
            new StubChunker(chunks),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 20);
        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Docs", null, 2),
            cancellationToken: TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Big", null, [], 3, "big.txt", "text/plain", "content"),
            cancellationToken: TestContext.Current.CancellationToken));

        var document = Assert.Single(await catalog.ListDocumentsAsync(
            collection.Id, "tenant-a", TestContext.Current.CancellationToken));
        Assert.Equal(RagDocumentStatus.Failed, document.Status);
        Assert.Equal(128, vectors.Records.Count);
        var filter = Assert.Single(vectors.DeletedFilters);
        Assert.Equal(document.Id.ToString(), filter[RagMetadataKeys.DocumentId]);
    }

    [Fact]
    public async Task DeleteDocument_RemovesEveryVectorChunkAndCatalogEntry()
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var rag = new DefaultRagService(
            vectors,
            new CapturingEmbeddingGenerator());
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            rag,
            new MarkdownAwareChunker(),
            2,
            4);
        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Docs", null, 2), cancellationToken: TestContext.Current.CancellationToken);
        var document = await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand(
                "Long document",
                null,
                [],
                3,
                "long.txt",
                "text/plain",
                "one two three four five six seven eight"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(await service.DeleteDocumentAsync(
            document.Id,
            "tenant-a", cancellationToken: TestContext.Current.CancellationToken));
        var filter = Assert.Single(vectors.DeletedFilters);
        Assert.Equal(document.Id.ToString(), filter[RagMetadataKeys.DocumentId]);
        Assert.Null(await catalog.GetDocumentAsync(
            document.Id,
            "tenant-a", cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Regression test:
    /// previously <c>IActiveVectorStoreProvider</c> was computed but never
    /// consumed, so every tenant always hit the single injected
    /// <see cref="IVectorStore"/> regardless of their active VectorStorage
    /// module. With <see cref="IVectorStoreResolver"/>/<see cref="IRagServiceFactory"/>
    /// supplied, ingest and delete must route through the resolved
    /// tenant-specific store instead.
    /// </summary>
    [Fact]
    public async Task ManagementService_WithVectorStoreResolver_RoutesIngestAndDeleteToResolvedStore()
    {
        var catalog = new InMemoryRagCatalogStore();
        var defaultVectors = new TestVectorStore();
        var tenantVectors = new TestVectorStore();
        var embeddings = new CapturingEmbeddingGenerator();
        var rag = new DefaultRagService(defaultVectors, embeddings);
        var service = new DefaultRagManagementService(
            catalog,
            defaultVectors,
            rag,
            new MarkdownAwareChunker(),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 20,
            vectorStoreResolver: new StubVectorStoreResolver(tenantVectors),
            ragServiceFactory: new DefaultRagServiceFactory(embeddings));

        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Policies", "Company policies", 2), cancellationToken: TestContext.Current.CancellationToken);
        var document = await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand(
                "Refund policy",
                "Rules for customer refunds",
                ["finance"],
                5,
                "refunds.md",
                "text/markdown",
                "Customers can request a refund within thirty days."), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(defaultVectors.Records);
        Assert.Single(tenantVectors.Records);

        Assert.True(await service.DeleteDocumentAsync(document.Id, "tenant-a", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(defaultVectors.DeletedFilters);
        Assert.NotEmpty(tenantVectors.DeletedFilters);
    }

    [Fact]
    public async Task DocumentSearch_FiltersSemanticRetrievalByDocumentAndTenant()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = Collection("tenant-a");
        var document = Document(collection, "tenant-a") with
        {
            Title = "Extensive security policy",
            ChunkIds = [Guid.CreateVersion7().ToString()]
        };
        await catalog.UpsertCollectionAsync(collection, cancellationToken: TestContext.Current.CancellationToken);
        await catalog.UpsertDocumentAsync(document, cancellationToken: TestContext.Current.CancellationToken);
        var vectors = new TestVectorStore
        {
            SearchResults =
            [
                new VectorSearchResult(
                    document.ChunkIds[0],
                    0.91,
                    new Dictionary<string, object>
                    {
                        [RagMetadataKeys.Content] =
                            "Privileged access must be reviewed every quarter.",
                        [RagMetadataKeys.DocumentId] = document.Id.ToString(),
                        [RagMetadataKeys.ChunkIndex] = 17
                    })
            ]
        };
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(
                vectors,
                new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(),
            2,
            20);

        var (foundDocument, results) = await service.SearchDocumentAsync(
            document.Id,
            "tenant-a",
            "privileged access review",
            4, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(document.Id, foundDocument.Id);
        Assert.Single(results);
        Assert.Equal(
            document.Id.ToString(),
            vectors.LastSearchFilter![RagMetadataKeys.DocumentId]);
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.SearchDocumentAsync(
                    document.Id,
                    "tenant-b",
                    "privileged access", cancellationToken: TestContext.Current.CancellationToken)
                .AsTask());
    }

    [Fact]
    public async Task DocumentSearchTool_HidesRuntimeContextAndReturnsPassages()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = Collection("tenant-a");
        var document = Document(collection, "tenant-a") with
        {
            Title = "Operations manual"
        };
        await catalog.UpsertCollectionAsync(collection, cancellationToken: TestContext.Current.CancellationToken);
        await catalog.UpsertDocumentAsync(document, cancellationToken: TestContext.Current.CancellationToken);
        var vectors = new TestVectorStore
        {
            SearchResults =
            [
                new VectorSearchResult(
                    Guid.CreateVersion7().ToString(),
                    0.88,
                    new Dictionary<string, object>
                    {
                        [RagMetadataKeys.Content] = "Rotate the key every 90 days.",
                        [RagMetadataKeys.DocumentId] = document.Id.ToString(),
                        [RagMetadataKeys.ChunkIndex] = 9
                    })
            ]
        };
        var management = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(
                vectors,
                new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(),
            2,
            20);
        // The run's agent is bound to the document's collection, so the access check allows the search.
        var agent = AgentDefinitions.CreateDefault(
            "Operations",
            "Searches the operations manual.",
            knowledgeBases: [collection.VectorStoreName]) with
        { TenantId = "tenant-a" };
        var agents = new InMemoryAgentRegistry();
        agents.Register(agent);
        var runStore = new InMemoryRunStore();
        var run = new AgentRun(
            AgentRunId.Create(),
            agent.Id,
            AgentVersionId.Create(),
            AgentRunState.Running,
            "input",
            "tenant-a",
            DateTimeOffset.UtcNow);
        await runStore.CreateAsync(run, cancellationToken: TestContext.Current.CancellationToken);
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(
            new RagDocumentSearchTool(
                management,
                catalog,
                runStore: runStore,
                knowledgeBases: new DefaultAgentKnowledgeBaseResolver(catalog),
                agents: agents),
            cancellationToken: TestContext.Current.CancellationToken);
        var descriptor = await registry.GetDescriptorAsync("search_document", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(descriptor);
        Assert.Equal(
            ["documentId", "query", "limit", "offset"],
            descriptor.Parameters.Select(parameter => parameter.Name));
        var result = await new ReflectionToolInvoker(registry).InvokeAsync(
            new ToolInvocationContext(
                "call-doc",
                "search_document",
                $$"""{"documentId":"{{document.Id}}","query":"key rotation"}""",
                run.Id,
                "tenant-a"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("Operations manual", result.Response);
        Assert.Contains("Rotate the key every 90 days.", result.Response);
        Assert.Contains("Cite the title of the document", result.Response);
        Assert.DoesNotContain("tenant-a", result.Response);
    }

    [Fact]
    public async Task CreateCollection_PinsEmbeddingModuleAndModel_AndThreadsItToRagServiceFactory()
    {
        var catalog = new InMemoryRagCatalogStore();
        var resolvedStore = new TestVectorStore();
        var resolver = new StubVectorStoreResolver(resolvedStore);
        var factory = new CapturingRagServiceFactory(
            new DefaultRagService(resolvedStore, new CapturingEmbeddingGenerator()));
        var service = CreateManagementService(
            catalog: catalog,
            vectorStoreResolver: resolver,
            ragServiceFactory: factory);

        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand(
                "Policies",
                null,
                2,
                EmbeddingModuleName: "openrouter",
                EmbeddingModel: "openai/text-embedding-3-small"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("openrouter", collection.EmbeddingModuleName);
        Assert.Equal("openai/text-embedding-3-small", collection.EmbeddingModel);

        var roundTrip = await catalog.GetCollectionAsync(
            collection.Id,
            "tenant-a",
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(roundTrip);
        Assert.Equal("openrouter", roundTrip.EmbeddingModuleName);
        Assert.Equal("openai/text-embedding-3-small", roundTrip.EmbeddingModel);

        await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand(
                "Doc", null, [], 3, "doc.md", "text/markdown", "content"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("openrouter", factory.EmbeddingModuleNames);
    }

    [Fact]
    public async Task CreateCollection_PinnedEmbeddingModuleUnknown_ThrowsModuleNotEnabled()
    {
        var registry = new InMemoryModuleRegistry(
            [new ModuleDescriptor("openrouter", ModuleCategory.ModelProvider, "OpenRouter")]);
        var service = CreateManagementService(
            moduleRegistry: registry,
            moduleEnablementStore: new InMemoryModuleEnablementStore());

        await Assert.ThrowsAsync<ModuleNotEnabledException>(() =>
            service.CreateCollectionAsync(
                    "tenant-a",
                    new SaveRagCollectionCommand("Policies", null, 2, EmbeddingModuleName: "zai"),
                    cancellationToken: TestContext.Current.CancellationToken)
                .AsTask());
    }

    [Fact]
    public async Task CreateCollection_PinnedEmbeddingModuleDisabled_ThrowsModuleNotEnabled()
    {
        var registry = new InMemoryModuleRegistry(
            [new ModuleDescriptor("openrouter", ModuleCategory.ModelProvider, "OpenRouter")]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(new ModuleEnablementRecord(
            "tenant-a", "openrouter", IsEnabled: false, DateTimeOffset.UtcNow, "test"),
            cancellationToken: TestContext.Current.CancellationToken);
        var service = CreateManagementService(
            moduleRegistry: registry,
            moduleEnablementStore: enablement);

        await Assert.ThrowsAsync<ModuleNotEnabledException>(() =>
            service.CreateCollectionAsync(
                    "tenant-a",
                    new SaveRagCollectionCommand("Policies", null, 2, EmbeddingModuleName: "openrouter"),
                    cancellationToken: TestContext.Current.CancellationToken)
                .AsTask());
    }

    [Fact]
    public async Task CreateCollection_PinnedEmbeddingModuleEnabled_Succeeds()
    {
        var registry = new InMemoryModuleRegistry(
            [new ModuleDescriptor("openrouter", ModuleCategory.ModelProvider, "OpenRouter")]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(new ModuleEnablementRecord(
            "tenant-a", "openrouter", IsEnabled: true, DateTimeOffset.UtcNow, "test"),
            cancellationToken: TestContext.Current.CancellationToken);
        var service = CreateManagementService(
            moduleRegistry: registry,
            moduleEnablementStore: enablement);

        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Policies", null, 2, EmbeddingModuleName: "openrouter"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("openrouter", collection.EmbeddingModuleName);
    }

    [Fact]
    public async Task UpdateCollection_EmbeddingModuleUnset_KeepsExistingPin_AndCanChangeIt()
    {
        var registry = new InMemoryModuleRegistry(
        [
            new ModuleDescriptor("openrouter", ModuleCategory.ModelProvider, "OpenRouter"),
            new ModuleDescriptor("google", ModuleCategory.ModelProvider, "Google Vertex AI")
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(new ModuleEnablementRecord(
            "tenant-a", "openrouter", IsEnabled: true, DateTimeOffset.UtcNow, "test"),
            cancellationToken: TestContext.Current.CancellationToken);
        await enablement.UpsertAsync(new ModuleEnablementRecord(
            "tenant-a", "google", IsEnabled: true, DateTimeOffset.UtcNow, "test"),
            cancellationToken: TestContext.Current.CancellationToken);
        var service = CreateManagementService(
            moduleRegistry: registry,
            moduleEnablementStore: enablement);

        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Policies", null, 2, EmbeddingModuleName: "openrouter"),
            cancellationToken: TestContext.Current.CancellationToken);

        var kept = await service.UpdateCollectionAsync(
            collection.Id,
            "tenant-a",
            new SaveRagCollectionCommand("Policies", null, 2, EmbeddingModuleName: null),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(kept);
        Assert.Equal("openrouter", kept.EmbeddingModuleName);

        var changed = await service.UpdateCollectionAsync(
            collection.Id,
            "tenant-a",
            new SaveRagCollectionCommand("Policies", null, 2, EmbeddingModuleName: "google"),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(changed);
        Assert.Equal("google", changed.EmbeddingModuleName);
        Assert.Null(changed.EmbeddingModel);
    }

    [Fact]
    public async Task UpdateCollection_ChangingTheEmbeddingModuleWithDocuments_IsRefused()
    {
        var (service, collection) = await CollectionPinnedToModuleAAsync();
        await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.md", "text/markdown", "content"),
            cancellationToken: TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<RagEmbeddingChangeRefusedException>(() =>
            service.UpdateCollectionAsync(
                    collection.Id,
                    "tenant-a",
                    new SaveRagCollectionCommand("Policies", null, 2, EmbeddingModuleName: "module-b"),
                    cancellationToken: TestContext.Current.CancellationToken)
                .AsTask());

        Assert.Contains("re-index", exception.Message);
    }

    [Fact]
    public async Task UpdateCollection_ChangingTheEmbeddingModelWithDocuments_IsRefused()
    {
        var (service, collection) = await CollectionPinnedToModuleAAsync();
        await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.md", "text/markdown", "content"),
            cancellationToken: TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<RagEmbeddingChangeRefusedException>(() =>
            service.UpdateCollectionAsync(
                    collection.Id,
                    "tenant-a",
                    new SaveRagCollectionCommand("Policies", null, 2, EmbeddingModel: "another-model"),
                    cancellationToken: TestContext.Current.CancellationToken)
                .AsTask());
    }

    [Fact]
    public async Task UpdateCollection_KeepingTheEmbeddingModuleWithDocuments_Succeeds()
    {
        var (service, collection) = await CollectionPinnedToModuleAAsync();
        await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.md", "text/markdown", "content"),
            cancellationToken: TestContext.Current.CancellationToken);

        var updated = await service.UpdateCollectionAsync(
            collection.Id,
            "tenant-a",
            new SaveRagCollectionCommand("Renamed", null, 2, EmbeddingModuleName: "module-a"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("Renamed", updated!.Name);
    }

    [Fact]
    public async Task UpdateCollection_ChangingTheEmbeddingModuleOnAnEmptyCollection_Succeeds()
    {
        var (service, collection) = await CollectionPinnedToModuleAAsync();

        var updated = await service.UpdateCollectionAsync(
            collection.Id,
            "tenant-a",
            new SaveRagCollectionCommand("Policies", null, 2, EmbeddingModuleName: "module-b"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("module-b", updated!.EmbeddingModuleName);
    }

    private static async Task<(DefaultRagManagementService Service, RagCollectionRecord Collection)> CollectionPinnedToModuleAAsync()
    {
        var service = CreateManagementService();
        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Policies", null, 2, EmbeddingModuleName: "module-a"),
            cancellationToken: TestContext.Current.CancellationToken);
        return (service, collection);
    }

    [Fact]
    public async Task AddDocument_OnTheDefaultStore_UsesTheCollectionsModule()
    {
        var vectors = new TestVectorStore();
        var factory = new CapturingRagServiceFactory(new DefaultRagService(vectors, new CapturingEmbeddingGenerator()));
        var service = CreateManagementService(
            vectorStore: vectors,
            vectorStoreResolver: new StubVectorStoreResolver(vectors),
            ragServiceFactory: factory);
        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Policies", null, 2, EmbeddingModuleName: "openai"),
            cancellationToken: TestContext.Current.CancellationToken);

        await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.md", "text/markdown", "content"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("openai", factory.EmbeddingModuleNames);
    }

    [Fact]
    public async Task AddDocument_OnTheDefaultStore_RecordsEmbeddingUsage()
    {
        var vectors = new TestVectorStore();
        var usageStore = new InMemoryEmbeddingUsageStore();
        var factory = new DefaultRagServiceFactory(
            new CapturingEmbeddingGenerator { Usage = new UsageDetails { TotalTokenCount = 7 } },
            usageTracker: new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(usageStore)));
        var service = CreateManagementService(
            vectorStore: vectors,
            vectorStoreResolver: new StubVectorStoreResolver(vectors),
            ragServiceFactory: factory);
        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Policies", null, 2),
            cancellationToken: TestContext.Current.CancellationToken);

        await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.md", "text/markdown", "content"),
            cancellationToken: TestContext.Current.CancellationToken);

        var records = await usageStore.ListAsync("tenant-a", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(EmbeddingUsagePurpose.RagIngest, Assert.Single(records).Purpose);
    }

    [Theory]
    [InlineData("chosen-model")]
    [InlineData(null)]
    public async Task IngestionAndSearch_AskForTheCollectionsEmbeddingModel(string? model)
    {
        var vectors = new TestVectorStore();
        var embeddings = new CapturingEmbeddingGenerator();
        var service = CreateManagementService(
            vectorStore: vectors,
            vectorStoreResolver: new StubVectorStoreResolver(vectors),
            ragServiceFactory: new DefaultRagServiceFactory(embeddings));
        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Policies", null, 2, EmbeddingModel: model),
            cancellationToken: TestContext.Current.CancellationToken);

        await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.md", "text/markdown", "content"),
            cancellationToken: TestContext.Current.CancellationToken);
        await service.SearchAsync(collection.Id, "tenant-a", "content", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([model, model], embeddings.ModelIds);
    }

    [Fact]
    public async Task UpdateCollection_WithOnlyAFailedDocument_CanChangeTheEmbeddingModule()
    {
        var vectors = new TestVectorStore();
        var catalog = new InMemoryRagCatalogStore();
        var service = CreateManagementService(
            vectorStore: vectors,
            catalog: catalog,
            ragServiceFactory: new StubRagServiceFactory(
                new DefaultRagService(vectors, new CapturingEmbeddingGenerator { FailOnCall = 1 })));
        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Policies", null, 2, EmbeddingModuleName: "module-a"),
            cancellationToken: TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AddDocumentAsync(
                collection.Id,
                "tenant-a",
                new SaveRagDocumentCommand("Doc", null, [], 3, "doc.md", "text/markdown", "content"),
                cancellationToken: TestContext.Current.CancellationToken)
            .AsTask());
        var failed = Assert.Single(await catalog.ListDocumentsAsync(collection.Id, "tenant-a", TestContext.Current.CancellationToken));
        Assert.Equal(RagDocumentStatus.Failed, failed.Status);

        var updated = await service.UpdateCollectionAsync(
            collection.Id,
            "tenant-a",
            new SaveRagCollectionCommand("Policies", null, 2, EmbeddingModuleName: "module-b"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("module-b", updated!.EmbeddingModuleName);
    }

    [Fact]
    public async Task UpdateCollection_WithAFailedDocumentThatStillListsChunks_IsRefused()
    {
        var catalog = new InMemoryRagCatalogStore();
        var service = CreateManagementService(catalog: catalog);
        var collection = await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Policies", null, 2, EmbeddingModuleName: "module-a"),
            cancellationToken: TestContext.Current.CancellationToken);
        await catalog.UpsertDocumentAsync(
            Document(collection, "tenant-a") with { Status = RagDocumentStatus.Failed, ChunkIds = [Guid.CreateVersion7().ToString()] },
            cancellationToken: TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<RagEmbeddingChangeRefusedException>(() => service.UpdateCollectionAsync(
                collection.Id,
                "tenant-a",
                new SaveRagCollectionCommand("Policies", null, 2, EmbeddingModuleName: "module-b"),
                cancellationToken: TestContext.Current.CancellationToken)
            .AsTask());
    }

    private static DefaultRagManagementService CreateManagementService(
        IVectorStore? vectorStore = null,
        IRagCatalogStore? catalog = null,
        IModuleRegistry? moduleRegistry = null,
        IModuleEnablementStore? moduleEnablementStore = null,
        IVectorStoreResolver? vectorStoreResolver = null,
        IRagServiceFactory? ragServiceFactory = null)
    {
        var vectors = vectorStore ?? new TestVectorStore();
        return new DefaultRagManagementService(
            catalog ?? new InMemoryRagCatalogStore(),
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 20,
            moduleRegistry: moduleRegistry,
            moduleEnablementStore: moduleEnablementStore,
            vectorStoreResolver: vectorStoreResolver,
            ragServiceFactory: ragServiceFactory);
    }

    [Fact]
    public async Task Search_WithHyDE_EmbedsTheExpandedQueries()
    {
        var (service, embeddings, collection) = await HyDEServiceAsync(new FixedQueryExpander("X"));

        await service.SearchAsync(collection.Id, "tenant-a", "original", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("original", embeddings.InputBatches);
        Assert.Contains("X", embeddings.InputBatches);
    }

    [Fact]
    public async Task Search_WithHyDE_ReturnsEachChunkOnce()
    {
        var (service, _, collection) = await HyDEServiceAsync(new FixedQueryExpander("X"));

        var results = await service.SearchAsync(collection.Id, "tenant-a", "original", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(results);
    }

    [Fact]
    public async Task Search_WithHyDE_DoesNotEmbedTheOriginalQueryTwice()
    {
        // The shipped expander returns the original query as its first element.
        var (service, embeddings, collection) = await HyDEServiceAsync(new FixedQueryExpander("original", "X"));

        await service.SearchAsync(collection.Id, "tenant-a", "original", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["original", "X"], embeddings.InputBatches);
    }

    [Fact]
    public async Task Search_WhenTheExpanderThrows_UsesTheOriginalQueryOnly()
    {
        var (service, embeddings, collection) = await HyDEServiceAsync(new FixedQueryExpander(throwOnExpand: true));

        var results = await service.SearchAsync(collection.Id, "tenant-a", "original", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(results);
        Assert.Equal(["original"], embeddings.InputBatches);
    }

    private static async Task<(DefaultRagManagementService Service, CapturingEmbeddingGenerator Embeddings, RagCollectionRecord Collection)>
        HyDEServiceAsync(IQueryExpander expander)
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = Collection("tenant-a") with
        {
            HybridConfig = new HybridSearchConfig { HyDEEnabled = true, HyDECount = 1 }
        };
        var document = Document(collection, "tenant-a") with { ChunkIds = [Guid.CreateVersion7().ToString()] };
        await catalog.UpsertCollectionAsync(collection, cancellationToken: TestContext.Current.CancellationToken);
        await catalog.UpsertDocumentAsync(document, cancellationToken: TestContext.Current.CancellationToken);
        var vectors = new TestVectorStore
        {
            SearchResults =
            [
                new VectorSearchResult(
                    document.ChunkIds[0],
                    0.91,
                    new Dictionary<string, object>
                    {
                        [RagMetadataKeys.Content] = "Privileged access must be reviewed every quarter.",
                        [RagMetadataKeys.DocumentId] = document.Id.ToString(),
                        [RagMetadataKeys.ChunkIndex] = 17
                    })
            ]
        };
        var embeddings = new CapturingEmbeddingGenerator();
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(vectors, embeddings),
            new MarkdownAwareChunker(),
            2,
            20,
            queryExpander: expander);
        return (service, embeddings, collection);
    }

    private static RagCollectionRecord Collection(string tenantId)
    {
        var now = DateTimeOffset.UtcNow;
        return new RagCollectionRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Name = "Docs",
            Description = string.Empty,
            VectorStoreName = "lari-docs",
            EmbeddingDimensions = 2,
            IsEnabled = true,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private static RagDocumentRecord Document(
        RagCollectionRecord collection,
        string tenantId)
    {
        var now = DateTimeOffset.UtcNow;
        return new RagDocumentRecord(
            Guid.CreateVersion7(),
            tenantId,
            collection.Id,
            "Doc",
string.Empty,
            [],
            3,
            "doc.txt",
            "text/plain",
            "content",
            RagDocumentStatus.Ready,
            [],
            null,
            now,
            now);
    }

    [Fact]
    public async Task RagService_TracksIngestAndSearchUsageWithExactTokenCounts()
    {
        // every embedding call in RAG ingest/search must
        // produce one usage record with exact token counts and attribution.
        var store = new InMemoryEmbeddingUsageStore();
        var tracker = new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(store));
        var vectors = new TestVectorStore
        {
            SearchResults = [Result("one", 0.80, "Title", string.Empty, string.Empty, 3)]
        };
        var embeddings = new CapturingEmbeddingGenerator
        {
            Usage = new UsageDetails { TotalTokenCount = 137 }
        };
        var rag = new DefaultRagService(
            vectors,
            embeddings,
            tracker,
            tenantId: "tenant-e5",
            embeddingModuleName: "openrouter");

        await rag.IngestAsync(
            "knowledge",
            new[]
            {
                new RagDocument(Guid.CreateVersion7().ToString(), "First paragraph.", null),
                new RagDocument(Guid.CreateVersion7().ToString(), "Second paragraph.", null)
            },
            TestContext.Current.CancellationToken);
        await rag.SearchAsync(
            "knowledge",
            "find me",
            limit: 2,
            TestContext.Current.CancellationToken);

        var records = await store.ListAsync("tenant-e5", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, records.Count);

        var ingest = records.Single(record => record.Purpose == EmbeddingUsagePurpose.RagIngest);
        Assert.Equal(137, ingest.Tokens);
        Assert.Equal("knowledge", ingest.Collection);
        Assert.Equal("openrouter", ingest.ModuleName);
        Assert.Equal("capturing-model", ingest.Model);

        var search = records.Single(record => record.Purpose == EmbeddingUsagePurpose.RagSearch);
        Assert.Equal(137, search.Tokens);
        Assert.Equal("knowledge", search.Collection);
        Assert.Equal("openrouter", search.ModuleName);
        Assert.Equal("capturing-model", search.Model);
    }

    [Fact]
    public async Task RagService_RecordsTheModelThatProducedTheVectors()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var vectors = new TestVectorStore();
        var rag = new DefaultRagService(
            vectors,
            new CapturingEmbeddingGenerator { Usage = new UsageDetails { TotalTokenCount = 5 } },
            new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(store)),
            tenantId: "tenant-e5",
            embeddingModuleName: "openrouter");

        await rag.IngestAsync(
            "knowledge",
            new[] { new RagDocument(Guid.CreateVersion7().ToString(), "Some content.", null) },
            TestContext.Current.CancellationToken);

        var record = Assert.Single(await store.ListAsync("tenant-e5", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("capturing-model", record.Model);
    }

    [Fact]
    public async Task RagService_DoesNotTrackWithoutATenant_AndEstimatesWhenTheProviderReportsNoUsage()
    {
        var store = new InMemoryEmbeddingUsageStore();
        var tracker = new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(store));

        var withoutTenant = new DefaultRagService(
            new TestVectorStore(),
            new CapturingEmbeddingGenerator { Usage = new UsageDetails { TotalTokenCount = 10 } },
            tracker);
        await withoutTenant.IngestAsync(
            "knowledge",
            new[] { new RagDocument(Guid.CreateVersion7().ToString(), "Content.", null) },
            TestContext.Current.CancellationToken);

        var withoutUsage = new DefaultRagService(
            new TestVectorStore(),
            new CapturingEmbeddingGenerator(),
            tracker,
            tenantId: "tenant-e5");
        await withoutUsage.IngestAsync(
            "knowledge",
            new[] { new RagDocument(Guid.CreateVersion7().ToString(), "Content.", null) },
            TestContext.Current.CancellationToken);

        // The provider reported nothing: the call is counted with an estimate (about four characters per token), not left out.
        var estimated = Assert.Single(await store.ListAsync("tenant-e5", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(2, estimated.Tokens); // "Content." is 8 characters
        Assert.True(estimated.IsEstimated);
        Assert.Empty(await store.ListAsync("default", cancellationToken: TestContext.Current.CancellationToken));

        // A count reported by the provider is used as is and is not flagged.
        var withUsage = new DefaultRagService(
            new TestVectorStore(),
            new CapturingEmbeddingGenerator { Usage = new UsageDetails { TotalTokenCount = 10 } },
            tracker,
            tenantId: "tenant-e6");
        await withUsage.IngestAsync(
            "knowledge",
            new[] { new RagDocument(Guid.CreateVersion7().ToString(), "Content.", null) },
            TestContext.Current.CancellationToken);
        var reported = Assert.Single(await store.ListAsync("tenant-e6", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(10, reported.Tokens);
        Assert.False(reported.IsEstimated);
    }

    private static VectorSearchResult Result(
        string content,
        double score,
        string title,
        string description,
        string tags,
        int importance)
        => new(
            Guid.CreateVersion7().ToString(),
            score,
            new Dictionary<string, object>
            {
                [RagMetadataKeys.Content] = content,
                [RagMetadataKeys.Title] = title,
                [RagMetadataKeys.Description] = description,
                [RagMetadataKeys.Tags] = tags,
                [RagMetadataKeys.Importance] = importance
            });
}

internal sealed class StubVectorStoreResolver(IVectorStore store) : IVectorStoreResolver
{
    public ValueTask<IVectorStore> ResolveAsync(string tenantId, string capability, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(store);
}

internal sealed class StubRagServiceFactory(IRagService ragService) : IRagServiceFactory
{
    public IRagService Create(IVectorStore vectorStore) => ragService;

    public ValueTask<IRagService> CreateAsync(
        IVectorStore vectorStore,
        string? tenantId,
        string? embeddingModuleName = null,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(ragService);
}

internal sealed class CapturingRagServiceFactory(IRagService ragService) : IRagServiceFactory
{
    public List<string?> EmbeddingModuleNames { get; } = [];

    public IRagService Create(IVectorStore vectorStore) => ragService;

    public ValueTask<IRagService> CreateAsync(
        IVectorStore vectorStore,
        string? tenantId,
        string? embeddingModuleName = null,
        CancellationToken cancellationToken = default)
    {
        EmbeddingModuleNames.Add(embeddingModuleName);
        return ValueTask.FromResult(ragService);
    }
}

internal sealed class TestVectorStore : IVectorStore
{
    public List<IReadOnlyList<string>> PointReads { get; } = [];

    public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
    {
        PointReads.Add(ids);
        IReadOnlyList<VectorPoint> points = Records
            .Where(record => ids.Contains(record.Id))
            .Select(record => new VectorPoint(record.Id, record.Metadata ?? new Dictionary<string, object>()))
            .ToList();
        return Task.FromResult(points);
    }

    public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public List<VectorRecord> Records { get; } = [];
    public List<int> UpsertSizes { get; } = [];
    public List<string> DeletedIds { get; } = [];
    public List<IDictionary<string, object>> DeletedFilters { get; } = [];
    public IReadOnlyList<VectorSearchResult> SearchResults { get; init; } = [];
    public int LastSearchLimit { get; private set; }
    public int SearchCount { get; private set; }
    public IDictionary<string, object>? LastSearchFilter { get; private set; }

    public Task UpsertAsync(
        string collectionName,
        IEnumerable<VectorRecord> records,
        CancellationToken cancellationToken = default)
    {
        var batch = records.ToList();
        UpsertSizes.Add(batch.Count);
        Records.AddRange(batch);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(
        string collectionName,
        VectorSearchParams searchParams,
        CancellationToken cancellationToken = default)
    {
        SearchCount++;
        LastSearchLimit = searchParams.Limit;
        LastSearchFilter = searchParams.Filter;
        return Task.FromResult(SearchResults);
    }

    public Task DeleteAsync(
        string collectionName,
        string id,
        CancellationToken cancellationToken = default)
    {
        DeletedIds.Add(id);
        return Task.CompletedTask;
    }

    public Task DeleteByFilterAsync(
        string collectionName,
        IDictionary<string, object> filter,
        CancellationToken cancellationToken = default)
    {
        DeletedFilters.Add(filter);
        return Task.CompletedTask;
    }

    public Task CreateCollectionAsync(
        string collectionName,
        int dimensions,
        VectorDistance distance = VectorDistance.Cosine,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task DeleteCollectionAsync(
        string collectionName,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}

internal sealed class CapturingEmbeddingGenerator
    : IEmbeddingGenerator<string, Embedding<float>>
{
    public List<string> InputBatches { get; } = [];
    public List<int> BatchSizes { get; } = [];
    public List<string?> ModelIds { get; } = [];
    public EmbeddingGeneratorMetadata Metadata => new("Capturing");

    /// <summary>When set, the generator reports <see cref="Metadata"/>, as a provider does.</summary>
    public bool DescribesItself { get; init; }
    public UsageDetails? Usage { get; init; }

    /// <summary>When set, the call with this number (1-based) throws.</summary>
    public int? FailOnCall { get; init; }

    public void Dispose() { }

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inputs = values.ToArray();
        BatchSizes.Add(inputs.Length);
        if (FailOnCall == BatchSizes.Count)
        {
            throw new InvalidOperationException("The embedding provider rejected the batch.");
        }

        InputBatches.AddRange(inputs);
        ModelIds.Add(options?.ModelId);
        return Task.FromResult(
            new GeneratedEmbeddings<Embedding<float>>(
                inputs.Select(_ =>
                    new Embedding<float>(new float[] { 1f, 0f })
                    {
                        ModelId = "capturing-model"
                    })
                .ToList())
            {
                Usage = Usage
            });
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
        => DescribesItself && serviceType == typeof(EmbeddingGeneratorMetadata) ? Metadata : null;
}

internal sealed class FixedQueryExpander : IQueryExpander
{
    private readonly IReadOnlyList<string> _answers;
    private readonly bool _throwOnExpand;

    public FixedQueryExpander(params string[] answers) => _answers = answers;

    public FixedQueryExpander(bool throwOnExpand) : this() => _throwOnExpand = throwOnExpand;

    public string Name => "fixed";

    public int CallCount { get; private set; }

    public Task<IReadOnlyList<string>> ExpandAsync(string query, int count = 3, CancellationToken cancellationToken = default)
    {
        CallCount++;
        return _throwOnExpand
            ? throw new InvalidOperationException("Simulated expander failure.")
            : Task.FromResult(_answers);
    }
}
