using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Placeholders.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers generic in-memory stores for hosts without a durable adapter.</summary>
public static class InMemoryRuntimeStoreExtensions
{
    /// <summary>
    /// Registers the in-memory agent, run, session, message, placeholder, and secret stores.
    /// Existing host registrations are preserved so a durable adapter or custom implementation
    /// can be registered before this fallback.
    /// </summary>
    public static IServiceCollection AddLariInMemoryRuntimeStores(this IServiceCollection services)
    {
        services.TryAddSingleton<InMemoryAgentRegistry>();
        services.TryAddSingleton<IAgentRegistry>(provider =>
            provider.GetRequiredService<InMemoryAgentRegistry>());
        services.TryAddSingleton<IRunStore, InMemoryRunStore>();
        services.TryAddSingleton<IAgentRunEventStore, InMemoryAgentRunEventStore>();
        services.TryAddSingleton<IRunCheckpointStore, InMemoryRunCheckpointStore>();
        services.TryAddSingleton<IRunStepIdempotencyStore, InMemoryRunStepIdempotencyStore>();
        services.TryAddSingleton<IRunArtifactStore, InMemoryRunArtifactStore>();
        services.TryAddSingleton<Lari.AI.Core.UserMedia.Ports.IRunMediaReferences, Lari.AI.Runtime.Runs.Application.RunStoreMediaReferences>();
        services.TryAddSingleton<InMemoryChatStore>();
        services.TryAddSingleton<IChatSessionStore>(provider =>
            provider.GetRequiredService<InMemoryChatStore>());
        services.TryAddSingleton<IChatMessageStore>(provider =>
            provider.GetRequiredService<InMemoryChatStore>());
        services.TryAddSingleton<IPlaceholderRegistry, InMemoryPlaceholderRegistry>();
        services.TryAddSingleton<ISecretStore, InMemorySecretStore>();

        return services;
    }

    /// <summary>Registers a default in-memory RAG catalog and cleanup-task store when no host adapter is present.</summary>
    public static IServiceCollection AddLariInMemoryRagCatalogStore(this IServiceCollection services)
    {
        services.TryAddSingleton<InMemoryRagCatalogStore>();
        services.TryAddSingleton<IRagCatalogStore>(provider =>
            provider.GetRequiredService<InMemoryRagCatalogStore>());
        services.TryAddSingleton<InMemoryRagCleanupStore>();
        services.TryAddSingleton<IRagCleanupStore>(provider =>
            provider.GetRequiredService<InMemoryRagCleanupStore>());
        services.TryAddSingleton<IRagSourceSettingsStore, Lari.AI.Runtime.Retrieval.Infrastructure.InMemory.InMemoryRagSourceSettingsStore>();

        return services;
    }
}
