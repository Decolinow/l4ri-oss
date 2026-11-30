using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>Splits text into chunks.</summary>
public interface ITextChunker
{
    /// <summary>
    /// Splits <paramref name="text"/> into chunks of at most <paramref name="maxTokensPerChunk"/> tokens that overlap by <paramref name="overlapTokens"/>.
    /// </summary>
    Task<IEnumerable<TextChunk>> ChunkAsync(
        string text,
        int maxTokensPerChunk,
        int overlapTokens = 0,
        CancellationToken cancellationToken = default);
}
