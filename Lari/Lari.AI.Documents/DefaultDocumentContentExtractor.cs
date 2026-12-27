using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;

namespace Lari.AI.Documents;

/// <summary>
/// Shared file-reading/parsing logic extracted from
/// <c>RagAdminController</c> and <c>DefaultImportDocumentsService</c>:
/// plain-text extensions are read directly, everything else goes through
/// <see cref="DocumentParsingProvider"/>.
/// </summary>
public sealed class DefaultDocumentContentExtractor : IDocumentContentExtractor
{
    private static readonly HashSet<string> PlainTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".csv", ".json"
    };

    private static readonly HashSet<string> HtmlExtensions = new(StringComparer.OrdinalIgnoreCase) { ".html", ".htm" };

    private readonly DocumentParsingProvider _parsingProvider;

    /// <summary>Creates the extractor over the parsing provider that handles every format that is not plain text.</summary>
    /// <param name="parsingProvider">Provider that parses the non-plain-text formats (and runs OCR on their images when it is configured to).</param>
    public DefaultDocumentContentExtractor(DocumentParsingProvider parsingProvider)
    {
        _parsingProvider = parsingProvider;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A file with the extension <c>.txt</c>, <c>.md</c>, <c>.csv</c> or <c>.json</c> (case-insensitive) is read as text and returned as it
    /// is, with no structure or attachments: the encoding is the one of its byte order mark, else strict UTF-8, else Windows-1252
    /// (<c>metadata["encoding"]</c> says which); the stream is left open. A <c>.html</c> or <c>.htm</c> file is parsed by
    /// <see cref="HtmlParser"/> into the text a reader sees, without scripts, styles or navigation and with character references decoded. Any other extension is parsed by <see cref="DocumentParsingProvider"/> without a tenant, so OCR does not run. <paramref name="contentType"/> is not used: the decision is made by the file name. An extension no
    /// parser handles raises <see cref="NotSupportedException"/>; a corrupt <c>.docx</c>, <c>.xlsx</c>, <c>.xls</c> or <c>.pdf</c> raises <see cref="InvalidDataException"/>.
    /// </remarks>
    public Task<DocumentContent> ExtractAsync(
        Stream stream,
        string fileName,
        string? contentType,
        CancellationToken cancellationToken = default)
        => ExtractCoreAsync(null, stream, fileName, cancellationToken);

    /// <inheritdoc/>
    /// <remarks>
    /// Same as the overload without a tenant, except that <paramref name="tenantId"/> is passed to <see cref="DocumentParsingProvider"/>,
    /// so OCR of embedded images runs only for a tenant: when a module enablement store is registered the <c>tesseract</c> module must be enabled for it.
    /// </remarks>
    public Task<DocumentContent> ExtractAsync(
        string tenantId,
        Stream stream,
        string fileName,
        string? contentType,
        CancellationToken cancellationToken = default)
        => ExtractCoreAsync(tenantId, stream, fileName, cancellationToken);

    private async Task<DocumentContent> ExtractCoreAsync(
        string? tenantId,
        Stream stream,
        string fileName,
        CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(fileName);
        if (PlainTextExtensions.Contains(extension))
        {
            var (text, encoding) = await TextDecoding.ReadAsync(stream, cancellationToken);
            return new DocumentContent(text, null, new Dictionary<string, object> { ["encoding"] = encoding });
        }

        if (HtmlExtensions.Contains(extension))
        {
            return await new HtmlParser().ParseAsync(stream, fileName, cancellationToken);
        }

        return await _parsingProvider.ParseAsync(stream, fileName, tenantId, cancellationToken);
    }
}
