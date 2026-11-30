using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.DependencyInjection;

public sealed class InMemoryRuntimeStoreExtensionsTests
{
    [Fact]
    public void RegistersGenericRuntimeFallbacksAndSharesTheChatStore()
    {
        var services = new ServiceCollection();
        services.AddLariInMemoryRuntimeStores();

        using var provider = services.BuildServiceProvider();

        Assert.Same(
            provider.GetRequiredService<InMemoryAgentRegistry>(),
            provider.GetRequiredService<IAgentRegistry>());
        Assert.IsType<InMemoryRunStore>(provider.GetRequiredService<IRunStore>());
        Assert.IsType<InMemoryAgentRunEventStore>(provider.GetRequiredService<IAgentRunEventStore>());
        Assert.IsType<InMemoryRunCheckpointStore>(provider.GetRequiredService<IRunCheckpointStore>());
        Assert.IsType<InMemoryRunStepIdempotencyStore>(provider.GetRequiredService<IRunStepIdempotencyStore>());
        Assert.Same(
            provider.GetRequiredService<IChatSessionStore>(),
            provider.GetRequiredService<IChatMessageStore>());
        Assert.IsType<InMemoryChatStore>(provider.GetRequiredService<IChatSessionStore>());
        Assert.NotNull(provider.GetRequiredService<IPlaceholderRegistry>());
        Assert.NotNull(provider.GetRequiredService<ISecretStore>());
    }

    [Fact]
    public void PreservesAHostProvidedAgentRegistry()
    {
        var hostRegistry = new InMemoryAgentRegistry();
        var services = new ServiceCollection();
        services.AddSingleton<IAgentRegistry>(hostRegistry);
        services.AddLariInMemoryRuntimeStores();

        using var provider = services.BuildServiceProvider();

        Assert.Same(hostRegistry, provider.GetRequiredService<IAgentRegistry>());
    }

    [Fact]
    public void RegistersRagCatalogAsOneDefaultSingletonAndPreservesAnOverride()
    {
        var defaultServices = new ServiceCollection();
        defaultServices.AddLariInMemoryRagCatalogStore();
        using var defaultProvider = defaultServices.BuildServiceProvider();

        Assert.Same(
            defaultProvider.GetRequiredService<InMemoryRagCatalogStore>(),
            defaultProvider.GetRequiredService<IRagCatalogStore>());

        var hostCatalog = new InMemoryRagCatalogStore();
        var overrideServices = new ServiceCollection();
        overrideServices.AddSingleton<IRagCatalogStore>(hostCatalog);
        overrideServices.AddLariInMemoryRagCatalogStore();
        using var overrideProvider = overrideServices.BuildServiceProvider();

        Assert.Same(hostCatalog, overrideProvider.GetRequiredService<IRagCatalogStore>());
    }
}
