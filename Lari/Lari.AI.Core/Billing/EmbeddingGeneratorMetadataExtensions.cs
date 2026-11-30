using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Billing;

/// <summary>
/// Resolves the embedding generator's provider name for billing attribution.
/// All Lari embedding generators expose their <see cref="EmbeddingGeneratorMetadata"/>
/// through the standard <see cref="IEmbeddingGenerator.GetService"/> extension point
/// (same convention as the Microsoft.Extensions.AI base <c>EmbeddingGenerator</c>).
/// Used for default (unpinned) usage attribution so records are always priced.
/// </summary>
public static class EmbeddingGeneratorMetadataExtensions
{
    /// <summary>
    /// Returns the provider name the generator reports in its metadata; <c>null</c> when it reports none.
    /// </summary>
    public static string? GetProviderName(IEmbeddingGenerator<string, Embedding<float>> generator)
    {
        if (generator.GetService(typeof(EmbeddingGeneratorMetadata)) is EmbeddingGeneratorMetadata metadata
            && !string.IsNullOrWhiteSpace(metadata.ProviderName))
        {
            return metadata.ProviderName;
        }

        return null;
    }
}
