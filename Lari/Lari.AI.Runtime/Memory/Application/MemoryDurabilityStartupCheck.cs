using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Memory.Application;

/// <summary>The setting of the durable audit check (<c>Memory:Audit:RequireDurable</c>).</summary>
public sealed class MemoryAuditOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Memory:Audit";
    /// <summary>Configuration key of <see cref="RequireDurable"/>.</summary>
    public const string RequireDurableKey = "Memory:Audit:RequireDurable";

    /// <summary>
    /// True (the default): a host with a durable memory component and an in-memory audit store does not start. False lets it start with a
    /// warning; it is meant for a development or test host, because after a restart the memories held by the durable components can
    /// no longer be listed or erased.
    /// </summary>
    public bool RequireDurable { get; set; } = true;

    /// <summary>Binds the <c>Memory:Audit</c> section.</summary>
    public static MemoryAuditOptions FromConfiguration(IConfiguration configuration)
    {
        var options = new MemoryAuditOptions();
        configuration.GetSection(SectionName).Bind(options);
        return options;
    }
}

/// <summary>
/// Refuses to start a host whose memory audit store is the in-process one while a durable memory component is configured (a MongoDB or
/// PostgreSQL full-text backend, a vector store such as Qdrant, the Neo4j graph; every adapter marks itself with
/// <see cref="IDurableMemoryComponent"/>). The audit store is what listing, export and erasure of memories work from: if it is lost
/// on restart, the memories the durable components still hold are orphaned, and a person who asks for erasure cannot be served.
/// </summary>
public sealed class MemoryDurabilityStartupCheck(
    IServiceProvider services,
    MemoryAuditOptions options,
    ILogger<MemoryDurabilityStartupCheck>? logger = null) : IHostedService
{
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var message = Evaluate(CollectDurableComponents(services), services.GetService<IMemoryAuditStore>());
        if (message is null)
        {
            return Task.CompletedTask;
        }

        if (options.RequireDurable)
        {
            throw new InvalidOperationException(message);
        }

        logger?.LogWarning("{Message} {Key} is false, so the host starts anyway.", message, MemoryAuditOptions.RequireDurableKey);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>The refusal message, or null when the host is fine: no durable component, or an audit store that survives a restart.</summary>
    public static string? Evaluate(IReadOnlyCollection<string> durableComponents, IMemoryAuditStore? auditStore)
    {
        if (durableComponents.Count == 0 || auditStore is not InMemoryMemoryAuditStore)
        {
            return null;
        }

        return "The memory audit store is the in-memory one, but this host has durable memory components: "
            + string.Join(", ", durableComponents)
            + ". The audit store is what the listing, export and erasure of a user's memories work from; after a restart an in-memory audit store knows none of the "
            + "memories those components still hold, so they could no longer be listed or erased. Select a durable store for the audit "
            + "(Lari:Persistence:Provider=mongodb or postgresql, or register a durable IMemoryAuditStore), or, only on a development or test host, "
            + $"set {MemoryAuditOptions.RequireDurableKey}=false to start with a warning instead.";
    }

    /// <summary>The names of the registered adapters that mark themselves durable, each once, in a stable order.</summary>
    public static IReadOnlyList<string> CollectDurableComponents(IServiceProvider services)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        void Add(IEnumerable<object> candidates)
        {
            foreach (var candidate in candidates)
            {
                if (candidate is IDurableMemoryComponent durable)
                {
                    names.Add(durable.DurableComponentName);
                }
            }
        }

        Add(services.GetServices<IDurableMemoryComponent>());
        Add(services.GetServices<IMemoryBackend>());
        Add(services.GetServices<IVectorStore>());
        Add(services.GetServices<IVectorStoreFactory>());
        Add(services.GetServices<IGraphStoreFactory>());
        return names.ToArray();
    }
}
