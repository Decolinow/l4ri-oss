using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Status.Ports;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Vector;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composes the generic RAG and retrieval application services provided by Runtime.</summary>
public static class RetrievalRuntimeServiceExtensions
{
    /// <summary>
    /// Registers tenant-aware vector/graph resolution, RAG management and import services,
    /// document preview, and the vector memory tier. The host must register a default vector
    /// store, embedding generator, document services, module stores, and any provider factories.
    /// </summary>
    /// <remarks>
    /// In addition to the vector store, the host supplies the RAG catalog and policy stores,
    /// module registry and enablement store, secret encryption service, graph document store,
    /// text chunker, configuration, embedding generator, and chat client provider. The latter
    /// is required by the registered LLM description-suggestion service even when a tenant has
    /// no chat client configured. `AddLariInMemoryMemoryDefaults()` provides generic graph
    /// document/policy defaults; `AddLariDocumentServices()` provides document parsers/chunkers.
    /// Provider factories and tenant-aware embedding providers are optional where the selected
    /// workflow does not use them.
    /// </remarks>
    public static IServiceCollection AddLariRetrievalRuntimeServices(
        this IServiceCollection services,
        int embeddingDimensions = 1536,
        int? memoryEmbeddingDimensions = null,
        int maxTokensPerChunk = 500,
        RagDocumentPreviewSettings? previewSettings = null,
        RagMetadataSuggestionSettings? suggestionSettings = null,
        TimeSpan? llmDescriptionTimeout = null,
        bool enableHyDE = false,
        bool allowProcessLocalKeywordIndex = false,
        RagIngestionOptions? ingestionOptions = null,
        string? defaultEmbeddingModuleName = null,
        TimeSpan? queryEmbeddingCacheLifetime = null)
    {
        ingestionOptions ??= new RagIngestionOptions();
        services.TryAddSingleton(ingestionOptions);
        services.TryAddSingleton<RagIngestionSignal>();
        services.TryAddSingleton<IRagService, DefaultRagService>();
        services.TryAddSingleton<IActiveVectorStoreProvider, DefaultActiveVectorStoreProvider>();
        services.TryAddSingleton<IVectorStoreResolver>(provider =>
            new TenantAwareVectorStoreResolver(
                provider.GetRequiredService<IVectorStore>(),
                provider.GetRequiredService<IActiveVectorStoreProvider>(),
                provider.GetServices<IVectorStoreFactory>(),
                provider.GetService<IModuleConfigStore>(),
                provider.GetRequiredService<ISecretEncryptionService>(),
                provider.GetRequiredService<IModuleRegistry>(),
                provider.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(),
                provider.GetService<ModuleResolutionCacheOptions>()?.Ttl,
                provider.GetService<TimeProvider>(),
                provider.GetService<ModuleResolutionCacheOptions>()?.RetireGrace,
                provider.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("Lari.AI.Runtime.Modules.TenantModuleResolution")));
        services.TryAddSingleton<IRagServiceFactory>(provider =>
            new DefaultRagServiceFactory(
                provider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
                provider.GetService<IEmbeddingGeneratorProvider>(),
                provider.GetService<IEmbeddingUsageTracker>(),
                defaultEmbeddingModuleName,
                provider.GetService<Microsoft.Extensions.Logging.ILogger<DefaultRagServiceFactory>>(),
                queryEmbeddingCacheLifetime: queryEmbeddingCacheLifetime));

        // The embedding profile of each tenant's vector tier: the recorded active profile, else the tenant policy, else the host default.
        services.TryAddSingleton<IMemoryEmbeddingStateStore, InMemoryMemoryEmbeddingStateStore>();
        services.TryAddSingleton<IMemoryEmbeddingProfileResolver>(provider =>
            new MemoryEmbeddingProfileResolver(
                provider.GetRequiredService<IMemoryEmbeddingStateStore>(),
                provider.GetService<IMemoryPolicyStore>(),
                memoryEmbeddingDimensions ?? embeddingDimensions,
                defaultEmbeddingModuleName,
                clock: provider.GetService<TimeProvider>()));

        // IMemoryBackend is intentionally multi-registered. The marker makes this configured
        // factory idempotent while allowing full-text, graph, and host-provided backends to coexist.
        if (!services.Any(descriptor => descriptor.ServiceType == typeof(VectorMemoryBackendRegistrationMarker)))
        {
            services.AddSingleton(new VectorMemoryBackendRegistrationMarker());
            services.AddSingleton<IMemoryBackend>(provider =>
                new VectorMemoryBackend(
                    provider.GetRequiredService<IVectorStore>(),
                    provider.GetRequiredService<IRagService>(),
                    memoryEmbeddingDimensions ?? embeddingDimensions,
                    provider.GetRequiredService<IVectorStoreResolver>(),
                    provider.GetRequiredService<IRagServiceFactory>(),
                    provider.GetService<IModelCallUsageRecorder>(),
                    provider.GetService<IMemoryEmbeddingProfileResolver>()));
        }

        // The tenant's collections on the Storage and health view. Scoped, like the other status parts: the catalog may be scoped in a host.
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IStorageStatisticsSource, RagStorageStatisticsSource>());

        services.TryAddSingleton<IActiveGraphStoreProvider, DefaultActiveGraphStoreProvider>();
        services.TryAddSingleton<IGraphRetrievalBackend, GraphRetrievalBackend>();
        services.TryAddSingleton<IGraphStoreHandle>(provider =>
            new DefaultGraphStoreHandle(
                provider.GetRequiredService<IGraphDocumentStore>(),
                provider.GetRequiredService<IGraphRetrievalBackend>()));
        services.TryAddSingleton<IGraphStoreResolver>(provider =>
            new TenantAwareGraphStoreResolver(
                provider.GetRequiredService<IGraphStoreHandle>(),
                provider.GetRequiredService<IActiveGraphStoreProvider>(),
                provider.GetServices<IGraphStoreFactory>(),
                provider.GetService<IModuleConfigStore>(),
                provider.GetRequiredService<ISecretEncryptionService>(),
                provider.GetRequiredService<IModuleRegistry>(),
                provider.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(),
                provider.GetService<ModuleResolutionCacheOptions>()?.Ttl,
                provider.GetService<TimeProvider>(),
                provider.GetService<ModuleResolutionCacheOptions>()?.RetireGrace,
                provider.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("Lari.AI.Runtime.Modules.TenantModuleResolution")));

        // The read-only inspection behind the Graph tab of the RAG screen (catalog, vector store and, when it can explore, the graph).
        services.TryAddSingleton<IRagInspectionService>(provider =>
            new RagInspectionService(
                provider.GetRequiredService<IRagCatalogStore>(),
                provider.GetRequiredService<IVectorStoreResolver>(),
                provider.GetService<IGraphStoreResolver>(),
                provider.GetService<IEntityExtractor>(),
                provider.GetService<ILogger<RagInspectionService>>()));

        services.TryAddSingleton<IModuleDerivedSearchConfigProvider, ModuleDerivedSearchConfigProvider>();
        services.TryAddSingleton(provider => new EmbeddingDimensionProbe(
            provider.GetRequiredService<Microsoft.Extensions.AI.IEmbeddingGenerator<string, Microsoft.Extensions.AI.Embedding<float>>>(),
            provider.GetService<Lari.AI.Core.Providers.Ports.IEmbeddingGeneratorProvider>(),
            defaultEmbeddingModuleName));
        services.TryAddSingleton<IRagSearchConfigResolver>(provider =>
            new DefaultRagSearchConfigResolver(
                provider.GetRequiredService<IModuleDerivedSearchConfigProvider>(),
                provider.GetRequiredService<IRagCatalogStore>(),
                provider.GetRequiredService<IRagPolicyStore>(),
                provider.GetService<IAgentRegistry>()));
        services.TryAddSingleton<IHybridRetrievalComponentFactory>(provider =>
            provider.GetService<IChatClientProvider>() is { } chatClients
                ? new HybridRetrievalComponentFactory(
                    chatClients,
                    provider.GetService<ILoggerFactory>(),
                    provider.GetService<IModelCallUsageRecorder>(),
                    provider.GetService<IDefaultAgentProviderResolver>())
                : new HybridRetrievalComponentFactory(
                    (Microsoft.Extensions.AI.IChatClient?)null,
                    provider.GetService<ILoggerFactory>(),
                    provider.GetService<IModelCallUsageRecorder>()));

        // HyDE is a paid chat-model call per search, so the expander exists only when the host turns it on.
        if (enableHyDE)
        {
            services.TryAddSingleton<IQueryExpander>(provider =>
            {
                if (provider.GetService<IChatClientProvider>() is not { } clients)
                {
                    return null!;
                }

                var usage = provider.GetService<IModelCallUsageRecorder>();
                if (clients.GetClient() is { } chat)
                {
                    return new HydeQueryExpander(chat, clients, usage);
                }

                return provider.GetService<IDefaultAgentProviderResolver>() is { } defaults
                    ? new HydeQueryExpander(clients, defaults, usage)
                    : null!;
            });
        }

        services.TryAddSingleton<IRagManagementService>(provider =>
        {
            var cleanupStore = provider.GetService<IRagCleanupStore>();
            if (cleanupStore is null)
            {
                provider.GetService<ILogger<DefaultRagManagementService>>()?.LogWarning(
                    "No IRagCleanupStore is registered: RAG collection cleanup after a create or delete failure is best " +
                    "effort and an orphaned vector collection is not retried. Register a catalog store with its cleanup store " +
                    "(for example AddLariInMemoryRagCatalogStore, AddLariMongoRagCatalogStore or AddLariPostgresRagCatalogStore).");
            }

            return new DefaultRagManagementService(
                provider.GetRequiredService<IRagCatalogStore>(),
                provider.GetRequiredService<IVectorStore>(),
                provider.GetRequiredService<IRagService>(),
                provider.GetRequiredService<ITextChunker>(),
                embeddingDimensions,
                maxTokensPerChunk,
                moduleRegistry: provider.GetRequiredService<IModuleRegistry>(),
                moduleEnablementStore: provider.GetRequiredService<IModuleEnablementStore>(),
                activeVectorStoreProvider: provider.GetRequiredService<IActiveVectorStoreProvider>(),
                vectorStoreResolver: provider.GetRequiredService<IVectorStoreResolver>(),
                ragServiceFactory: provider.GetRequiredService<IRagServiceFactory>(),
                graphDocumentStore: provider.GetService<IGraphDocumentStore>(),
                entityExtractor: provider.GetService<IEntityExtractor>(),
                queryLogStore: provider.GetService<IQueryLogStore>(),
                configResolver: provider.GetService<IRagSearchConfigResolver>(),
                chunkerFactory: provider.GetService<IChunkerFactory>(),
                keywordBackend: ResolveKeywordBackend(provider),
                graphBackend: provider.GetService<IGraphRetrievalBackend>(),
                hybridComponentFactory: provider.GetService<IHybridRetrievalComponentFactory>(),
                queryExpander: provider.GetService<IQueryExpander>(),
                graphStoreResolver: provider.GetService<IGraphStoreResolver>(),
                allowProcessLocalKeywordIndex: allowProcessLocalKeywordIndex,
                cleanupStore: cleanupStore,
                chatClientProvider: provider.GetService<IChatClientProvider>(),
                ingestionOptions: provider.GetRequiredService<RagIngestionOptions>(),
                timeProvider: provider.GetService<TimeProvider>(),
                ingestionSignal: provider.GetRequiredService<RagIngestionSignal>(),
                usageRecorder: provider.GetService<IModelCallUsageRecorder>(),
                sourceSettings: provider.GetService<IRagSourceSettingsStore>(),
                sourceFiles: provider.GetService<IRagSourceFileStore>());
        });

        // Resumes documents a crash or a transient failure left Processing. Opt-out with
        // Rag:Ingestion:Recovery:Enabled = false; a catalog without claims makes it log one warning and stop.
        if (ingestionOptions.RecoveryEnabled)
        {
            services.TryAddSingleton(provider =>
                new RagIngestionWorker(
                    provider.GetRequiredService<IRagManagementService>(),
                    provider.GetRequiredService<Lari.AI.Core.Identity.Ports.ITenantStore>(),
                    provider.GetRequiredService<ILogger<RagIngestionWorker>>(),
                    provider.GetRequiredService<RagIngestionOptions>().PollInterval,
                    provider.GetRequiredService<RagIngestionSignal>()));
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, RagIngestionWorker>(provider =>
                    provider.GetRequiredService<RagIngestionWorker>()));
        }

        // The documents gauge counts the catalog (cached for 60 s); created at host start so the instrument exists before the first scrape.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, RagDocumentMetrics>(provider =>
                new RagDocumentMetrics(provider.GetRequiredService<IServiceScopeFactory>())));
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, RagDeletionReconciler>(provider =>
                new RagDeletionReconciler(
                    provider.GetRequiredService<IRagManagementService>(),
                    provider.GetRequiredService<Lari.AI.Core.Identity.Ports.ITenantStore>(),
                    provider.GetRequiredService<ILogger<RagDeletionReconciler>>())));

        services.TryAddSingleton<IImportDocumentsService, DefaultImportDocumentsService>();

        services.TryAddSingleton(previewSettings ?? RagDocumentPreviewSettings.CreateDefault());
        services.TryAddSingleton(suggestionSettings ?? RagMetadataSuggestionSettings.CreateDefault());
        services.TryAddSingleton<IRagDocumentPreviewCache, InMemoryRagDocumentPreviewCache>();
        services.TryAddSingleton<IMetadataSuggestionService, HeuristicMetadataSuggestionService>();
        services.TryAddSingleton<ILlmDescriptionSuggestionService>(provider =>
            new ChatModelDescriptionSuggestionService(
                provider.GetRequiredService<IChatClientProvider>(),
                moduleName: null,
                timeout: llmDescriptionTimeout ?? TimeSpan.FromSeconds(20),
                usageTracker: provider.GetService<IEmbeddingUsageTracker>(),
                budgetGate: provider.GetService<IModelCallUsageRecorder>()));
        services.TryAddSingleton<IRagDocumentPreviewService, DefaultRagDocumentPreviewService>();

        return services;
    }

    /// <summary>
    /// The keyword backend collection management uses. Keyword backends are additive (the process-local index is always
    /// registered), so the last registration is not necessarily the one a host added: a durable backend wins, and only
    /// without one does the last registered (process-local) backend answer.
    /// </summary>
    private static IKeywordRetrievalBackend? ResolveKeywordBackend(IServiceProvider provider)
    {
        var all = provider.GetServices<IKeywordRetrievalBackend>().ToList();
        return all.LastOrDefault(backend => backend.IsDurable) ?? all.LastOrDefault();
    }

    private sealed class VectorMemoryBackendRegistrationMarker { }
}
