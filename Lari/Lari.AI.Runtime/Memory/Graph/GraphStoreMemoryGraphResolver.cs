using System.Runtime.CompilerServices;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Memory.Graph;

/// <summary>
/// Resolves the memory graph of a tenant through the graph storage binding: the cluster of the tenant's active graph storage module
/// for the capability <c>memory-graph</c>, so a tenant can keep the memory graph on another cluster than its document graph. A tenant
/// whose storage module holds no memory graph (the default in-process graph store has none) gets <see langword="null"/>: the entity
/// mode is unavailable and the memory map, which comes from the audit store, still works.
/// </summary>
public sealed class GraphStoreMemoryGraphResolver(IGraphStoreResolver graphStores) : IMemoryGraphStoreResolver
{
    /// <summary>The capability name a graph store module declares to hold a memory graph.</summary>
    public const string Capability = "memory-graph";

    // One explorer per backend instance: the resolver caches the handle of a tenant, and the explorer holds no state of its own.
    private readonly ConditionalWeakTable<MemoryGraphBackend, MemoryGraphStoreHandle> _handles = new();

    /// <inheritdoc />
    public async ValueTask<MemoryGraphStoreHandle?> ResolveAsync(string tenantId, CancellationToken cancellationToken)
    {
        var handle = await graphStores.ResolveAsync(tenantId, Capability, cancellationToken);
        if (handle.MemoryGraph is not { } backend)
        {
            return null;
        }

        return _handles.GetValue(
            backend,
            key => new MemoryGraphStoreHandle(key.Store, new RecordBackedMemoryGraphExplorer(key.Records), key.StoreKind));
    }
}
