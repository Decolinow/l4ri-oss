using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers generic in-memory retrieval and memory defaults.</summary>
public static class InMemoryMemoryDefaultsExtensions
{
    /// <summary>
    /// Registers in-memory RAG policy, memory policy-template and ranking stores, graph
    /// documents, keyword retrieval, and RAG import settings. Existing host implementations
    /// for single-store contracts are preserved; keyword backends are additive.
    /// </summary>
    public static IServiceCollection AddLariInMemoryMemoryDefaults(this IServiceCollection services)
    {
        services.TryAddSingleton<IRagPolicyStore, InMemoryRagPolicyStore>();
        services.TryAddSingleton<IMemoryPolicyTemplateStore, InMemoryMemoryPolicyTemplateStore>();
        services.TryAddSingleton<IMemoryRankingPolicyStore, InMemoryMemoryRankingPolicyStore>();
        services.TryAddSingleton<IGraphDocumentStore, InMemoryGraphDocumentStore>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IKeywordRetrievalBackend, InMemoryKeywordRetrievalBackend>());
        services.TryAddSingleton<IRagImportSettingsStore, InMemoryRagImportSettingsStore>();
        services.TryAddSingleton<IRagSourceSettingsStore, InMemoryRagSourceSettingsStore>();

        return services;
    }

    /// <summary>
    /// Adds the process-local full-text memory backend as an additional backend. A host's
    /// other <see cref="IMemoryBackend"/> implementations remain registered alongside it.
    /// </summary>
    public static IServiceCollection AddLariInMemoryFullTextMemoryBackend(this IServiceCollection services)
    {
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IMemoryBackend, InMemoryFullTextMemoryBackend>());

        return services;
    }
}
