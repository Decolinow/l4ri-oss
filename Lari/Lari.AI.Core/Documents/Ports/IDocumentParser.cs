using Lari.AI.Core.Documents.Domain;

namespace Lari.AI.Core.Documents.Ports;

/// <summary>Parses documents of some file extensions into text, or into blocks.</summary>
public interface IDocumentParser
{
    /// <summary>Whether the parser handles files with this extension.</summary>
    bool CanParse(string extension);
    /// <summary>Parses the document into plain text and attachments.</summary>
    Task<DocumentContent> ParseAsync(Stream stream, string fileName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Parses the document into blocks. The default implementation returns the text as one paragraph.
    /// </summary>
    Task<DocumentModel> ParseStructuredAsync(Stream stream, string fileName, CancellationToken cancellationToken = default)
    {
        return ParseStructuredAsyncFallback(this, stream, fileName, cancellationToken);
    }

    private static async Task<DocumentModel> ParseStructuredAsyncFallback(
        IDocumentParser parser,
        Stream stream,
        string fileName,
        CancellationToken cancellationToken)
    {
        var content = await parser.ParseAsync(stream, fileName, cancellationToken);
        var blocks = string.IsNullOrWhiteSpace(content.Text)
            ? []
            : new List<Block> { new ParagraphBlock(content.Text) };
        return new DocumentModel(blocks, content.Attachments, content.Metadata);
    }
}
