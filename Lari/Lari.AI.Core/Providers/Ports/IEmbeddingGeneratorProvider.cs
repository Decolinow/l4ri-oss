using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Providers.Ports;

/// <summary>
/// Resolves an <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/> for a
/// specific tenant. Mirrors <see cref="IChatClientProvider"/> for chat clients.
/// </summary>
public interface IEmbeddingGeneratorProvider
{
    /// <summary>
    /// Gets the default (host-wide) embedding generator.
    /// </summary>
    IEmbeddingGenerator<string, Embedding<float>> GetGenerator();

    /// <summary>
    /// Gets a tenant-resolved embedding generator for the specified module.
    /// Falls back to the default generator if tenant resolution is not available.
    /// </summary>
    ValueTask<IEmbeddingGenerator<string, Embedding<float>>> GetGeneratorAsync(
        string? moduleName,
        string? tenantId,
        CancellationToken cancellationToken = default);
}
