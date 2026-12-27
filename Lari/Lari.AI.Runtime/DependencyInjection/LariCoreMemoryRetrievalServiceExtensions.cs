using System.Globalization;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Lari.AI.Runtime.Memory.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composes generic memory and retrieval services from host configuration.</summary>
public static class LariCoreMemoryRetrievalServiceExtensions
{
    /// <summary>
    /// Binds the shared Rag/Memory settings and registers Runtime memory and retrieval services.
    /// Persistence stores, document services, vector/graph adapters and providers remain host-owned.
    /// </summary>
    public static IServiceCollection AddLariCoreMemoryRetrievalServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = LariCoreMemoryRetrievalOptions.FromConfiguration(configuration);

        services.TryAddSingleton(MemorySearchAuditOptions.FromConfiguration(configuration));
        services.TryAddSingleton(new MemoryConfigCacheOptions
        {
            Lifetime = double.TryParse(
                configuration["Memory:ConfigCacheSeconds"], NumberStyles.Float, CultureInfo.InvariantCulture, out var cacheSeconds)
                ? TimeSpan.FromSeconds(Math.Clamp(cacheSeconds, 0, 3_600))
                : MemoryConfigCacheOptions.DefaultLifetime
        });
        services.AddLariMemoryRuntimeServices(options.EnableEntityExtraction, options.EntityExtraction);
        services.AddLariMemoryGraph(configuration);
        services.AddLariMemoryFullText(configuration);
        services.AddLariMemoryAuditCheck(configuration);
        services.AddLariMemoryVector(configuration);
        services.AddLariRetrievalRuntimeServices(
            embeddingDimensions: options.EmbeddingDimensions,
            memoryEmbeddingDimensions: options.MemoryEmbeddingDimensions,
            maxTokensPerChunk: options.MaxTokensPerChunk,
            previewSettings: options.PreviewSettings,
            suggestionSettings: options.SuggestionSettings,
            llmDescriptionTimeout: options.LlmDescriptionTimeout,
            enableHyDE: options.EnableHyDE,
            allowProcessLocalKeywordIndex: options.AllowProcessLocalKeywordIndex,
            ingestionOptions: options.Ingestion,
            defaultEmbeddingModuleName: options.DefaultEmbeddingModule,
            queryEmbeddingCacheLifetime: options.QueryEmbeddingCacheLifetime);

        return services;
    }
}
