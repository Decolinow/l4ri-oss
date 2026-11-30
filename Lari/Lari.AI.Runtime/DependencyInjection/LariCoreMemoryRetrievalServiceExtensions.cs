using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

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
            defaultEmbeddingModuleName: options.DefaultEmbeddingModule);

        return services;
    }
}
