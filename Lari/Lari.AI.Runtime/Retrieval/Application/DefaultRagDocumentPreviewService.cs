using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Ephemeral, non-indexing preview of a document: parses the file with the
/// same content extractor used by upload/import, chunks it with the exact
/// options the save would use, and attaches deterministic metadata
/// suggestions plus an optional, explicitly requested
/// LLM description suggestion. Never writes to the catalog,
/// vector store, keyword backend, or graph store.
/// </summary>
public sealed class DefaultRagDocumentPreviewService : IRagDocumentPreviewService
{
    private readonly IRagCatalogStore _catalog;
    private readonly IDocumentContentExtractor _contentExtractor;
    private readonly IChunkerFactory _chunkerFactory;
    private readonly IMetadataSuggestionService _metadataSuggestions;
    private readonly ILlmDescriptionSuggestionService _llmDescriptionSuggestions;
    private readonly IRagDocumentPreviewCache _cache;
    private readonly RagDocumentPreviewSettings _previewSettings;
    private readonly RagMetadataSuggestionSettings _suggestionSettings;
    private readonly ILogger<DefaultRagDocumentPreviewService> _logger;
    private readonly IRagServiceFactory? _ragServiceFactory;
    private readonly IVectorStore? _vectorStore;

    /// <summary>Creates the service.</summary>
    public DefaultRagDocumentPreviewService(
        IRagCatalogStore catalog,
        IDocumentContentExtractor contentExtractor,
        IChunkerFactory chunkerFactory,
        IMetadataSuggestionService metadataSuggestions,
        ILlmDescriptionSuggestionService llmDescriptionSuggestions,
        IRagDocumentPreviewCache cache,
        RagDocumentPreviewSettings? previewSettings = null,
        RagMetadataSuggestionSettings? suggestionSettings = null,
        ILogger<DefaultRagDocumentPreviewService>? logger = null,
        IRagServiceFactory? ragServiceFactory = null,
        IVectorStore? vectorStore = null)
    {
        _ragServiceFactory = ragServiceFactory;
        _vectorStore = vectorStore;
        _catalog = catalog;
        _contentExtractor = contentExtractor;
        _chunkerFactory = chunkerFactory;
        _metadataSuggestions = metadataSuggestions;
        _llmDescriptionSuggestions = llmDescriptionSuggestions;
        _cache = cache;
        _previewSettings = previewSettings ?? RagDocumentPreviewSettings.CreateDefault();
        _suggestionSettings = suggestionSettings ?? RagMetadataSuggestionSettings.CreateDefault();
        _logger = logger ?? NullLogger<DefaultRagDocumentPreviewService>.Instance;
    }

    /// <inheritdoc />
    public async ValueTask<RagDocumentPreview> CreatePreviewAsync(
        string tenantId,
        Guid collectionId,
        string fileName,
        string contentType,
        long fileSizeBytes,
        Stream content,
        ChunkingOptions chunkingOptions,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var preview = await CreatePreviewCoreAsync(
                tenantId,
                collectionId,
                fileName,
                contentType,
                fileSizeBytes,
                content,
                chunkingOptions,
                cancellationToken);
            LariDiagnostics.RagPreviewCreatedCounter.Add(1);
            return preview;
        }
        catch (Exception)
        {
            LariDiagnostics.RagPreviewFailedCounter.Add(1);
            throw;
        }
        finally
        {
            LariDiagnostics.RagPreviewDurationHistogram.Record(stopwatch.Elapsed.TotalSeconds);
        }
    }

    private async ValueTask<RagDocumentPreview> CreatePreviewCoreAsync(
        string tenantId,
        Guid collectionId,
        string fileName,
        string contentType,
        long fileSizeBytes,
        Stream content,
        ChunkingOptions chunkingOptions,
        CancellationToken cancellationToken)
    {
        if (!_previewSettings.Enabled)
        {
            throw new InvalidOperationException("Document preview is disabled for this tenant.");
        }

        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new ArgumentException("Provide the file name.", nameof(fileName));
        }

        chunkingOptions.Validate();

        var collection = await _catalog.GetCollectionAsync(collectionId, tenantId, cancellationToken)
            ?? throw new KeyNotFoundException("Collection not found for this tenant.");
        if (!collection.IsEnabled)
        {
            throw new InvalidOperationException("The collection is disabled.");
        }

        // Buffer the file once so its bytes can both be extracted
        // and fingerprinted (SHA-256 of file bytes + chunking config) — the
        // fingerprint is what lets the save later prove it is indexing
        // exactly what was previewed, never a silently different file/config.
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken);
        var fileBytes = buffer.ToArray();
        var fingerprint = ComputeFingerprint(fileBytes, chunkingOptions);

        using var extractionStream = new MemoryStream(fileBytes, writable: false);
        var extracted = await _contentExtractor.ExtractAsync(tenantId, extractionStream, fileName, contentType, cancellationToken);
        var warnings = new List<string>();

        var fullText = extracted.Text ?? string.Empty;
        var text = fullText;
        var truncated = false;
        if (text.Length > _previewSettings.MaxResponseBytes)
        {
            text = text[.._previewSettings.MaxResponseBytes];
            truncated = true;
            warnings.Add("The extracted content was truncated for the preview response.");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("The document has no extractable content.", nameof(content));
        }

        // The semantic chunker embeds with the collection's model, so the preview shows the chunks the save will write.
        DefaultRagService? embedder = null;
        if (chunkingOptions.Strategy == ChunkingStrategyKind.SemanticSimilarity && _ragServiceFactory is not null && _vectorStore is not null)
        {
            embedder = await _ragServiceFactory.CreateAsync(
                _vectorStore,
                tenantId,
                collection.EmbeddingModuleName,
                EmbeddingUsagePurposes.Rag,
                collection.EmbeddingModel,
                cancellationToken) as DefaultRagService;
        }

        var chunker = _chunkerFactory.Create(chunkingOptions, tenantId, embedder?.Embedder, embedder?.EmbeddingModuleName);
        var rawChunks = (await chunker.ChunkAsync(
                text,
                chunkingOptions.MaxTokensPerChunk,
                chunkingOptions.OverlapTokens,
                cancellationToken))
            .Where(chunk => !string.IsNullOrWhiteSpace(chunk.Content))
            .ToArray();

        var previewChunks = new List<RagChunkPreview>(Math.Min(rawChunks.Length, _previewSettings.MaxPreviewChunks));
        for (var index = 0; index < rawChunks.Length && index < _previewSettings.MaxPreviewChunks; index++)
        {
            var chunk = rawChunks[index];
            var chunkContent = chunk.Content;
            var chunkTruncated = false;
            if (chunkContent.Length > _previewSettings.MaxChunkCharacters)
            {
                chunkContent = chunkContent[.._previewSettings.MaxChunkCharacters];
                chunkTruncated = true;
            }

            previewChunks.Add(new RagChunkPreview(
                index,
                chunkContent,
                chunk.TokenCount,
                ReadSectionPath(chunk),
                chunkTruncated));
        }

        if (rawChunks.Length > _previewSettings.MaxPreviewChunks)
        {
            warnings.Add(
                $"Only the first {_previewSettings.MaxPreviewChunks} of {rawChunks.Length} chunks are shown in the preview.");
        }

        if (rawChunks.Length == 0)
        {
            warnings.Add("The document produced no indexable chunks.");
        }

        // The flag must agree with the description route: enabled by the setting AND a chat client resolves for the tenant.
        var llmAvailable = _suggestionSettings.LlmDescriptionEnabled
            && await _llmDescriptionSuggestions.IsAvailableAsync(tenantId, cancellationToken);
        var suggestionResult = _metadataSuggestions.Suggest(
            fileName,
            text,
            _suggestionSettings.MaxKeywords,
            llmAvailable: llmAvailable);
        warnings.AddRange(suggestionResult.Warnings);

        var now = DateTimeOffset.UtcNow;
        var preview = new RagDocumentPreview(
            Guid.CreateVersion7(),
            NormalizeTenant(tenantId),
            fileName.Trim(),
            string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType.Trim(),
            fileSizeBytes,
            text.Length,
            EstimateTokenCount(text),
            truncated,
            rawChunks.Length,
            previewChunks,
            suggestionResult.Suggestions,
            warnings,
            now.AddMinutes(_previewSettings.TtlMinutes));

        await _cache.SetAsync(
            new RagDocumentPreviewCacheEntry(preview, fullText, collectionId, fingerprint, extracted.PageSpans),
            cancellationToken);
        return preview;
    }

    /// <inheritdoc />
    public async ValueTask<RagDocumentPreview?> GetPreviewAsync(
        Guid previewId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var normalizedTenant = NormalizeTenant(tenantId);
        var entry = await _cache.GetAsync(previewId, normalizedTenant, cancellationToken);
        if (entry is null)
        {
            return null;
        }

        if (entry.Preview.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            await _cache.RemoveAsync(previewId, normalizedTenant, cancellationToken);
            return null;
        }

        return entry.Preview;
    }

    /// <inheritdoc />
    public async ValueTask<RagDescriptionSuggestionResult> GenerateDescriptionAsync(
        string tenantId,
        Guid previewId,
        int maxCharacters,
        string? language,
        CancellationToken cancellationToken = default)
    {
        var normalizedTenant = NormalizeTenant(tenantId);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var entry = await _cache.GetAsync(previewId, normalizedTenant, cancellationToken)
                ?? throw new RagPreviewNotFoundException(previewId);
            if (entry.Preview.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                await _cache.RemoveAsync(previewId, normalizedTenant, cancellationToken);
                throw new RagPreviewExpiredException(previewId);
            }

            if (!_suggestionSettings.LlmDescriptionEnabled)
            {
                throw new LlmDescriptionUnavailableException(
                    "LLM description generation is disabled for this tenant.");
            }

            var effectiveMaxCharacters = maxCharacters > 0
                ? Math.Min(maxCharacters, _suggestionSettings.MaxDescriptionCharacters)
                : _suggestionSettings.MaxDescriptionCharacters;

            var llmResult = await _llmDescriptionSuggestions.GenerateAsync(
                tenantId,
                entry.ExtractedText,
                entry.Preview.Suggestions.SuggestedTitle,
                entry.Preview.Suggestions.SuggestedKeywords,
                effectiveMaxCharacters,
                language,
                _suggestionSettings.MaxInputTokens,
                cancellationToken);

            var updatedPreview = entry.Preview with
            {
                Suggestions = entry.Preview.Suggestions with
                {
                    SuggestedDescription = llmResult.Description,
                    DescriptionSource = RagDescriptionSource.Llm
                }
            };
            await _cache.SetAsync(
                new RagDocumentPreviewCacheEntry(
                    updatedPreview, entry.ExtractedText, entry.CollectionId, entry.Fingerprint, entry.PageSpans),
                cancellationToken);

            LariDiagnostics.RagDescriptionGeneratedCounter.Add(
                1,
                new KeyValuePair<string, object?>("model", llmResult.Model));
            _logger.LogInformation(
                "RAG description suggestion generated for tenant {TenantId}, preview {PreviewId}, model {Model}.",
                normalizedTenant,
                previewId,
                llmResult.Model);

            return new RagDescriptionSuggestionResult(
                previewId,
                llmResult.Description,
                llmResult.Confidence,
                llmResult.Evidence,
                llmResult.Model,
                RagDescriptionSource.Llm,
                llmResult.InputTokens,
                llmResult.OutputTokens);
        }
        catch (Exception exception)
        {
            LariDiagnostics.RagDescriptionFailedCounter.Add(1);
            _logger.LogWarning(
                "RAG description suggestion failed for tenant {TenantId}, preview {PreviewId}: {ExceptionType}.",
                normalizedTenant,
                previewId,
                exception.GetType().Name);
            throw;
        }
        finally
        {
            LariDiagnostics.RagDescriptionDurationHistogram.Record(stopwatch.Elapsed.TotalSeconds);
        }
    }

    /// <inheritdoc />
    public async ValueTask<RagPreviewContent> ConsumePreviewAsync(
        string tenantId,
        Guid collectionId,
        Guid previewId,
        byte[] fileBytes,
        ChunkingOptions chunkingOptions,
        CancellationToken cancellationToken = default)
    {
        var normalizedTenant = NormalizeTenant(tenantId);

        // Single-use: whether this call ends up succeeding or throwing a
        // mismatch/expired error, the preview is spent — a caller must
        // request a fresh preview to retry, never resubmit the same id.
        var entry = await _cache.TakeAsync(previewId, normalizedTenant, cancellationToken)
            ?? throw new RagPreviewNotFoundException(previewId);

        if (entry.Preview.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            throw new RagPreviewExpiredException(previewId);
        }

        var expectedFingerprint = ComputeFingerprint(fileBytes, chunkingOptions);
        if (entry.CollectionId != collectionId || entry.Fingerprint != expectedFingerprint)
        {
            throw new RagPreviewMismatchException(previewId);
        }

        return new RagPreviewContent(entry.ExtractedText, entry.PageSpans);
    }

    private static string ComputeFingerprint(byte[] fileBytes, ChunkingOptions options)
    {
        using var incremental = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        incremental.AppendData(fileBytes);
        incremental.AppendData(Encoding.UTF8.GetBytes(
            $"{options.Strategy}|{options.MaxTokensPerChunk}|{options.OverlapTokens}|{options.SemanticBreakpointPercentile}"));
        return Convert.ToHexString(incremental.GetHashAndReset());
    }

    private static string? ReadSectionPath(TextChunk chunk)
        => chunk.Metadata is not null
            && chunk.Metadata.TryGetValue(RagMetadataKeys.SectionPath, out var value)
            && value is not null
            ? value.ToString()
            : null;

    private static int EstimateTokenCount(string text)
        => Math.Max(1, text.Length / 4);

    private static string NormalizeTenant(string tenantId)
        => string.IsNullOrWhiteSpace(tenantId) ? "default" : tenantId.Trim().ToLowerInvariant();
}
