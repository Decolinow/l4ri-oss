using System.Collections.Concurrent;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Reranking;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Memory.Ranking;

/// <summary>Resolves the model reranker of a memory search for one tenant.</summary>
public interface IMemoryRerankerProvider
{
    /// <summary>
    /// The reranker for <paramref name="modelId"/> (the name of a registered chat client; null or empty is the tenant's default chat
    /// client), or <see langword="null"/> when none is available for the tenant. The search then keeps its order.
    /// </summary>
    ValueTask<MemoryRerankerAdapter?> ResolveAsync(string tenantId, string? modelId, CancellationToken cancellationToken = default);
}

/// <summary>
/// The memory reranker is resolved per search and per tenant, like the reranker of a RAG search: the named chat client of the tenant
/// (its provider module and configured model) judges the candidates, a name that does not resolve for the tenant is never replaced by
/// another client, and a host without any chat client provider uses the lexical heuristic reranker.
/// </summary>
public sealed class ChatClientMemoryRerankerProvider : IMemoryRerankerProvider
{
    private readonly IChatClientProvider? _chatClients;
    private readonly IModelCallUsageRecorder? _usageRecorder;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly ConcurrentDictionary<(string Tenant, string Name), byte> _warned = new();

    /// <summary>
    /// Creates the provider; the chat client provider, usage recorder and logger factory are optional.
    /// </summary>
    public ChatClientMemoryRerankerProvider(
        IChatClientProvider? chatClients = null,
        IModelCallUsageRecorder? usageRecorder = null,
        ILoggerFactory? loggerFactory = null)
    {
        _chatClients = chatClients;
        _usageRecorder = usageRecorder;
        _loggerFactory = loggerFactory;
    }

    /// <inheritdoc />
    public async ValueTask<MemoryRerankerAdapter?> ResolveAsync(
        string tenantId, string? modelId, CancellationToken cancellationToken = default)
    {
        if (_chatClients is null)
        {
            return new MemoryRerankerAdapter(new HeuristicReranker());
        }

        var name = string.IsNullOrWhiteSpace(modelId) ? null : modelId.Trim();
        Microsoft.Extensions.AI.IChatClient? client;
        try
        {
            client = await _chatClients.GetClientAsync(name, tenantId, cancellationToken);
        }
        catch (ModuleNotEnabledException)
        {
            client = null;
        }

        if (client is null)
        {
            if (_warned.TryAdd((tenantId, (name ?? string.Empty).ToLowerInvariant()), 0))
            {
                _loggerFactory?.CreateLogger<ChatClientMemoryRerankerProvider>().LogWarning(
                    "The memory reranker chat client '{RerankModelId}' is not available for tenant {TenantId} (not registered, or its module is not enabled); memory searches keep the ranked order without a model rerank.",
                    name ?? "(tenant default)",
                    tenantId);
            }

            return null;
        }

        return new MemoryRerankerAdapter(new ChatModelReranker(
            client, _loggerFactory?.CreateLogger<ChatModelReranker>(), _usageRecorder));
    }
}

/// <summary>A provider that always returns the same adapter (tests, and hosts that bring their own reranker).</summary>
public sealed class FixedMemoryRerankerProvider(MemoryRerankerAdapter? adapter) : IMemoryRerankerProvider
{
    /// <inheritdoc />
    public ValueTask<MemoryRerankerAdapter?> ResolveAsync(string tenantId, string? modelId, CancellationToken cancellationToken = default)
        => new(adapter);
}
