using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Fusion;
using Lari.AI.Runtime.Retrieval.Reranking;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Builds the fusion/reranking components described by a
/// <see cref="HybridSearchConfig"/>.
/// </summary>
public sealed class HybridRetrievalComponentFactory : IHybridRetrievalComponentFactory
{
    private readonly IChatClient? _chatClient;
    private readonly IChatClientProvider? _chatClients;
    private readonly IDefaultAgentProviderResolver? _defaultProvider;
    private readonly ConcurrentDictionary<(string TenantId, string Name), byte> _unavailableWarned = new();
    private readonly ILoggerFactory? _loggerFactory;
    private readonly IModelCallUsageRecorder? _usageRecorder;

    /// <summary>Creates the factory; the chat client serves the reranker and is optional.</summary>
    public HybridRetrievalComponentFactory(
        IChatClient? chatClient = null,
        ILoggerFactory? loggerFactory = null,
        IModelCallUsageRecorder? usageRecorder = null)
    {
        _chatClient = chatClient;
        _loggerFactory = loggerFactory;
        _usageRecorder = usageRecorder;
    }

    /// <summary>
    /// Resolves the chat model of a <see cref="RerankerKind.ChatModel"/> reranker per search and per tenant through
    /// <paramref name="chatClients"/> (the name is <see cref="HybridSearchConfig.RerankModelId"/>; without one, the host default, and
    /// on a host that pins none, the tenant's default provider from <paramref name="defaultProvider"/>).
    /// </summary>
    public HybridRetrievalComponentFactory(
        IChatClientProvider chatClients,
        ILoggerFactory? loggerFactory = null,
        IModelCallUsageRecorder? usageRecorder = null,
        IDefaultAgentProviderResolver? defaultProvider = null)
        : this((IChatClient?)null, loggerFactory, usageRecorder)
    {
        _chatClients = chatClients;
        _defaultProvider = defaultProvider;
    }

    /// <inheritdoc />
    public IFusionStrategy CreateFusion(HybridSearchConfig config)
        => config.FusionType switch
        {
            FusionStrategyKind.WeightedLinear => new WeightedLinearFusion(
                new Dictionary<string, double>
                {
                    ["vector"] = config.WeightVector,
                    ["keyword"] = config.WeightKeyword,
                    ["graph"] = config.WeightGraph
                }),
            FusionStrategyKind.GraphVector => new GraphVectorFusion(config.WeightVector, config.WeightGraph),
            _ => new ReciprocalRankFusion(config.RrfK)
        };

    /// <inheritdoc />
    public IReranker? CreateReranker(HybridSearchConfig config)
    {
        if (!config.RerankerEnabled || config.RerankerKind == RerankerKind.None)
        {
            return null;
        }

        return config.RerankerKind switch
        {
            RerankerKind.Heuristic => new HeuristicReranker(),
            RerankerKind.ChatModel => CreateChatModelReranker(
                _chatClients is not null ? _chatClients.GetClient(NormalizeName(config)) : _chatClient, config),
            _ => null
        };
    }

    /// <inheritdoc />
    public async ValueTask<IReranker?> CreateRerankerAsync(
        HybridSearchConfig config,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        if (config.RerankerKind != RerankerKind.ChatModel || !config.RerankerEnabled)
        {
            return CreateReranker(config);
        }

        var name = NormalizeName(config);
        IChatClient? client;
        if (_chatClients is null)
        {
            // A captured client cannot be selected by name: a configured model is never replaced by the host default.
            client = name is null ? _chatClient : null;
        }
        else
        {
            try
            {
                client = await _chatClients.GetClientAsync(name, tenantId, cancellationToken);
                // Providers configured per tenant leave the host without a default client: without a model name the tenant's
                // default provider serves, as it does for agents and entity extraction.
                if (client is null && name is null && _defaultProvider is not null
                    && await _defaultProvider.ResolveAsync(tenantId, cancellationToken) is { } resolution)
                {
                    client = await _chatClients.GetClientAsync(resolution.Provider, tenantId, cancellationToken);
                }
            }
            catch (ModuleNotEnabledException)
            {
                client = null;
            }
        }

        if (client is null && name is not null)
        {
            WarnUnavailableOnce(tenantId, name);
        }

        return CreateChatModelReranker(client, config);
    }

    private ChatModelReranker? CreateChatModelReranker(IChatClient? client, HybridSearchConfig config)
        => client is null
            ? null
            : new ChatModelReranker(
                client,
                _loggerFactory?.CreateLogger<ChatModelReranker>(),
                _usageRecorder,
                boundedOutput: config.RerankBoundedOutput,
                languageNeutralPrompt: config.RerankLanguageNeutralPrompt);

    private static string? NormalizeName(HybridSearchConfig config)
        => string.IsNullOrWhiteSpace(config.RerankModelId) ? null : config.RerankModelId.Trim();

    private void WarnUnavailableOnce(string tenantId, string name)
    {
        if (_unavailableWarned.TryAdd((tenantId, name.ToLowerInvariant()), 0))
        {
            _loggerFactory?.CreateLogger<HybridRetrievalComponentFactory>().LogWarning(
                "Reranker chat client '{RerankModelId}' is not available for tenant {TenantId} (not registered or its module is not enabled); " +
                "searches keep the fused order without reranking.",
                name,
                tenantId);
        }
    }
}
