using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Documents.Chunking;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text;

namespace Lari.AI.Documents;

/// <summary>Service-collection registration of the document parsing and chunking module.</summary>
public static class LariDocumentExtensions
{
    /// <summary>
    /// Registers the parsers for PDF, Word, Excel and text files, <see cref="DocumentParserFactory"/> (singleton), the Markdown-aware and the semantic
    /// chunker (transient; <see cref="ITextChunker"/> resolves to the Markdown-aware one), <see cref="IChunkerFactory"/> (singleton, using the
    /// <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/> and <see cref="IEmbeddingUsageTracker"/> when they are registered), <see cref="DocumentParsingProvider"/>
    /// (with the optional OCR service, module enablement store and logger), <see cref="IDocumentContentExtractor"/> and the <c>documents</c> module descriptor
    /// (<see cref="ModuleCategory.DocumentParsing"/>). Registration needs no running service.
    /// </summary>
    /// <param name="services">The service collection to add to.</param>
    /// <returns>The same <paramref name="services"/>, for chaining.</returns>
    public static IServiceCollection AddLariDocumentServices(this IServiceCollection services)
    {
        services.AddSingleton<DocumentParserFactory>();
        services.AddTransient<ITextChunker, MarkdownAwareChunker>();
        services.AddTransient<MarkdownAwareChunker>();

        // Semantic chunker requires IEmbeddingGenerator to be registered
        services.AddTransient<SemanticSimilarityChunker>();

        services.AddSingleton<IChunkerFactory>(sp =>
            new DefaultChunkerFactory(
                sp.GetService<IEmbeddingGenerator<string, Embedding<float>>>(),
                sp.GetService<IEmbeddingUsageTracker>()));

        services.AddTransient<IDocumentParser, PdfParser>();
        services.AddTransient<IDocumentParser, DocxParser>();
        services.AddTransient<IDocumentParser, ExcelParser>();
        services.AddTransient<IDocumentParser, TextParser>();

        services.AddTransient<DocumentParsingProvider>(sp =>
        {
            var factory = sp.GetRequiredService<DocumentParserFactory>();
            var ocrService = sp.GetService<IOcrService>();
            return new DocumentParsingProvider(
                factory,
                ocrService,
                sp.GetService<IModuleEnablementStore>(),
                sp.GetService<ILogger<DocumentParsingProvider>>());
        });

        services.AddTransient<IDocumentContentExtractor, DefaultDocumentContentExtractor>();

        services.AddSingleton(new ModuleDescriptor(
            "documents", ModuleCategory.DocumentParsing, "Document Parsing"));

        return services;
    }
}

/// <summary>
/// Parses a document by its file extension with the parser <see cref="DocumentParserFactory"/> returns, and then, when an <see cref="IOcrService"/> is available,
/// appends the OCR text of the embedded images. The parser output of <c>.docx</c>, <c>.xlsx</c>, <c>.xls</c> and <c>.pdf</c> files is normalised: any failure that is not
/// a cancellation, <see cref="NotSupportedException"/>, <see cref="ArgumentException"/> or <see cref="InvalidDataException"/> becomes an
/// <see cref="InvalidDataException"/> that names the extension. An OCR failure propagates unchanged.
/// </summary>
public class DocumentParsingProvider
{
    private readonly DocumentParserFactory _factory;
    private readonly IOcrService? _ocrService;
    private readonly IModuleEnablementStore? _enablement;
    private readonly ILogger<DocumentParsingProvider>? _logger;

    /// <summary>Name of the module descriptor that gates OCR per tenant.</summary>
    public const string OcrModuleName = "tesseract";

    /// <summary>Creates the provider.</summary>
    /// <param name="factory">Selects the parser of a file extension.</param>
    /// <param name="ocrService">OCR engine for embedded images; when <see langword="null"/> no OCR is done.</param>
    /// <param name="enablement">Module enablement store used to check that the <c>tesseract</c> module is enabled for the tenant; when <see langword="null"/> OCR is not gated.</param>
    /// <param name="logger">Logger for the skipped-OCR message; may be <see langword="null"/>.</param>
    public DocumentParsingProvider(
        DocumentParserFactory factory,
        IOcrService? ocrService = null,
        IModuleEnablementStore? enablement = null,
        ILogger<DocumentParsingProvider>? logger = null)
    {
        _factory = factory;
        _ocrService = ocrService;
        _enablement = enablement;
        _logger = logger;
    }

    /// <summary>Opens the file and parses it without a tenant. No tenant means no OCR: the text of embedded images is not extracted.</summary>
    /// <param name="filePath">Path of the file; its extension selects the parser.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The parsed text, attachments and metadata; OCR does not run, and the <c>ocr</c> metadata entry is <c>skipped_no_tenant</c> when the document has attachments and an OCR service is registered.</returns>
    /// <exception cref="NotSupportedException">No parser handles the file extension.</exception>
    /// <exception cref="InvalidDataException">The file is not a valid <c>.docx</c>, <c>.xlsx</c>, <c>.xls</c> or <c>.pdf</c>.</exception>
    public async Task<DocumentContent> ParseAsync(string filePath, CancellationToken ct = default)
    {
        var ext = Path.GetExtension(filePath);
        var parser = _factory.CreateParser(ext);

        using var stream = File.OpenRead(filePath);
        return await ParseWithOcrAsync(parser, stream, Path.GetFileName(filePath), null, ct);
    }

    /// <summary>Parses a stream without a tenant. No tenant means no OCR: the text of embedded images is not extracted. The stream is not closed by the provider.</summary>
    /// <param name="stream">The document content.</param>
    /// <param name="fileName">File name whose extension selects the parser.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The parsed text, attachments and metadata; OCR does not run, and the <c>ocr</c> metadata entry is <c>skipped_no_tenant</c> when the document has attachments and an OCR service is registered.</returns>
    /// <exception cref="NotSupportedException">No parser handles the file extension.</exception>
    /// <exception cref="InvalidDataException">The content is not a valid <c>.docx</c>, <c>.xlsx</c>, <c>.xls</c> or <c>.pdf</c>.</exception>
    public async Task<DocumentContent> ParseAsync(
        Stream stream,
        string fileName,
        CancellationToken ct = default)
    {
        var extension = Path.GetExtension(fileName);
        var parser = _factory.CreateParser(extension);

        return await ParseWithOcrAsync(parser, stream, fileName, null, ct);
    }

    /// <summary>
    /// Parses a stream on behalf of a tenant. OCR runs only when an OCR service is registered and, when an
    /// enablement store exists, the <c>tesseract</c> module is enabled for the tenant. A <see langword="null"/> or blank tenant is the same as no tenant:
    /// OCR is skipped and the <c>ocr</c> metadata entry is <c>skipped_no_tenant</c>.
    /// </summary>
    public async Task<DocumentContent> ParseAsync(
        Stream stream,
        string fileName,
        string? tenantId,
        CancellationToken ct = default)
    {
        var extension = Path.GetExtension(fileName);
        var parser = _factory.CreateParser(extension);

        return await ParseWithOcrAsync(parser, stream, fileName, tenantId, ct);
    }

    // Office and PDF parsers surface a corrupt or non-Office input as different third-party exception types
    // (Open XML SDK, ExcelDataReader, the PDF library). They all become InvalidDataException so that every
    // ingestion route can answer one stable client error. Only the parser call is wrapped: an OCR engine
    // failure keeps propagating unchanged.
    private static readonly HashSet<string> StableErrorExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".xlsx", ".xls", ".pdf"
    };

    private static async Task<DocumentContent> ParseWithStableErrorsAsync(
        IDocumentParser parser,
        Stream stream,
        string fileName,
        CancellationToken ct)
    {
        try
        {
            return await parser.ParseAsync(stream, fileName, ct);
        }
        catch (Exception exception)
            when (exception is not (OperationCanceledException
                    or NotSupportedException
                    or ArgumentException
                    or InvalidDataException)
                && StableErrorExtensions.Contains(Path.GetExtension(fileName)))
        {
            throw new InvalidDataException(
                $"The file is not a valid '{Path.GetExtension(fileName).ToLowerInvariant()}' document.",
                exception);
        }
    }

    private async ValueTask<bool> IsOcrEnabledAsync(string? tenantId, CancellationToken ct)
    {
        // OCR needs a tenant: without one (null or blank) nothing can say the module is enabled, so it never runs.
        // With a tenant but no enablement store the modules cannot be checked and OCR is not gated.
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return false;
        }

        if (_enablement is null)
        {
            return true;
        }

        var record = await _enablement.GetAsync(tenantId, OcrModuleName, ct);
        return record.IsEnabled;
    }

    private async Task<DocumentContent> ParseWithOcrAsync(
        IDocumentParser parser,
        Stream stream,
        string fileName,
        string? tenantId,
        CancellationToken ct)
    {
        var result = await ParseWithStableErrorsAsync(parser, stream, fileName, ct);

        if (_ocrService != null && result.Attachments?.Count > 0)
        {
            if (!await IsOcrEnabledAsync(tenantId, ct))
            {
                _logger?.LogDebug(
                    "OCR skipped for '{FileName}': {Reason}.",
                    fileName,
                    string.IsNullOrWhiteSpace(tenantId)
                        ? "no tenant was given"
                        : $"module '{OcrModuleName}' is not enabled for the tenant");
                var metadata = result.Metadata is null
                    ? new Dictionary<string, object>()
                    : new Dictionary<string, object>(result.Metadata);
                metadata["ocr"] = string.IsNullOrWhiteSpace(tenantId) ? "skipped_no_tenant" : "skipped_module_disabled";
                return result with { Metadata = metadata };
            }

            var ocrText = new StringBuilder();
            ocrText.AppendLf("\n--- OCR Extracted Text ---");

            foreach (var attachment in result.Attachments)
            {
                if (attachment.ContentType.StartsWith("image/"))
                {
                    var imageBytes = Convert.FromBase64String(attachment.DataBase64);
                    var extracted = await _ocrService.ExtractTextAsync(imageBytes, attachment.ContentType, ct);
                    if (!string.IsNullOrWhiteSpace(extracted))
                    {
                        ocrText.AppendLf($"\n[OCR from {attachment.Name}]:");
                        ocrText.AppendLf(extracted);
                    }
                }
            }

            var combinedText = result.Text + ocrText.ToString();
            // The OCR text is appended after the parsed text, so the page spans of the parsed text stay valid.
            return result with { Text = combinedText };
        }

        return result;
    }
}
