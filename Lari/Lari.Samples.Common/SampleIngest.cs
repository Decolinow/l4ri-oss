using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.Common;

/// <summary>A RAG collection a sample created: its id and its name (the name is what agents and tools pass).</summary>
public sealed record SampleCollection(Guid Id, string Name);

/// <summary>One file to ingest: its name (the extension picks the parser) and its bytes.</summary>
public sealed record SampleFile(string FileName, byte[] Content)
{
    /// <summary>Reads one file from disk.</summary>
    public static SampleFile FromPath(string path)
        => new(Path.GetFileName(path), File.ReadAllBytes(path));
}

/// <summary>
/// The outcome for one file of <see cref="SampleIngest.IngestAsync"/>. A failed file carries a stable
/// <see cref="ErrorCode"/> and never the text of a parser exception, which can echo document content.
/// </summary>
/// <param name="FileName">The file name as given.</param>
/// <param name="Succeeded">True when the document was extracted, chunked and indexed.</param>
/// <param name="DocumentId">The catalog id of the document (null on failure). Random, so keep it out of printed output.</param>
/// <param name="ChunkCount">The number of chunks indexed.</param>
/// <param name="ErrorCode"><c>document_malformed</c>, <c>archive_rejected</c> (the archive guard refused a zip bomb or a too large archive), <c>unsupported_format</c>, <c>empty_document</c>, <c>file_too_large</c>, <c>extension_not_allowed</c> or <c>import_refused</c>; null on success.</param>
/// <param name="Warning">A non-fatal note from the import service (for example a chunking fallback).</param>
/// <param name="ExtractionMetadata">The metadata the extractor returned, as text (for example <c>ocr = skipped_module_disabled</c>).</param>
/// <param name="PageCount">The number of distinct source pages the extractor reported (0 for formats without pages).</param>
/// <param name="TextLength">The length of the extracted text.</param>
public sealed record IngestedFile(
    string FileName,
    bool Succeeded,
    Guid? DocumentId,
    int ChunkCount,
    string? ErrorCode,
    string? Warning,
    IReadOnlyDictionary<string, string> ExtractionMetadata,
    int PageCount,
    int TextLength);

/// <summary>
/// The ingest path the retrieval examples share: create a collection, extract each file with the tenant-aware
/// <see cref="IDocumentContentExtractor"/> (OCR runs only when the <c>tesseract</c> module is enabled for the tenant),
/// then chunk, embed and index it through <see cref="IImportDocumentsService"/> with the page spans the extractor
/// reported, so chunks carry <c>pageStart</c>, <c>pageEnd</c>, <c>charStart</c> and <c>charEnd</c> where the format has them.
/// It repeats public library calls and is a sample convenience, not a library API.
/// </summary>
public static class SampleIngest
{
    /// <summary>
    /// Creates a collection through <see cref="IRagManagementService"/>. The vector store module must be enabled for the
    /// tenant (<c>EnableSampleModulesAsync(tenant, "in-memory-vector")</c>) and, for keyword search, the host must have
    /// been built with <c>Rag:Keyword:AllowProcessLocalIndex = true</c> in <see cref="SampleOptions.Configuration"/>.
    /// </summary>
    public static async Task<SampleCollection> CreateCollectionAsync(
        IServiceProvider services,
        string name,
        string? description = null,
        HybridSearchConfig? hybridSearch = null,
        int embeddingDimensions = BagOfWordsEmbeddingGenerator.Dimensions,
        string tenantId = SampleHostDefaults.TenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        var management = services.GetRequiredService<IRagManagementService>();
        var record = await management.CreateCollectionAsync(
            tenantId,
            new SaveRagCollectionCommand(name, description, embeddingDimensions, HybridSearch: hybridSearch),
            cancellationToken).ConfigureAwait(false);
        return new SampleCollection(record.Id, record.Name);
    }

    /// <summary>Reads every file of <paramref name="folder"/> that matches <paramref name="searchPattern"/>, in ordinal name order.</summary>
    public static IReadOnlyList<SampleFile> ReadFolder(string folder, string searchPattern = "*")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        return Directory.EnumerateFiles(folder, searchPattern)
            .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
            .Select(SampleFile.FromPath)
            .ToList();
    }

    /// <summary>
    /// Extracts and indexes each file, one at a time, in the order given. A file that cannot be extracted or imported is
    /// reported and does not stop the others.
    /// </summary>
    public static async Task<IReadOnlyList<IngestedFile>> IngestAsync(
        IServiceProvider services,
        SampleCollection collection,
        IEnumerable<SampleFile> files,
        ChunkingOptions? chunking = null,
        string tenantId = SampleHostDefaults.TenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(files);
        var extractor = services.GetRequiredService<IDocumentContentExtractor>();
        var import = services.GetRequiredService<IImportDocumentsService>();
        chunking ??= new ChunkingOptions { Strategy = ChunkingStrategyKind.MarkdownAware, MaxTokensPerChunk = 200 };

        var results = new List<IngestedFile>();
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(await IngestOneAsync(extractor, import, collection, file, chunking, tenantId, cancellationToken)
                .ConfigureAwait(false));
        }

        return results;
    }

    private static async Task<IngestedFile> IngestOneAsync(
        IDocumentContentExtractor extractor,
        IImportDocumentsService import,
        SampleCollection collection,
        SampleFile file,
        ChunkingOptions chunking,
        string tenantId,
        CancellationToken cancellationToken)
    {
        AI.Core.Documents.Domain.DocumentContent content;
        try
        {
            await using var stream = new MemoryStream(file.Content, writable: false);
            content = await extractor.ExtractAsync(tenantId, stream, file.FileName, ContentTypeOf(file.FileName), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InvalidDataException exception)
        {
            // A corrupt file and a refused archive are both InvalidDataException. The guard has its own messages, which tell them apart;
            // the message itself is never kept.
            return Failed(file, IsArchiveGuardMessage(exception.Message) ? "archive_rejected" : "document_malformed");
        }
        catch (NotSupportedException)
        {
            return Failed(file, "unsupported_format");
        }

        var metadata = (content.Metadata ?? new Dictionary<string, object>())
            .ToDictionary(pair => pair.Key, pair => pair.Value?.ToString() ?? string.Empty, StringComparer.Ordinal);
        var pages = content.PageSpans?.Where(span => span.Page.HasValue).Select(span => span.Page!.Value).Distinct().Count() ?? 0;
        if (string.IsNullOrWhiteSpace(content.Text))
        {
            return Failed(file, "empty_document") with { ExtractionMetadata = metadata };
        }

        var results = await import.ImportAsync(
            collection.Id,
            tenantId,
            [new RagImportItem(
                file.FileName,
                ContentTypeOf(file.FileName),
                content.Text,
                file.Content.Length,
                ContentAlreadyExtracted: true,
                PageSpans: content.PageSpans)],
            chunking,
            cancellationToken).ConfigureAwait(false);
        var result = results[0];
        return new IngestedFile(
            file.FileName,
            result.Succeeded,
            result.DocumentId,
            result.ChunkCount,
            result.Succeeded ? null : ImportErrorCode(result.Error),
            result.Warning,
            metadata,
            pages,
            content.Text.Length);
    }

    // The archive guard (Lari.AI.Documents ZipBombGuard) throws InvalidDataException with one of these phrases; it has no type or code of its own.
    private static bool IsArchiveGuardMessage(string message)
        => message.Contains("compression ratio", StringComparison.Ordinal)
            || message.Contains("uncompressed size", StringComparison.Ordinal)
            || message.Contains("inflates beyond", StringComparison.Ordinal)
            || message.Contains("compressed entries", StringComparison.Ordinal);

    // The import service's own messages (not a parser's) name the reason; they are mapped to a stable code.
    private static string ImportErrorCode(string? error)
        => error switch
        {
            not null when error.Contains("exceeds the maximum size", StringComparison.Ordinal) => "file_too_large",
            not null when error.Contains("not allowed for import", StringComparison.Ordinal) => "extension_not_allowed",
            _ => "import_refused"
        };

    private static IngestedFile Failed(SampleFile file, string code)
        => new(file.FileName, false, null, 0, code, null, new Dictionary<string, string>(), 0, 0);

    private static string ContentTypeOf(string fileName)
        => Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".md" or ".markdown" => "text/markdown",
            ".txt" => "text/plain",
            ".pdf" => "application/pdf",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            _ => "application/octet-stream"
        };
}
