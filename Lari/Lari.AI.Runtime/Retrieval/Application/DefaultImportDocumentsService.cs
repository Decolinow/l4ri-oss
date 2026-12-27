using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Default batch import pipeline: use content already extracted by the API,
/// or parse legacy raw-text items with the first <see cref="IDocumentParser"/>
/// that supports their extension, then delegate chunking/embedding/vector
/// upsert/graph ingest/catalog records to
/// <see cref="IRagManagementService"/> with the requested
/// <see cref="ChunkingOptions"/>. A strategy the runtime cannot honor (e.g.
/// semantic similarity without an embedding generator) falls back to the
/// default strategy and surfaces a per-file warning.
/// Tenant <see cref="RagImportSettings"/> (batch size, file size, allowed
/// extensions) are enforced per R4.2.
/// </summary>
public sealed class DefaultImportDocumentsService : IImportDocumentsService
{
    private readonly IRagManagementService _management;
    private readonly IReadOnlyList<IDocumentParser> _parsers;
    private readonly IRagImportSettingsStore? _settingsStore;
    private readonly ILogger<DefaultImportDocumentsService> _logger;

    /// <summary>Creates the service over the management service and the document parsers.</summary>
    public DefaultImportDocumentsService(
        IRagManagementService management,
        IEnumerable<IDocumentParser> parsers,
        IRagImportSettingsStore? settingsStore = null,
        ILogger<DefaultImportDocumentsService>? logger = null)
    {
        _management = management;
        _parsers = parsers.ToArray();
        _settingsStore = settingsStore;
        _logger = logger ?? NullLogger<DefaultImportDocumentsService>.Instance;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ImportDocumentResult>> ImportAsync(
        Guid collectionId,
        string tenantId,
        IReadOnlyList<RagImportItem> items,
        ChunkingOptions chunkingOptions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(chunkingOptions);
        chunkingOptions.Validate();
        if (items.Count == 0)
        {
            throw new ArgumentException(
                "Provide at least one document to import.",
                nameof(items));
        }

        var settings = _settingsStore is null
            ? RagImportSettings.CreateDefault(tenantId)
            : await _settingsStore.GetAsync(tenantId, cancellationToken);
        if (items.Count > settings.MaxUploadBatchSize)
        {
            throw new ArgumentException(
                $"The batch exceeds the maximum of {settings.MaxUploadBatchSize} documents allowed per import.",
                nameof(items));
        }

        var results = new ImportDocumentResult[items.Count];
        for (var index = 0; index < items.Count; index++)
        {
            results[index] = await ImportOneAsync(
                collectionId,
                tenantId,
                items[index],
                chunkingOptions,
                settings,
                cancellationToken);
        }

        return results;
    }

    private async Task<ImportDocumentResult> ImportOneAsync(
        Guid collectionId,
        string tenantId,
        RagImportItem item,
        ChunkingOptions chunkingOptions,
        RagImportSettings settings,
        CancellationToken cancellationToken)
    {
        var fileName = item.FileName;
        try
        {
            var extension = Path.GetExtension(fileName);
            if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrEmpty(extension))
            {
                throw new InvalidOperationException(
                    "The file name must include an extension.");
            }

            if (!settings.AllowedExtensions.Contains(
                    extension,
                    StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"The '{extension}' extension is not allowed for import.");
            }

            var maxBytes = settings.MaxFileSizeMb * 1024L * 1024L;
            if (item.ContentSize is { } contentSize && contentSize > maxBytes)
            {
                throw new InvalidOperationException(
                    $"The file exceeds the maximum size of {settings.MaxFileSizeMb} MB.");
            }

            string content;
            IReadOnlyList<Lari.AI.Core.Documents.Domain.SourceSpan>? pageSpans = null;
            if (item.ContentAlreadyExtracted)
            {
                content = item.Content;
                pageSpans = item.PageSpans;
            }
            else
            {
                var parser = _parsers.FirstOrDefault(candidate => candidate.CanParse(extension))
                    ?? throw new InvalidOperationException(
                        $"No parser is available for '{extension}' files.");

                await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(item.Content));
                var parsed = await parser.ParseAsync(stream, fileName, cancellationToken);
                content = parsed.Text;
                pageSpans = parsed.PageSpans;
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                throw new InvalidOperationException(
                    "The document has no extractable content.");
            }

            var command = new SaveRagDocumentCommand(
                Path.GetFileNameWithoutExtension(fileName),
                null,
                [],
                3,
                fileName,
                string.IsNullOrWhiteSpace(item.ContentType)
                    ? "application/octet-stream"
                    : item.ContentType.Trim(),
                content,
                item.ContentSize,
                CountLogicalLines(content),
                pageSpans,
                item.Source,
                item.SourceAccess);

            RagDocumentRecord document;
            string? warning = null;
            try
            {
                document = await _management.AddDocumentAsync(
                    collectionId,
                    tenantId,
                    command,
                    chunkingOptions,
                    cancellationToken);
            }
            catch (NotSupportedException exception)
            {
                _logger.LogWarning(
                    exception,
                    "Chunking strategy '{Strategy}' is unavailable for '{FileName}'; falling back to the default strategy.",
                    chunkingOptions.Strategy,
                    fileName);
                warning = $"{exception.Message} Falling back to the default chunking strategy.";
                document = await _management.AddDocumentAsync(
                    collectionId,
                    tenantId,
                    command,
                    chunkingOptions with
                    {
                        Strategy = ChunkingStrategyKind.MarkdownAware
                    },
                    cancellationToken);
            }

            return new ImportDocumentResult(
                fileName,
                true,
                document.Id,
                document.ChunkIds.Count,
                warning,
                Status: document.Status);
        }
        catch (RagDuplicateDocumentException duplicate)
        {
            // The collection already holds this content: the file is not imported again, the others of the batch go on.
            return new ImportDocumentResult(
                fileName,
                false,
                Error: duplicate.Message,
                Code: RagDuplicateDocumentException.Code,
                ExistingDocumentId: duplicate.ExistingDocumentId);
        }
        catch (Exception exception)
        {
            return new ImportDocumentResult(
                fileName,
                false,
                Error: exception.Message);
        }
    }

    private static long CountLogicalLines(string? content)
    {
        if (string.IsNullOrEmpty(content)) return 0;
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var lineBreaks = normalized.Count(character => character == '\n');
        return normalized.EndsWith('\n') ? lineBreaks : lineBreaks + 1;
    }
}
