using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Memory.Graph;
using Lari.AI.Runtime.Memory.Graph.Extraction;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the memory graph (<c>Memory:Graph:*</c>).</summary>
public static class MemoryGraphServiceExtensions
{
    /// <summary>
    /// Binds <c>Memory:Graph</c> and registers the memory graph. The settings are validated at start: a value outside its range stops
    /// the host with a message that names the key. With <c>Memory:Graph:Enabled</c> off (the default) only what a delete needs is
    /// registered: no save hook, no extractor, no worker and no reconciliation exists, so a save never queues a job and nothing calls a
    /// model. With it on, the hook queues a job per saved memory and the worker extracts it.
    /// </summary>
    /// <remarks>
    /// The job store defaults to an in-process one; a durable host registers the MongoDB or PostgreSQL store before this call. The graph
    /// store comes from the graph storage module of the tenant (capability <c>memory-graph</c>); without one the jobs are skipped as
    /// disabled and the memory map still works.
    /// </remarks>
    public static IServiceCollection AddLariMemoryGraph(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = MemoryGraphOptions.FromConfiguration(configuration);
        var vocabulary = options.Validate();
        services.TryAddSingleton(options);
        services.TryAddSingleton(vocabulary);

        services.TryAddSingleton<IMemoryGraphJobStore, InMemoryMemoryGraphJobStore>();
        services.TryAddSingleton<IMemoryGraphJobQueue>(provider => provider.GetRequiredService<IMemoryGraphJobStore>());
        services.TryAddSingleton<IMemoryGraphStoreResolver>(provider =>
            provider.GetService<IGraphStoreResolver>() is { } graphStores
                ? new GraphStoreMemoryGraphResolver(graphStores)
                : new NoMemoryGraphStoreResolver());

        // Erasing is registered either way: a memory saved while the graph was on is still deleted with its graph after it is turned off.
        services.TryAddSingleton<IMemoryGraphErasure>(provider => new MemoryGraphErasure(
            provider.GetRequiredService<IMemoryGraphJobStore>(),
            provider.GetRequiredService<IMemoryGraphStoreResolver>(),
            provider.GetService<ILogger<MemoryGraphErasure>>()));

        if (!options.Enabled)
        {
            return services;
        }

        services.TryAddSingleton<IMemoryGraphChatClientResolver>(provider => new DefaultMemoryGraphChatClientResolver(
            provider.GetRequiredService<Lari.AI.Core.Providers.Ports.IChatClientProvider>(),
            provider.GetService<IDefaultAgentProviderResolver>()));
        // The tenant memory policy over the host settings: provider, model, verification mode, threshold and the per-tenant switch.
        services.TryAddSingleton<IMemoryGraphSettingsResolver>(provider => new MemoryGraphSettingsResolver(
            provider.GetRequiredService<IMemoryGraphChatClientResolver>(),
            options,
            provider.GetService<IMemoryPolicyStore>(),
            provider.GetService<ILogger<MemoryGraphSettingsResolver>>()));
        services.TryAddSingleton<IMemoryGraphExtractor>(provider => new GroundedMemoryGraphExtractor(
            provider.GetRequiredService<IMemoryGraphChatClientResolver>(),
            options,
            vocabulary,
            provider.GetService<IModelCallUsageRecorder>(),
            provider.GetService<ILogger<GroundedMemoryGraphExtractor>>(),
            provider.GetRequiredService<IMemoryGraphSettingsResolver>(),
            provider.GetService<Lari.AI.Core.Prompts.Ports.IPromptCatalog>()));
        services.TryAddSingleton<IMemoryGraphSaveHook>(provider => new MemoryGraphSaveHook(
            provider.GetRequiredService<IMemoryGraphJobQueue>(),
            provider.GetRequiredService<IMemoryGraphExtractor>(),
            clock: null,
            settings: provider.GetRequiredService<IMemoryGraphSettingsResolver>()));

        services.AddSingleton<IHostedService>(provider => new MemoryGraphExtractionService(
            provider.GetRequiredService<IMemoryGraphJobStore>(),
            provider.GetRequiredService<IMemoryGraphExtractor>(),
            provider.GetRequiredService<IMemoryService>(),
            provider.GetRequiredService<IMemoryGraphStoreResolver>(),
            options,
            provider.GetService<ILogger<MemoryGraphExtractionService>>(),
            tenants: provider.GetService<ITenantStore>()));
        services.AddSingleton<IHostedService>(provider => new MemoryGraphReconciliationService(
            provider.GetRequiredService<IMemoryGraphJobStore>(),
            provider.GetRequiredService<IMemoryGraphStoreResolver>(),
            provider.GetRequiredService<IMemoryService>(),
            options,
            provider.GetService<ITenantStore>(),
            provider.GetService<ILogger<MemoryGraphReconciliationService>>()));

        if (options.Recall.Enabled)
        {
            services.TryAddSingleton<IMemoryGraphRecall>(provider => new MemoryGraphRecall(
                options, provider.GetRequiredService<IMemoryGraphStoreResolver>()));
        }

        return services;
    }

    private sealed class NoMemoryGraphStoreResolver : IMemoryGraphStoreResolver
    {
        public ValueTask<MemoryGraphStoreHandle?> ResolveAsync(string tenantId, CancellationToken cancellationToken)
            => ValueTask.FromResult<MemoryGraphStoreHandle?>(null);
    }
}
