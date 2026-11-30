using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Agents.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Retrieval.EntityExtraction;

/// <summary>
/// Entity extraction that asks for the chat client when a chunk is extracted, not when the host starts. A fresh install has
/// no provider key at start (an administrator adds it later), so extraction being on must not stop the host: until a chat
/// provider is usable the extractor returns no entities and logs one warning; once one is configured the next chunk is
/// extracted. With a tenant the provider is the one the automatic default agent would use for that tenant
/// (<see cref="IDefaultAgentProviderResolver"/>); without one, or when the host pins a default client, the default chat
/// client is used.
/// </summary>
public sealed class LateBoundChatModelEntityExtractor : IEntityExtractor
{
    private readonly IChatClientProvider _chatClients;
    private readonly IDefaultAgentProviderResolver? _resolver;
    private readonly IModelCallUsageRecorder? _usageRecorder;
    private readonly ILogger? _logger;
    private readonly EntityExtractionOptions _options;
    private readonly object _gate = new();
    private IChatClient? _boundClient;
    private ChatModelEntityExtractor? _inner;
    private int _warned;

    /// <summary>
    /// Creates the extractor; the chat client is taken from the provider when the extraction runs.
    /// </summary>
    public LateBoundChatModelEntityExtractor(
        IChatClientProvider chatClients,
        IModelCallUsageRecorder? usageRecorder = null,
        ILogger? logger = null,
        IDefaultAgentProviderResolver? resolver = null,
        EntityExtractionOptions? options = null)
    {
        _options = options ?? new EntityExtractionOptions();
        _chatClients = chatClients;
        _usageRecorder = usageRecorder;
        _logger = logger;
        _resolver = resolver;
    }

    /// <inheritdoc />
    public string Name => "ChatModelEntityExtractor";

    /// <inheritdoc />
    public Task<IReadOnlyList<GraphEntity>> ExtractAsync(string content, CancellationToken cancellationToken = default)
        => ExtractAsync(content, tenantId: null, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<GraphEntity>> ExtractAsync(string content, string? tenantId, CancellationToken cancellationToken)
    {
        var extractor = await ResolveExtractorAsync(tenantId, cancellationToken);
        return extractor is null
            ? Array.Empty<GraphEntity>()
            : await extractor.ExtractAsync(content, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IReadOnlyList<GraphEntity>>> ExtractDocumentAsync(
        IReadOnlyList<string> chunks,
        string? tenantId,
        int maxParallelism,
        CancellationToken cancellationToken)
    {
        var extractor = await ResolveExtractorAsync(tenantId, cancellationToken);
        return extractor is null
            ? chunks.Select(_ => (IReadOnlyList<GraphEntity>)Array.Empty<GraphEntity>()).ToArray()
            : await extractor.ExtractDocumentAsync(chunks, tenantId, maxParallelism, cancellationToken);
    }

    private async ValueTask<ChatModelEntityExtractor?> ResolveExtractorAsync(string? tenantId, CancellationToken cancellationToken)
    {
        var client = await ResolveClientAsync(tenantId, cancellationToken);
        if (client is null)
        {
            if (Interlocked.Exchange(ref _warned, 1) == 0)
            {
                _logger?.LogWarning(
                    "Entity extraction is on but no chat provider is usable yet; chunks are indexed without entities until one is configured (Administration, Modules).");
            }

            return null;
        }

        lock (_gate)
        {
            if (!ReferenceEquals(_boundClient, client) || _inner is null)
            {
                _boundClient = client;
                _inner = new ChatModelEntityExtractor(client, _usageRecorder, _options, _logger);
            }

            return _inner;
        }
    }

    private async ValueTask<IChatClient?> ResolveClientAsync(string? tenantId, CancellationToken cancellationToken)
    {
        // A client the host pinned as the default wins.
        var pinned = _chatClients.GetClient();
        if (pinned is not null || string.IsNullOrWhiteSpace(tenantId) || _resolver is null)
        {
            return pinned;
        }

        var resolution = await _resolver.ResolveAsync(tenantId, cancellationToken);
        return resolution is null
            ? null
            : await _chatClients.GetClientAsync(resolution.Provider, tenantId, cancellationToken);
    }
}
