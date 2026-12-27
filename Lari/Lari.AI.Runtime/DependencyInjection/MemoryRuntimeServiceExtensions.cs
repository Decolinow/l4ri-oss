using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Ranking;
using Lari.AI.Runtime.Memory.Retention;
using Lari.AI.Runtime.Memory.Vector;
using Lari.AI.Runtime.Retrieval.EntityExtraction;
using Lari.AI.Runtime.Retrieval.Reranking;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composes the generic memory application services provided by Runtime.</summary>
public static class MemoryRuntimeServiceExtensions
{
    /// <summary>
    /// Registers memory orchestration, ranking, retention, and context-injection services.
    /// Stores and <see cref="IMemoryBackend"/> implementations must be registered separately.
    /// </summary>
    /// <remarks>
    /// The host must provide <see cref="IMemoryPolicyStore"/>, <see cref="IMemoryAuditStore"/>,
    /// <see cref="IModuleRegistry"/>, <see cref="IModuleEnablementStore"/>, and
    /// <see cref="IMemoryPolicyTemplateStore"/>. Register the in-memory defaults or durable
    /// adapters before resolving these services. Agent registry, ranking-policy store, tool
    /// registry, and tool-exposure policy are optional. Entity extraction also requires a
    /// configured <see cref="IChatClientProvider"/> when enabled.
    /// </remarks>
    /// <param name="services">The host service collection.</param>
    /// <param name="enableEntityExtraction">
    /// When true, registers the chat-backed entity extractor and its graph-aware ranker.
    /// </param>
    /// <param name="entityExtractionOptions">Thresholds of the entity extractor (<c>Rag:EntityExtraction:*</c>); defaults when null.</param>
    public static IServiceCollection AddLariMemoryRuntimeServices(
        this IServiceCollection services,
        bool enableEntityExtraction = false,
        EntityExtractionOptions? entityExtractionOptions = null)
    {
        // Vector write queue and per-tenant embedding state: in-process defaults, a durable host registers the MongoDB or PostgreSQL stores.
        services.TryAddSingleton<IMemoryVectorJobStore, InMemoryMemoryVectorJobStore>();
        services.TryAddSingleton<IMemoryVectorJobQueue>(provider => provider.GetRequiredService<IMemoryVectorJobStore>());
        services.TryAddSingleton<IMemoryEmbeddingStateStore, InMemoryMemoryEmbeddingStateStore>();

        services.TryAddSingleton<IMemoryRerankerProvider>(provider =>
            new ChatClientMemoryRerankerProvider(
                provider.GetService<IChatClientProvider>(),
                provider.GetService<IModelCallUsageRecorder>(),
                provider.GetService<ILoggerFactory>()));

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMemoryWriteGuard, SecretPatternMemoryWriteGuard>());

        // Search audit entries are written by a background worker so a search does not wait for the audit store.
        services.TryAddSingleton(provider => new MemorySearchAuditQueue(
            provider.GetService<IMemoryAuditStore>(),
            provider.GetService<ILogger<MemorySearchAuditQueue>>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, MemorySearchAuditQueue>(
            provider => provider.GetRequiredService<MemorySearchAuditQueue>()));

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IApprovalPreviewSource, MemoryApprovalPreview>());

        services.TryAddSingleton<IMemoryService>(provider =>
            new InstrumentedMemoryService(new CompositeMemoryService(
                provider.GetServices<IMemoryBackend>(),
                provider.GetRequiredService<IMemoryPolicyStore>(),
                provider.GetRequiredService<IMemoryAuditStore>(),
                provider.GetRequiredService<IModuleRegistry>(),
                provider.GetRequiredService<IModuleEnablementStore>(),
                rankingPolicyStore: provider.GetService<IMemoryRankingPolicyStore>(),
                rankers: provider.GetServices<IMemoryResultRanker>(),
                configResolver: provider.GetService<IMemoryConfigResolver>(),
                rerankerProvider: provider.GetRequiredService<IMemoryRerankerProvider>(),
                logger: provider.GetService<ILogger<CompositeMemoryService>>(),
                agentRegistry: provider.GetService<IAgentRegistry>(),
                graphSaveHook: provider.GetService<Lari.AI.Core.Memory.Graph.IMemoryGraphSaveHook>(),
                graphErasure: provider.GetService<Lari.AI.Core.Memory.Graph.IMemoryGraphErasure>(),
                graphRecall: provider.GetService<Lari.AI.Core.Memory.Graph.IMemoryGraphRecall>(),
                vectorJobQueue: provider.GetService<IMemoryVectorJobQueue>(),
                vectorJobStore: provider.GetService<IMemoryVectorJobStore>(),
                embeddingProfiles: provider.GetService<IMemoryEmbeddingProfileResolver>(),
                searchAudit: provider.GetService<MemorySearchAuditOptions>(),
                searchAuditQueue: provider.GetRequiredService<MemorySearchAuditQueue>(),
                writeGuards: provider.GetServices<IMemoryWriteGuard>(),
                knowledgeBases: provider.GetService<Lari.AI.Core.Agents.Ports.IAgentKnowledgeBaseResolver>(),
                preferences: provider.GetService<Lari.AI.Core.Identity.Ports.IUserPreferencesStore>())));

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, MemoryRetentionSweepService>());

        services.TryAddSingleton<IMemoryConfigResolver>(provider =>
            new CachingMemoryConfigResolver(
                new DefaultMemoryConfigResolver(
                    provider.GetRequiredService<IMemoryPolicyTemplateStore>(),
                    provider.GetRequiredService<IModuleRegistry>(),
                    provider.GetRequiredService<IModuleEnablementStore>(),
                    provider.GetService<IAgentRegistry>(),
                    provider.GetService<IMemoryRankingPolicyStore>()),
                (provider.GetService<MemoryConfigCacheOptions>() ?? new MemoryConfigCacheOptions()).Lifetime));

        services.AddLariMemoryRanking();

        // The thresholds in force, so the System status screen shows them (also while extraction is off).
        services.TryAddSingleton((entityExtractionOptions ?? new EntityExtractionOptions()).Normalized());

        if (enableEntityExtraction)
        {
            // Late bound: a fresh install has no chat provider key at start, and extraction being on must not stop the host.
            services.TryAddSingleton<IEntityExtractor>(provider =>
            {
                IEntityExtractor extractor = new LateBoundChatModelEntityExtractor(
                    provider.GetRequiredService<IChatClientProvider>(),
                    provider.GetService<IModelCallUsageRecorder>(),
                    provider.GetService<ILogger<LateBoundChatModelEntityExtractor>>(),
                    provider.GetService<IDefaultAgentProviderResolver>(),
                    entityExtractionOptions);
                return entityExtractionOptions?.Normalized().IsGrounded == true ? new GroundedEntityExtractor(extractor) : extractor;
            });
        }

        services.TryAddSingleton<IMemoryContextInjector>(provider =>
            new MemoryContextInjector(
                provider.GetRequiredService<IMemoryService>(),
                configResolver: provider.GetService<IMemoryConfigResolver>(),
                rankingPolicyStore: provider.GetService<IMemoryRankingPolicyStore>(),
                toolRegistry: provider.GetService<IToolRegistry>(),
                toolExposurePolicy: provider.GetService<IToolExposurePolicy>(),
                logger: provider.GetService<ILogger<MemoryContextInjector>>(),
                auditStore: provider.GetService<IMemoryAuditStore>(),
                preferences: provider.GetService<Lari.AI.Core.Identity.Ports.IUserPreferencesStore>())
            {
                RecallsAsToolResult = provider.GetService<MemoryRecallOptions>()?.DeliverAsToolResult ?? false
            });

        return services;
    }

    /// <summary>
    /// Registers the start check that refuses an in-memory audit store next to a durable memory component (see
    /// <see cref="MemoryDurabilityStartupCheck"/>). <c>Memory:Audit:RequireDurable</c> (default true) false turns the refusal into a warning.
    /// </summary>
    public static IServiceCollection AddLariMemoryAuditCheck(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton(MemoryAuditOptions.FromConfiguration(configuration));
        services.AddHostedService<MemoryDurabilityStartupCheck>();
        return services;
    }

    /// <summary>
    /// Binds <c>Memory:FullText</c> (<c>Memory:FullText:Language</c>: <c>simple</c>, <c>english</c> or <c>portuguese</c>) and registers it
    /// for the full-text backends. The value is validated at start: an unknown language stops the host with a message that names the key
    /// and the accepted values. It is a host setting: the index of a database backend is built for one language.
    /// </summary>
    public static IServiceCollection AddLariMemoryFullText(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new MemoryFullTextOptions();
        configuration.GetSection(MemoryFullTextOptions.SectionName).Bind(options);
        options.Validate();
        services.TryAddSingleton(options);
        return services;
    }

    /// <summary>
    /// Binds <c>Memory:VectorJobs</c> (validated at start: a value outside its range stops the host with a message that names the key)
    /// and registers the hosted worker that runs the queued vector writes. The job store and the embedding state store default to
    /// in-process ones (registered by the memory runtime services); a durable host registers the MongoDB or PostgreSQL stores before this
    /// call so a queued write survives a restart. The worker does nothing when no vector tier is wired, and nothing is registered with
    /// <c>Memory:VectorJobs:Enabled</c> false.
    /// </summary>
    public static IServiceCollection AddLariMemoryVector(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = MemoryVectorJobOptions.FromConfiguration(configuration);
        options.Validate();
        services.TryAddSingleton(options);
        services.TryAddSingleton<IMemoryVectorJobStore, InMemoryMemoryVectorJobStore>();
        services.TryAddSingleton<IMemoryVectorJobQueue>(provider => provider.GetRequiredService<IMemoryVectorJobStore>());

        // The guard of the embedding policy and the administration of the re-embedding runs, and the hosted service that runs them
        // (Memory:EmbeddingReindex, validated at start).
        var reindexOptions = MemoryEmbeddingReindexOptions.FromConfiguration(configuration);
        reindexOptions.Validate();
        services.TryAddSingleton(reindexOptions);
        services.TryAddSingleton<IMemoryEmbeddingChangeGuard>(provider =>
            new MemoryEmbeddingChangeGuard(
                provider.GetRequiredService<IMemoryPolicyStore>(),
                provider.GetRequiredService<IMemoryEmbeddingStateStore>(),
                provider.GetRequiredService<IMemoryEmbeddingProfileResolver>(),
                provider.GetService<IMemoryAuditStore>()));
        services.TryAddSingleton<IMemoryEmbeddingReindexAdmin>(provider =>
            new MemoryEmbeddingReindexAdmin(
                provider.GetRequiredService<IMemoryEmbeddingStateStore>(),
                provider.GetRequiredService<IMemoryVectorJobStore>(),
                provider.GetRequiredService<IMemoryPolicyStore>(),
                provider.GetRequiredService<IMemoryEmbeddingProfileResolver>(),
                provider.GetRequiredService<IMemoryEmbeddingChangeGuard>(),
                provider.GetService<TimeProvider>()));
        if (reindexOptions.Enabled && !services.Any(descriptor => descriptor.ServiceType == typeof(ReindexRegistrationMarker)))
        {
            services.AddSingleton(new ReindexRegistrationMarker());
            services.AddSingleton<IHostedService>(provider =>
                new MemoryEmbeddingReindexService(
                    provider.GetRequiredService<IMemoryEmbeddingStateStore>(),
                    provider.GetRequiredService<IMemoryVectorJobStore>(),
                    provider.GetRequiredService<IMemoryAuditStore>(),
                    provider.GetRequiredService<IMemoryEmbeddingProfileResolver>(),
                    provider.GetServices<IMemoryBackend>().OfType<IMemoryVectorWriter>().FirstOrDefault(),
                    reindexOptions,
                    provider.GetService<ILogger<MemoryEmbeddingReindexService>>(),
                    provider.GetService<TimeProvider>()));
        }

        if (!options.Enabled)
        {
            return services;
        }

        // The marker keeps a second call from registering a second worker.
        if (services.Any(descriptor => descriptor.ServiceType == typeof(WorkerRegistrationMarker)))
        {
            return services;
        }

        services.AddSingleton(new WorkerRegistrationMarker());
        services.AddSingleton<IHostedService>(provider =>
        {
            var backends = provider.GetServices<IMemoryBackend>().ToArray();
            return new MemoryVectorJobWorker(
                provider.GetRequiredService<IMemoryVectorJobStore>(),
                provider.GetRequiredService<IMemoryEmbeddingProfileResolver>(),
                backends.OfType<IMemoryVectorWriter>().FirstOrDefault(),
                backends.Where(backend => backend.RequiredCategory is null).ToArray(),
                options,
                provider.GetService<ILogger<MemoryVectorJobWorker>>(),
                provider.GetService<TimeProvider>(),
                provider.GetService<IMemoryAuditStore>(),
                provider.GetService<Lari.AI.Core.Identity.Ports.ITenantStore>());
        });
        return services;
    }

    private sealed class WorkerRegistrationMarker;

    private sealed class ReindexRegistrationMarker;
}
