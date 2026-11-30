using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;
using System.Text;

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
        ".txt", ".md", ".csv", ".json", ".html"
    };

    private readonly DocumentParsingProvider _parsingProvider;

    /// <summary>Creates the extractor over the parsing provider that handles every format that is not plain text.</summary>
    /// <param name="parsingProvider">Provider that parses the non-plain-text formats (and runs OCR on their images when it is configured to).</param>
    public DefaultDocumentContentExtractor(DocumentParsingProvider parsingProvider)
    {
        _parsingProvider = parsingProvider;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A file with the extension <c>.txt</c>, <c>.md</c>, <c>.csv</c>, <c>.json</c> or <c>.html</c> (case-insensitive) is read as text
    /// (UTF-8, or the encoding of its byte order mark) and returned as it is, with no structure, attachments or metadata; the stream
    /// is left open. Any other extension is parsed by <see cref="DocumentParsingProvider"/> without a tenant, so OCR is not gated by
    /// the tenant's modules. <paramref name="contentType"/> is not used: the decision is made by the file name. An extension no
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
    /// so OCR of embedded images runs only when the <c>tesseract</c> module is enabled for the tenant (when a module enablement store is registered).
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
            using var reader = new StreamReader(
                stream,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true,
                leaveOpen: true);
            var text = await reader.ReadToEndAsync(cancellationToken);
            return new DocumentContent(text);
        }

        return await _parsingProvider.ParseAsync(stream, fileName, tenantId, cancellationToken);
    }
}
