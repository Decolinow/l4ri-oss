using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Memory.Graph.Extraction;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Memory.Graph;

/// <summary>
/// The chat client of the memory graph: the module named in <c>Memory:Graph:Extraction:ChatClient</c> (or <c>Verification:ChatClient</c>)
/// when it is usable, else the client the host pinned as the default, else the tenant's default chat provider. The provider key comes
/// from the provider module of the tenant, never from a key of this feature.
/// </summary>
public sealed class DefaultMemoryGraphChatClientResolver(IChatClientProvider chatClients, IDefaultAgentProviderResolver? defaults = null)
    : IMemoryGraphChatClientResolver
{
    /// <inheritdoc />
    public async ValueTask<IChatClient?> ResolveExactAsync(string clientName, string tenantId, CancellationToken cancellationToken)
        => string.IsNullOrWhiteSpace(clientName) ? null : await chatClients.GetClientAsync(clientName.Trim(), tenantId, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<IChatClient?> ResolveAsync(string? clientName, string tenantId, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(clientName))
        {
            var named = await chatClients.GetClientAsync(clientName.Trim(), tenantId, cancellationToken);
            if (named is not null)
            {
                return named;
            }
        }

        var pinned = chatClients.GetClient();
        if (pinned is not null || string.IsNullOrWhiteSpace(tenantId) || defaults is null)
        {
            return pinned;
        }

        var resolution = await defaults.ResolveAsync(tenantId, cancellationToken);
        return resolution is null ? null : await chatClients.GetClientAsync(resolution.Provider, tenantId, cancellationToken);
    }
}

/// <summary>
/// The recall's view of the memory graph (<c>Memory:Graph:Recall</c>). Registered only when both the graph and the recall switch are on,
/// so a host with either off runs the recall exactly as it was.
/// </summary>
public sealed class MemoryGraphRecall(MemoryGraphOptions options, IMemoryGraphStoreResolver stores) : IMemoryGraphRecall
{
    /// <inheritdoc />
    public bool Enabled => options.Enabled && options.Recall.Enabled;

    /// <inheritdoc />
    public double Boost => options.Recall.Boost;

    /// <inheritdoc />
    public int MaxAdded => options.Recall.MaxAdded;

    /// <inheritdoc />
    public async Task<IReadOnlyList<MemoryGraphRecallHit>> FindAsync(
        string tenantId, string userId, string query, int limit, CancellationToken cancellationToken)
    {
        var handle = await stores.ResolveAsync(tenantId, cancellationToken);
        return handle is null
            ? []
            : await handle.Explorer.FindRelatedMemoriesAsync(tenantId, userId, query, limit, cancellationToken);
    }
}
