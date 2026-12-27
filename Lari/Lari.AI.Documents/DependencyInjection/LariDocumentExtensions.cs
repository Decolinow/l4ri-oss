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
                sp.GetService<IEmbeddingUsageTracker>(),
                sp.GetService<IModelCallUsageRecorder>()));

        services.AddTransient<IDocumentParser, PdfParser>();
        services.AddTransient<IDocumentParser, DocxParser>();
        services.AddTransient<IDocumentParser, ExcelParser>();
        services.AddTransient<IDocumentParser, TextParser>();
        services.AddTransient<IDocumentParser, HtmlParser>();
        services.AddTransient<IDocumentParser, PptxParser>();
        services.AddTransient<IDocumentParser, ImageParser>();

        services.AddTransient<DocumentParsingProvider>(sp =>
        {
            var factory = sp.GetRequiredService<DocumentParserFactory>();
            var ocrService = sp.GetService<IOcrService>();
            return new DocumentParsingProvider(
                factory,
                ocrService,
                sp.GetService<IModuleEnablementStore>(),
                sp.GetService<ILogger<DocumentParsingProvider>>(),
                sp.GetService<IOcrFallbackService>(),
                sp.GetService<DocumentOcrOptions>());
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
    private readonly IOcrFallbackService? _fallback;
    private readonly DocumentOcrOptions _ocrOptions;

    /// <summary>Name of the module descriptor that gates OCR per tenant.</summary>
    public const string OcrModuleName = "tesseract";

    /// <summary>Creates the provider.</summary>
    /// <param name="factory">Selects the parser of a file extension.</param>
    /// <param name="ocrService">OCR engine for embedded images; when <see langword="null"/> no OCR is done.</param>
    /// <param name="enablement">Module enablement store used to check that the <c>tesseract</c> module is enabled for the tenant; when <see langword="null"/> OCR is not gated.</param>
    /// <param name="logger">Logger for the skipped-OCR message; may be <see langword="null"/>.</param>
    /// <param name="fallback">Reads the images the OCR engine read poorly, for tenants OCR runs for; may be <see langword="null"/>.</param>
    /// <param name="ocrOptions">When the fallback is asked; <see langword="null"/> keeps the defaults.</param>
    public DocumentParsingProvider(
        DocumentParserFactory factory,
        IOcrService? ocrService = null,
        IModuleEnablementStore? enablement = null,
        ILogger<DocumentParsingProvider>? logger = null,
        IOcrFallbackService? fallback = null,
        DocumentOcrOptions? ocrOptions = null)
    {
        _fallback = fallback;
        _ocrOptions = ocrOptions ?? new DocumentOcrOptions();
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
        ".docx", ".xlsx", ".xls", ".pdf", ".pptx"
    };

    private static async Task<DocumentContent> ParseWithStableErrorsAsync(
        IDocumentParser parser,
        Stream stream,
        string fileName,
        CancellationToken ct)
    {
        // ExcelDataReader also reads the old binary format, so a workbook of that format saved as .xlsx is still parsed:
        // only a failure of such a file is reported as a password problem.
        var compoundFile = await IsCompoundOfficeFileAsync(stream, fileName, ct);
        if (compoundFile && !Path.GetExtension(fileName).Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            throw PasswordProtected(null);
        }

        try
        {
            return await parser.ParseAsync(stream, fileName, ct);
        }
        catch (Exception exception) when (IsPasswordFailure(exception) || (compoundFile && exception is not OperationCanceledException))
        {
            throw PasswordProtected(exception);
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

    // A password-protected .docx, .xlsx or .pptx is stored as an OLE compound file instead of a ZIP package, and so is a
    // file of the old binary formats saved under the new extension.
    private static readonly byte[] CompoundFileHeader = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    private static async ValueTask<bool> IsCompoundOfficeFileAsync(Stream stream, string fileName, CancellationToken ct)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        if (extension is not (".docx" or ".xlsx" or ".pptx") || !stream.CanSeek)
        {
            return false;
        }

        var start = stream.Position;
        var header = new byte[CompoundFileHeader.Length];
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        stream.Position = start;
        return read == header.Length && header.AsSpan().SequenceEqual(CompoundFileHeader);
    }

    private static bool IsPasswordFailure(Exception exception)
    {
        var name = exception.GetType().Name;
        return name.Contains("Password", StringComparison.Ordinal) || name.Contains("Encrypted", StringComparison.Ordinal);
    }

    private const int MaxListedDoubtfulValues = 20;
    private const int MaxListedLines = 20;
    private const int MaxQuotedCharacters = 200;

    // Text read from an image goes inside a bracketed warning: it must not be able to close it, or its own quotes, or start a line.
    private static string Quotable(string text)
    {
        var safe = new string(text.Select(c => c switch
        {
            '[' => '(',
            ']' => ')',
            '"' => '\'',
            _ when char.IsControl(c) || c is '\u2028' or '\u2029' => ' ',
            _ => c,
        }).ToArray());
        return safe.Length <= MaxQuotedCharacters ? safe : safe[..MaxQuotedCharacters] + "...";
    }

    // Every OCR reading says where it came from, so the answer can say so too. Warnings are added only for an unsure reading.
    internal const string SourceNote = "[Read by OCR from an image. Say in your answer that you read this from an image.]";

    private static InvalidDataException PasswordProtected(Exception? inner) => new(
        "The file is password protected or saved in an old format. Remove the password, save it again and upload it.",
        inner);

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

            // The header and the per-image markers are written only for an image that gave text, so a document of blank
            // images is not made to look as if it had OCR content. One image that cannot be read does not abort the file:
            // the text of the others stays and the metadata says the OCR is partial.
            var ocrText = new StringBuilder();
            var failedImages = 0;
            var fallbackCalls = 0;
            var fallbackImages = 0;
            var doubtfulValues = 0;
            var lowLines = 0;

            foreach (var attachment in result.Attachments)
            {
                if (!attachment.ContentType.StartsWith("image/", StringComparison.Ordinal))
                {
                    continue;
                }

                string? extracted = null;
                float? confidence = null;
                IReadOnlyList<string> doubtful = [];
                IReadOnlyList<OcrLine> unsureLines = [];
                var turned = false;
                var byFallback = false;
                var failed = false;
                byte[]? imageBytes = null;
                try
                {
                    imageBytes = Convert.FromBase64String(attachment.DataBase64);
                    var recognition = await _ocrService.RecognizeAsync(imageBytes, attachment.ContentType, ct);
                    (extracted, confidence, doubtful) = (recognition.Text, recognition.Confidence, recognition.DoubtfulValues);
                    unsureLines = [.. recognition.Lines.Where(line => line.Confidence < _ocrOptions.MinConfidence)];
                    turned = recognition.QuarterTurns != 0;
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    failed = true;
                    _logger?.LogWarning(exception, "OCR failed for image '{ImageName}' of '{FileName}'; the other images are kept.", attachment.Name, fileName);
                }

                var poor = failed || string.IsNullOrWhiteSpace(extracted) || confidence < _ocrOptions.MinConfidence || doubtful.Count > 0;
                if (poor && _fallback is not null && imageBytes is not null && !string.IsNullOrWhiteSpace(tenantId)
                    && imageBytes.Length >= _ocrOptions.MinFallbackImageBytes && fallbackCalls < _ocrOptions.MaxFallbackImages)
                {
                    fallbackCalls++;
                    try
                    {
                        if (await _fallback.ReadAsync(tenantId, imageBytes, attachment.ContentType, ct) is { } read && !string.IsNullOrWhiteSpace(read))
                        {
                            extracted = read;
                            failed = false;
                            doubtful = [];
                            unsureLines = [];
                            byFallback = true;
                            fallbackImages++;
                        }
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        _logger?.LogWarning(exception, "The OCR fallback failed for image '{ImageName}' of '{FileName}'; the local reading is kept.", attachment.Name, fileName);
                    }
                }

                if (failed)
                {
                    failedImages++;
                    continue;
                }

                if (string.IsNullOrWhiteSpace(extracted))
                {
                    continue;
                }

                if (ocrText.Length == 0)
                {
                    ocrText.AppendLf("\n--- OCR Extracted Text ---");
                }

                ocrText.AppendLf($"\n[OCR from {attachment.Name}]:");
                ocrText.AppendLf(extracted);
                if (byFallback)
                {
                    ocrText.AppendLf($"[OCR warning: the local reading of {attachment.Name} was unsure, so this text was transcribed by a vision model and may be wrong.]");
                }
                else
                {
                    if (turned)
                    {
                        ocrText.AppendLf($"[OCR warning: {attachment.Name} had to be turned to be read; the text may be wrong.]");
                    }

                    if (unsureLines.Count > 0)
                    {
                        lowLines += unsureLines.Count;
                        ocrText.AppendLf($"[OCR warning: lines of {attachment.Name} read with low confidence: "
                            + string.Join("; ", unsureLines.Take(MaxListedLines).Select(line => FormattableString.Invariant($"\"{Quotable(line.Text)}\" ({(int)MathF.Round(line.Confidence * 100)}%)")))
                            + ". Tell the person to check them against the image.]");
                    }
                    else if (confidence < _ocrOptions.MinConfidence)
                    {
                        ocrText.AppendLf($"[OCR warning: {attachment.Name} was read with low confidence. Tell the person to check the text against the image.]");
                    }
                }

                if (doubtful.Count > 0)
                {
                    doubtfulValues += doubtful.Count;
                    ocrText.AppendLf($"[OCR warning: uncertain values in {attachment.Name}: {string.Join(", ", doubtful.Take(MaxListedDoubtfulValues).Select(Quotable))}. "
                        + "Tell the person to check them against the image before using them.]");
                }
            }

            if (ocrText.Length > 0)
            {
                ocrText.AppendLf("\n" + SourceNote);
            }

            // The OCR text is appended after the parsed text, so the page spans of the parsed text stay valid.
            var combined = result with { Text = result.Text + ocrText };
            if (failedImages == 0 && fallbackImages == 0 && doubtfulValues == 0 && lowLines == 0)
            {
                return combined;
            }

            var ocrMetadata = result.Metadata is null
                ? new Dictionary<string, object>()
                : new Dictionary<string, object>(result.Metadata);
            if (failedImages > 0)
            {
                ocrMetadata["ocr"] = "partial";
            }

            if (fallbackImages > 0)
            {
                ocrMetadata["ocrFallbackImages"] = fallbackImages;
            }

            if (doubtfulValues > 0)
            {
                ocrMetadata["ocrDoubtfulValues"] = doubtfulValues;
            }

            if (lowLines > 0)
            {
                ocrMetadata["ocrLowConfidenceLines"] = lowLines;
            }

            return combined with { Metadata = ocrMetadata };
        }

        return result;
    }
}
