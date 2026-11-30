using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Modules.Domain;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// The default <see cref="IRagServiceFactory"/>: creates retrieval services with the embedding generator of the provider, or the default generator.
/// </summary>
public sealed class DefaultRagServiceFactory : IRagServiceFactory
{
    private readonly IEmbeddingGenerator<string, Embedding<float>> _defaultEmbeddingGenerator;
    private readonly IEmbeddingGeneratorProvider? _embeddingGeneratorProvider;
    private readonly IEmbeddingUsageTracker? _usageTracker;
    private readonly string? _defaultEmbeddingModuleName;
    private readonly ILogger<DefaultRagServiceFactory>? _logger;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _warnedTenants = new(StringComparer.Ordinal);

    /// <param name="defaultEmbeddingModuleName">
    /// Module that serves a collection or memory which pins no embedding module (host setting <c>Rag:DefaultEmbeddingModule</c>).
    /// Empty keeps the host-default generator. The module must be enabled for the tenant.
    /// </param>
    public DefaultRagServiceFactory(
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        IEmbeddingGeneratorProvider? embeddingGeneratorProvider = null,
        IEmbeddingUsageTracker? usageTracker = null,
        string? defaultEmbeddingModuleName = null,
        ILogger<DefaultRagServiceFactory>? logger = null)
    {
        _logger = logger;
        _defaultEmbeddingGenerator = embeddingGenerator;
        _embeddingGeneratorProvider = embeddingGeneratorProvider;
        _usageTracker = usageTracker;
        _defaultEmbeddingModuleName = string.IsNullOrWhiteSpace(defaultEmbeddingModuleName)
            ? null
            : defaultEmbeddingModuleName.Trim();
    }

    /// <inheritdoc />
    public IRagService Create(IVectorStore vectorStore)
        => new DefaultRagService(vectorStore, _defaultEmbeddingGenerator, _usageTracker);

    /// <inheritdoc />
    public ValueTask<IRagService> CreateAsync(
        IVectorStore vectorStore,
        string? tenantId,
        string? embeddingModuleName = null,
        CancellationToken cancellationToken = default)
        => CreateCoreAsync(vectorStore, tenantId, embeddingModuleName, null, null, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IRagService> CreateAsync(
        IVectorStore vectorStore,
        string? tenantId,
        string? embeddingModuleName,
        EmbeddingUsagePurposes purposes,
        CancellationToken cancellationToken = default)
        => CreateCoreAsync(vectorStore, tenantId, embeddingModuleName, purposes, null, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IRagService> CreateAsync(
        IVectorStore vectorStore,
        string? tenantId,
        string? embeddingModuleName,
        EmbeddingUsagePurposes purposes,
        string? embeddingModelId,
        CancellationToken cancellationToken = default)
        => CreateCoreAsync(vectorStore, tenantId, embeddingModuleName, purposes, embeddingModelId, cancellationToken);

    private async ValueTask<IRagService> CreateCoreAsync(
        IVectorStore vectorStore,
        string? tenantId,
        string? embeddingModuleName,
        EmbeddingUsagePurposes? purposes,
        string? embeddingModelId,
        CancellationToken cancellationToken)
    {
        // A collection that pins no embedding module uses the host-configured default module, when there is one. That choice is
        // implicit: a tenant that has not enabled the module (only the seeded tenant has) must not fail every call, so it falls
        // back to the host generator. A module the collection pins explicitly is never replaced.
        var implicitDefault = string.IsNullOrWhiteSpace(embeddingModuleName) && _defaultEmbeddingModuleName is not null;
        embeddingModuleName = string.IsNullOrWhiteSpace(embeddingModuleName)
            ? _defaultEmbeddingModuleName
            : embeddingModuleName;

        if (_embeddingGeneratorProvider is null || string.IsNullOrWhiteSpace(tenantId))
        {
            return new DefaultRagService(
                vectorStore,
                Pin(_defaultEmbeddingGenerator, embeddingModelId),
                _usageTracker,
                tenantId,
                embeddingModuleName,
                purposes);
        }

        IEmbeddingGenerator<string, Embedding<float>> generator;
        try
        {
            generator = await _embeddingGeneratorProvider.GetGeneratorAsync(
                embeddingModuleName,
                tenantId,
                cancellationToken);
        }
        catch (ModuleNotEnabledException) when (implicitDefault)
        {
            if (_warnedTenants.TryAdd(tenantId, true))
            {
                _logger?.LogWarning(
                    "Rag:DefaultEmbeddingModule {Module} is not enabled for tenant {TenantId}; its collections and memories that pin no embedding module use the host embedding generator instead. Enable the module for the tenant to use it.",
                    embeddingModuleName,
                    tenantId);
            }

            return new DefaultRagService(vectorStore, Pin(_defaultEmbeddingGenerator, embeddingModelId), _usageTracker, tenantId, null, purposes);
        }

        return new DefaultRagService(
            vectorStore,
            Pin(generator, embeddingModelId),
            _usageTracker,
            tenantId,
            embeddingModuleName,
            purposes);
    }

    private static IEmbeddingGenerator<string, Embedding<float>> Pin(
        IEmbeddingGenerator<string, Embedding<float>> generator, string? modelId)
        => string.IsNullOrWhiteSpace(modelId) ? generator : new ModelPinnedEmbeddingGenerator(generator, modelId.Trim());
}

/// <summary>Sends a fixed model id with every embedding request, so a tenant's chosen model is used whatever the module is set to.</summary>
internal sealed class ModelPinnedEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner, string modelId)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
{
    public override Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        options = options is null ? new EmbeddingGenerationOptions { ModelId = modelId } : options.Clone();
        options.ModelId = modelId;
        return base.GenerateAsync(values, options, cancellationToken);
    }
}
