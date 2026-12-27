using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Tells how many numbers an embedding model returns, by embedding one short fixed text. Used before a collection is created, so a
/// wrong vector size is refused then and not when the first document is indexed. The module and model are chosen as for a collection:
/// an empty module follows the host default, and a host default the tenant has not enabled falls back to the host generator.
/// </summary>
public sealed class EmbeddingDimensionProbe
{
    private const string SampleText = "dimension check";

    private readonly IEmbeddingGenerator<string, Embedding<float>> _defaultGenerator;
    private readonly IEmbeddingGeneratorProvider? _provider;
    private readonly string? _defaultModuleName;

    /// <param name="defaultGenerator">The host embedding generator.</param>
    /// <param name="provider">Resolves the generator of a module for a tenant; without it the host generator is measured.</param>
    /// <param name="defaultModuleName">Module of a collection that pins none (<c>Rag:DefaultEmbeddingModule</c>).</param>
    public EmbeddingDimensionProbe(
        IEmbeddingGenerator<string, Embedding<float>> defaultGenerator,
        IEmbeddingGeneratorProvider? provider = null,
        string? defaultModuleName = null)
    {
        _defaultGenerator = defaultGenerator;
        _provider = provider;
        _defaultModuleName = string.IsNullOrWhiteSpace(defaultModuleName) ? null : defaultModuleName.Trim();
    }

    /// <summary>The vector size of the model. A module the caller names that is not enabled throws <see cref="ModuleNotEnabledException"/>.</summary>
    public async Task<int> MeasureAsync(
        string tenantId,
        string? embeddingModuleName = null,
        string? embeddingModelId = null,
        CancellationToken cancellationToken = default)
    {
        var implicitModule = string.IsNullOrWhiteSpace(embeddingModuleName);
        var module = implicitModule ? _defaultModuleName : embeddingModuleName!.Trim();

        var generator = _defaultGenerator;
        if (_provider is not null)
        {
            try
            {
                generator = await _provider.GetGeneratorAsync(module, tenantId, cancellationToken);
            }
            catch (ModuleNotEnabledException) when (implicitModule && _defaultModuleName is not null)
            {
                // Same fallback the retrieval service makes for a collection that pins no module.
            }
        }

        var options = string.IsNullOrWhiteSpace(embeddingModelId)
            ? null
            : new EmbeddingGenerationOptions { ModelId = embeddingModelId.Trim() };
        var embeddings = await generator.GenerateAsync([SampleText], options, cancellationToken);
        var size = embeddings.Count > 0 ? embeddings[0].Vector.Length : 0;
        return size > 0 ? size : throw new InvalidOperationException("The embedding model returned no vector.");
    }
}
