using Lari.AI.Core.Documents.Domain;

namespace Lari.AI.Core.Documents.Ports;

/// <summary>
/// Abstracts the file-reading/parsing logic shared by document upload,
/// preview, and batch import: plain-text extensions are read directly,
/// everything else goes through the registered <see cref="IDocumentParser"/>.
/// </summary>
public interface IDocumentContentExtractor
{
    /// <summary>
    /// Extracts the text and attachments of the document in <paramref name="stream"/>. <paramref name="contentType"/> may be <c>null</c> when unknown.
    /// </summary>
    Task<DocumentContent> ExtractAsync(
        Stream stream,
        string fileName,
        string? contentType,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Tenant-aware extraction. Optional steps such as OCR run only when the
    /// tenant has enabled the matching module. The default implementation
    /// ignores the tenant and calls the tenant-less overload, so existing
    /// implementers keep compiling.
    /// </summary>
    Task<DocumentContent> ExtractAsync(
        string tenantId,
        Stream stream,
        string fileName,
        string? contentType,
        CancellationToken cancellationToken = default)
        => ExtractAsync(stream, fileName, contentType, cancellationToken);
}
