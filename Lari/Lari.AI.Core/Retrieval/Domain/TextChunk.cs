namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// A piece of text produced by an <see cref="Ports.ITextChunker"/>.
/// </summary>
/// <param name="Content">The chunk text.</param>
/// <param name="TokenCount">Tokens in the chunk.</param>
/// <param name="Metadata">Metadata of the chunk, such as its section path; <c>null</c> for none.</param>
public record TextChunk(string Content, int TokenCount, IDictionary<string, object>? Metadata = null);
