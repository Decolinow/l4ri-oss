using Lari.AI.Api.Security;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Tenant-scoped administration of RAG collections, documents, ingestion previews, imports and search under <c>api/admin/rag</c>.
/// Every action requires the <c>lari.knowledge.manage</c> permission (<c>403</c> <c>permission_required</c> without it) and a tenant
/// claim (<c>401</c> without it); everything is scoped to the caller's tenant, so another tenant's ids answer <c>404</c>.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.KnowledgeManage)]
[RequireTenantClaim]
[Route("api/admin/rag")]
public sealed class RagAdminController : ControllerBase
{
    private readonly IRagCatalogStore _catalog;
    private readonly IRagManagementService _management;
    private readonly IDocumentContentExtractor _contentExtractor;
    private readonly IImportDocumentsService _import;
    private readonly IRagImportSettingsStore _settingsStore;
    private readonly IRagDocumentPreviewService _preview;
    private readonly IRagPolicyStore _policies;
    private readonly IRagInspectionService? _inspection;

    internal const int MaxInspectionPageSize = 100;
    internal const int MaxInspectionEntities = 50;
    internal const int MaxInspectionNeighbors = 25;
    internal const int MaxInspectionOffset = 100_000;

    /// <summary>Creates the controller.</summary>
    /// <param name="catalog">Read access to collections and documents of the tenant.</param>
    /// <param name="management">Collection, document and search operations (indexing, retry, graph rebuild, deletion).</param>
    /// <param name="contentExtractor">Extracts text and page spans from uploaded files.</param>
    /// <param name="import">Batch import of several files into a collection.</param>
    /// <param name="settingsStore">Tenant import limits (batch size, file size, allowed extensions).</param>
    /// <param name="preview">Creates, consumes and describes upload previews.</param>
    /// <param name="policies">RAG policies, used as the default source of chunking options.</param>
    /// <param name="inspection">Graph and chunk inspection; when <see langword="null"/> the inspection routes answer <c>501</c>.</param>
    public RagAdminController(
        IRagCatalogStore catalog,
        IRagManagementService management,
        IDocumentContentExtractor contentExtractor,
        IImportDocumentsService import,
        IRagImportSettingsStore settingsStore,
        IRagDocumentPreviewService preview,
        IRagPolicyStore policies,
        IRagInspectionService? inspection = null)
    {
        _policies = policies;
        _inspection = inspection;
        _catalog = catalog;
        _management = management;
        _contentExtractor = contentExtractor;
        _import = import;
        _settingsStore = settingsStore;
        _preview = preview;
    }

    /// <summary><c>GET api/admin/rag/collections</c>. Lists the collections of the caller's tenant.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with the collections.</returns>
    [HttpGet("collections")]
    public async Task<IActionResult> ListCollections(
        CancellationToken cancellationToken)
        => Ok(await _catalog.ListCollectionsAsync(TenantId, cancellationToken));

    /// <summary><c>POST api/admin/rag/collections</c>. Creates a collection (the name is trimmed; embedding dimensions default to the host default when omitted).</summary>
    /// <param name="request">The collection to create.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>201</c> with the collection (location is <see cref="ListDocuments"/>); <c>400</c> <c>{ message }</c> for invalid input or a duplicate name.</returns>
    [HttpPost("collections")]
    public async Task<IActionResult> CreateCollection(
        [FromBody] SaveRagCollectionRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var collection = await _management.CreateCollectionAsync(
                TenantId,
                request.ToCommand(),
                cancellationToken);
            return CreatedAtAction(
                nameof(ListDocuments),
                new { collectionId = collection.Id },
                collection);
        }
        catch (Exception exception)
            when (exception is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>PUT api/admin/rag/collections/{collectionId}</c>. Updates a collection; a <see langword="null"/> optional field in the body leaves the
    /// stored setting unchanged. Changing the embedding module or model of a collection that already holds documents is refused.
    /// </summary>
    /// <param name="collectionId">Collection id (a GUID route segment).</param>
    /// <param name="request">The new values.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <c>200</c> with the collection; <c>404</c> when it does not exist in the tenant; <c>409</c> <c>{ code: "rag_embedding_change_refused", message }</c>
    /// for a refused embedding change; <c>400</c> <c>{ message }</c> for invalid input.
    /// </returns>
    [HttpPut("collections/{collectionId:guid}")]
    public async Task<IActionResult> UpdateCollection(
        Guid collectionId,
        [FromBody] SaveRagCollectionRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var collection = await _management.UpdateCollectionAsync(
                collectionId,
                TenantId,
                request.ToCommand(),
                cancellationToken);
            return collection is null ? NotFound() : Ok(collection);
        }
        catch (RagEmbeddingChangeRefusedException exception)
        {
            return Conflict(new
            {
                code = RagEmbeddingChangeRefusedException.ErrorCode,
                message = exception.Message
            });
        }
        catch (Exception exception)
            when (exception is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary><c>DELETE api/admin/rag/collections/{collectionId}</c>. Deletes a collection of the caller's tenant.</summary>
    /// <param name="collectionId">Collection id (a GUID route segment).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>204</c> when deleted; <c>404</c> when it does not exist in the tenant.</returns>
    [HttpDelete("collections/{collectionId:guid}")]
    public async Task<IActionResult> DeleteCollection(
        Guid collectionId,
        CancellationToken cancellationToken)
        => await _management.DeleteCollectionAsync(
            collectionId,
            TenantId,
            cancellationToken)
            ? NoContent()
            : NotFound();

    /// <summary>
    /// The Graph tab of a collection: the summary of its graph and one page of its documents with their entity counts. Answers 200 with
    /// <c>graphAvailable: false</c> when the tenant has no graph store that can explore (the documents still come from the catalog).
    /// </summary>
    [HttpGet("collections/{collectionId:guid}/graph")]
    public async Task<IActionResult> CollectionGraph(
        Guid collectionId,
        [FromQuery] int offset = 0,
        [FromQuery] int limit = 25,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > MaxInspectionPageSize) return BadRequest(new { message = $"limit must be between 1 and {MaxInspectionPageSize}." });
        if (offset is < 0 or > MaxInspectionOffset) return BadRequest(new { message = $"offset must be between 0 and {MaxInspectionOffset}." });
        if (_inspection is null) return InspectionUnavailable();

        var view = await _inspection.GetCollectionGraphAsync(TenantId, collectionId, offset, limit, cancellationToken);
        return view is null ? NotFound() : Ok(view);
    }

    /// <summary>One document of the Graph tab: a page of its chunks (text excerpt from the vector store) and its top entities.</summary>
    [HttpGet("documents/{documentId:guid}/graph")]
    public async Task<IActionResult> DocumentGraph(
        Guid documentId,
        [FromQuery] int chunkOffset = 0,
        [FromQuery] int chunkLimit = 50,
        [FromQuery] int entityLimit = 25,
        CancellationToken cancellationToken = default)
    {
        if (chunkLimit is < 1 or > MaxInspectionPageSize) return BadRequest(new { message = $"chunkLimit must be between 1 and {MaxInspectionPageSize}." });
        if (chunkOffset is < 0 or > MaxInspectionOffset) return BadRequest(new { message = $"chunkOffset must be between 0 and {MaxInspectionOffset}." });
        if (entityLimit is < 1 or > MaxInspectionEntities) return BadRequest(new { message = $"entityLimit must be between 1 and {MaxInspectionEntities}." });
        if (_inspection is null) return InspectionUnavailable();

        var view = await _inspection.GetDocumentGraphAsync(TenantId, documentId, chunkOffset, chunkLimit, entityLimit, cancellationToken);
        return view is null ? NotFound() : Ok(view);
    }

    /// <summary>
    /// One chunk: its text, its embedding record, the entities it mentions and its neighbours. The raw vector is returned only with
    /// <c>includeVector=true</c> and only for a collection of at most 4,096 dimensions.
    /// </summary>
    [HttpGet("documents/{documentId:guid}/chunks/{chunkIndex:int}")]
    public async Task<IActionResult> Chunk(
        Guid documentId,
        int chunkIndex,
        [FromQuery] int neighborLimit = 10,
        [FromQuery] bool includeVector = false,
        CancellationToken cancellationToken = default)
    {
        if (neighborLimit is < 1 or > MaxInspectionNeighbors) return BadRequest(new { message = $"neighborLimit must be between 1 and {MaxInspectionNeighbors}." });
        if (_inspection is null) return InspectionUnavailable();

        var view = await _inspection.GetChunkAsync(TenantId, documentId, chunkIndex, neighborLimit, includeVector, cancellationToken);
        return view is null ? NotFound() : Ok(view);
    }

    private ObjectResult InspectionUnavailable()
        => StatusCode(StatusCodes.Status501NotImplemented, new { message = "The RAG inspection is not available on this host." });

    /// <summary><c>GET api/admin/rag/collections/{collectionId}/documents</c>. Lists the documents of a collection.</summary>
    /// <param name="collectionId">Collection id (a GUID route segment).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <c>200</c> with the documents (id, title, description, tags, importance, file name, content type, size, line count, status, chunk counts and progress,
    /// error and warning, <c>graphRebuildRunning</c>, timestamps; never the content); <c>404</c> when the collection does not exist in the tenant.
    /// </returns>
    [HttpGet("collections/{collectionId:guid}/documents")]
    public async Task<IActionResult> ListDocuments(
        Guid collectionId,
        CancellationToken cancellationToken)
    {
        if (await _catalog.GetCollectionAsync(
                collectionId,
                TenantId,
                cancellationToken) is null)
        {
            return NotFound();
        }

        var documents = await _catalog.ListDocumentsAsync(
            collectionId,
            TenantId,
            cancellationToken);
        return Ok(documents.Select(document => ToDocumentResponse(document)));
    }

    /// <summary>
    /// <c>POST api/admin/rag/collections/{collectionId}/documents</c>. Adds a text document with the default chunking. A collection holds one document per
    /// content: a duplicate answers <c>409</c> unless <paramref name="replace"/> is set, in which case the existing document is updated in place.
    /// </summary>
    /// <param name="collectionId">Collection id (a GUID route segment).</param>
    /// <param name="request">The document (title, optional metadata and the text content).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="replace">Query string flag; when <see langword="true"/> a duplicate replaces the existing document instead of failing.</param>
    /// <returns>
    /// <c>201</c> with the document, or <c>202</c> when background ingestion only queued it as <c>Processing</c>; <c>200</c> with <c>replaced: true</c> when an existing document
    /// was replaced; <c>409</c> <c>{ code: "rag_document_duplicate", message, existingDocumentId, existingTitle, existingStatus, collectionId, contentHash }</c> for a duplicate;
    /// <c>404</c> <c>{ message }</c> for an unknown collection; <c>400</c> <c>{ message }</c> for invalid input.
    /// </returns>
    [HttpPost("collections/{collectionId:guid}/documents")]
    public async Task<IActionResult> AddTextDocument(
        Guid collectionId,
        [FromBody] SaveRagDocumentRequest request,
        CancellationToken cancellationToken,
        [FromQuery] bool replace = false)
    {
        try
        {
            return await AddOrReplaceDocumentAsync(
                collectionId,
                request.ToCommand(),
                chunkingOptions: null,
                replace,
                cancellationToken);
        }
        catch (KeyNotFoundException exception)
        {
            return NotFound(new { message = exception.Message });
        }
        catch (Exception exception)
            when (exception is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>POST api/admin/rag/collections/{collectionId}/documents/upload</c> (multipart form, request limited to 25 MB). Extracts the text of an uploaded file
    /// and adds it as a document. With a <c>previewId</c> the content comes from the already reviewed preview (the file must match it) and the chunking options
    /// must match the preview; without one, chunking fields come from the request, then the selected policy, else the indexing default.
    /// </summary>
    /// <param name="collectionId">Collection id (a GUID route segment).</param>
    /// <param name="request">The form fields: file, title, optional description, tags, importance, preview id, policy id and chunking fields.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="replace">Query string flag; when <see langword="true"/> a duplicate replaces the existing document instead of failing.</param>
    /// <returns>
    /// As for <see cref="AddTextDocument"/> (<c>201</c>, <c>202</c>, <c>200</c> replaced, <c>409</c> duplicate). Also <c>400</c> <c>{ message }</c> without a file or for invalid chunking options or input;
    /// <c>400</c> <c>{ code: "document_malformed", message }</c> for an unreadable file; <c>404</c> for an unknown collection, preview or policy
    /// (the policy answer carries <c>code: "rag_policy_not_found"</c>); <c>409</c> <c>{ message: "PreviewExpired" }</c> or <c>{ message: "PreviewMismatch" }</c>.
    /// </returns>
    [RequestSizeLimit(25 * 1024 * 1024)]
    [HttpPost("collections/{collectionId:guid}/documents/upload")]
    public async Task<IActionResult> UploadDocument(
        Guid collectionId,
        [FromForm] UploadRagDocumentRequest request,
        CancellationToken cancellationToken,
        [FromQuery] bool replace = false)
    {
        if (request.File is null || request.File.Length == 0)
        {
            return BadRequest(new { message = "Select a file." });
        }

        try
        {
            string content;
            IReadOnlyList<SourceSpan>? pageSpans = null;
            // With a previewId the options must match the preview (route defaults
            // fill the gaps). Without one, no policy and no explicit field keeps
            // the AddDocumentAsync default (500 tokens, overlap 50).
            var (chunkingOptions, chunkingError) = await ResolveChunkingAsync(
                request.PolicyId,
                request.Strategy,
                request.MaxTokensPerChunk,
                request.OverlapTokens,
                request.SemanticBreakpointPercentile,
                applyRouteDefaults: request.PreviewId is not null,
                cancellationToken);
            if (chunkingError is not null)
            {
                return chunkingError;
            }

            if (request.PreviewId is { } previewId)
            {
                // Reuse the already-reviewed preview instead of
                // re-parsing, so the indexed content/chunks can never
                // silently diverge from what the admin saw before confirming.
                byte[] fileBytes;
                await using (var stream = request.File.OpenReadStream())
                {
                    using var buffer = new MemoryStream();
                    await stream.CopyToAsync(buffer, cancellationToken);
                    fileBytes = buffer.ToArray();
                }

                content = await _preview.ConsumePreviewAsync(
                    TenantId,
                    collectionId,
                    previewId,
                    fileBytes,
                    chunkingOptions!,
                    cancellationToken);
            }
            else
            {
                await using var stream = request.File.OpenReadStream();
                var extracted = await _contentExtractor.ExtractAsync(
                    TenantId,
                    stream,
                    request.File.FileName,
                    request.File.ContentType,
                    cancellationToken);
                content = extracted.Text;
                pageSpans = extracted.PageSpans;
            }

            return await AddOrReplaceDocumentAsync(
                collectionId,
                new SaveRagDocumentCommand(
                    request.Title,
                    request.Description,
                    SplitTags(request.Tags),
                    request.Importance,
                    request.File.FileName,
                    request.File.ContentType
                        ?? "application/octet-stream",
                    content,
                    request.File.Length,
                    ToolResponseLimits.CountLogicalLines(content),
                    pageSpans),
                chunkingOptions,
                replace,
                cancellationToken);
        }
        catch (RagPreviewNotFoundException)
        {
            return NotFound(new { message = "Preview not found." });
        }
        catch (RagPreviewExpiredException)
        {
            return Conflict(new { message = "PreviewExpired" });
        }
        catch (RagPreviewMismatchException)
        {
            return Conflict(new { message = "PreviewMismatch" });
        }
        catch (InvalidDataException exception)
        {
            return BadRequest(new { code = DocumentMalformedCode, message = exception.Message });
        }
        catch (KeyNotFoundException exception)
        {
            return NotFound(new { message = exception.Message });
        }
        catch (Exception exception)
            when (exception is ArgumentException
                or InvalidOperationException
                or NotSupportedException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>POST api/admin/rag/collections/{collectionId}/documents/preview</c> (multipart form, request limited to 25 MB, rate limited by
    /// <see cref="LariRateLimitPolicyNames.FileUploadPolicy"/>). Parses a file and returns the extracted content and chunking preview without indexing it;
    /// the returned preview id can be passed to <see cref="UploadDocument"/>.
    /// </summary>
    /// <param name="collectionId">Collection id (a GUID route segment).</param>
    /// <param name="request">The form fields: file, optional policy id and chunking fields (policy chunking, then request fields, then route defaults).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <c>200</c> with the preview; <c>400</c> <c>{ message }</c> without a file or for invalid chunking options; <c>400</c> <c>{ code: "document_malformed", message }</c>
    /// for an unreadable file; <c>404</c> for an unknown collection or policy; <c>503</c> <c>{ message }</c> when the preview cannot be produced (invalid operation); <c>429</c> when rate limited.
    /// </returns>
    [RequestSizeLimit(25 * 1024 * 1024)]
    [EnableRateLimiting(LariRateLimitPolicyNames.FileUploadPolicy)]
    [HttpPost("collections/{collectionId:guid}/documents/preview")]
    public async Task<IActionResult> PreviewDocument(
        Guid collectionId,
        [FromForm] PreviewRagDocumentRequest request,
        CancellationToken cancellationToken)
    {
        if (request.File is null || request.File.Length == 0)
        {
            return BadRequest(new { message = "Select a file." });
        }

        var (options, chunkingError) = await ResolveChunkingAsync(
            request.PolicyId,
            request.Strategy,
            request.MaxTokensPerChunk,
            request.OverlapTokens,
            request.SemanticBreakpointPercentile,
            applyRouteDefaults: true,
            cancellationToken);
        if (chunkingError is not null)
        {
            return chunkingError;
        }

        try
        {
            await using var stream = request.File.OpenReadStream();
            var preview = await _preview.CreatePreviewAsync(
                TenantId,
                collectionId,
                request.File.FileName,
                request.File.ContentType ?? "application/octet-stream",
                request.File.Length,
                stream,
                options!,
                cancellationToken);
            return Ok(preview);
        }
        catch (KeyNotFoundException)
        {
            return NotFound(new { message = "Collection not found." });
        }
        catch (InvalidDataException exception)
        {
            return BadRequest(new { code = DocumentMalformedCode, message = exception.Message });
        }
        catch (InvalidOperationException exception)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = exception.Message });
        }
        catch (Exception exception)
            when (exception is ArgumentException or NotSupportedException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>POST api/admin/rag/previews/{previewId}/description</c> (rate limited by <see cref="LariRateLimitPolicyNames.RagDescriptionPolicy"/>). Asks the model for a description of a previewed document.
    /// </summary>
    /// <param name="previewId">Id of a preview created by <see cref="PreviewDocument"/> (a GUID route segment).</param>
    /// <param name="request">Optional body <c>{ maxCharacters, language }</c>; <c>maxCharacters</c> defaults to 500 and must be at least 1.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <c>200</c> with <c>{ previewId, description, confidence, evidence, model, source, usage: { inputTokens, outputTokens } }</c>; <c>400</c> for an invalid <c>maxCharacters</c>;
    /// <c>404</c> for an unknown preview; <c>409</c> when the preview expired (<c>PreviewExpired</c>) or no description model is available; <c>502</c> when the model answer is invalid;
    /// <c>504</c> on a timeout; <c>429</c> when rate limited.
    /// </returns>
    [EnableRateLimiting(LariRateLimitPolicyNames.RagDescriptionPolicy)]
    [HttpPost("previews/{previewId:guid}/description")]
    public async Task<IActionResult> GenerateDescription(
        Guid previewId,
        [FromBody] GenerateRagDescriptionRequest? request,
        CancellationToken cancellationToken)
    {
        if (request?.MaxCharacters is < 1)
        {
            return BadRequest(new { message = "maxCharacters must be at least 1." });
        }

        try
        {
            var result = await _preview.GenerateDescriptionAsync(
                TenantId,
                previewId,
                request?.MaxCharacters ?? 500,
                request?.Language,
                cancellationToken);
            return Ok(new
            {
                result.PreviewId,
                result.Description,
                result.Confidence,
                result.Evidence,
                result.Model,
                result.Source,
                Usage = new { result.InputTokens, result.OutputTokens }
            });
        }
        catch (RagPreviewNotFoundException)
        {
            return NotFound(new { message = "Preview not found." });
        }
        catch (RagPreviewExpiredException)
        {
            return Conflict(new { message = "PreviewExpired" });
        }
        catch (LlmDescriptionUnavailableException exception)
        {
            return Conflict(new { message = exception.Message });
        }
        catch (LlmDescriptionInvalidException exception)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { message = exception.Message });
        }
        catch (TimeoutException exception)
        {
            return StatusCode(StatusCodes.Status504GatewayTimeout, new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>POST api/admin/rag/collections/{collectionId}/import</c> (multipart form, request limited to 300 MB). Imports several files into a collection.
    /// The batch size, file size and extensions are checked against the tenant import settings before any file is processed.
    /// </summary>
    /// <param name="collectionId">Collection id (a GUID route segment).</param>
    /// <param name="request">The form fields: files, optional policy id and chunking fields.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <c>200</c> with the per-file results, or <c>202</c> with them when background ingestion queued at least one file as <c>Processing</c>.
    /// <c>404</c> for an unknown collection or policy; <c>400</c> <c>{ message }</c> for no files, a batch over the limit, a disallowed extension, an oversized file
    /// or invalid chunking options; <c>400</c> <c>{ code: "document_malformed", message }</c> for an unreadable file.
    /// </returns>
    [RequestSizeLimit(300 * 1024 * 1024)]
    [HttpPost("collections/{collectionId:guid}/import")]
    public async Task<IActionResult> ImportDocuments(
        Guid collectionId,
        [FromForm] ImportRagCollectionRequest request,
        CancellationToken cancellationToken)
    {
        // An unknown (or other tenant's) collection is a 404 for the whole request, not a per-file error inside a 200.
        if (await _catalog.GetCollectionAsync(collectionId, TenantId, cancellationToken) is null)
        {
            return NotFound(new { message = "Collection not found." });
        }

        if (request.Files.Count == 0)
        {
            return BadRequest(new { message = "Select at least one file to import." });
        }

        var importSettings = await _settingsStore.GetAsync(TenantId, cancellationToken);
        if (request.Files.Count > importSettings.MaxUploadBatchSize)
        {
            return BadRequest(new
            {
                message = $"The batch exceeds the maximum of {importSettings.MaxUploadBatchSize} documents allowed per import."
            });
        }

        var items = new List<RagImportItem>(request.Files.Count);
        foreach (var file in request.Files)
        {
            var extension = Path.GetExtension(file.FileName);
            if (string.IsNullOrWhiteSpace(extension)
                || !importSettings.AllowedExtensions.Contains(
                    extension,
                    StringComparer.OrdinalIgnoreCase))
            {
                return BadRequest(new
                {
                    message = $"The '{extension}' extension is not allowed for import."
                });
            }

            var maxBytes = importSettings.MaxFileSizeMb * 1024L * 1024L;
            if (file.Length > maxBytes)
            {
                return BadRequest(new
                {
                    message = $"The file '{file.FileName}' exceeds the maximum size of {importSettings.MaxFileSizeMb} MB."
                });
            }

            string content;
            IReadOnlyList<SourceSpan>? pageSpans;
            try
            {
                (content, pageSpans) = await ReadFileContentAsync(file, cancellationToken);
            }
            catch (InvalidDataException exception)
            {
                return BadRequest(new
                {
                    code = DocumentMalformedCode,
                    message = $"The file '{Path.GetFileName(file.FileName)}' could not be read: {exception.Message}"
                });
            }

            items.Add(new RagImportItem(
                Path.GetFileName(file.FileName),
                file.ContentType ?? "application/octet-stream",
                content,
                file.Length,
                ContentAlreadyExtracted: true,
                PageSpans: pageSpans));
        }

        var (options, chunkingError) = await ResolveChunkingAsync(
            request.PolicyId,
            request.Strategy,
            request.MaxTokensPerChunk,
            request.OverlapTokens,
            request.SemanticBreakpointPercentile,
            applyRouteDefaults: true,
            cancellationToken);
        if (chunkingError is not null)
        {
            return chunkingError;
        }

        try
        {
            var results = await _import.ImportAsync(
                collectionId,
                TenantId,
                items,
                options!,
                cancellationToken);
            // With background ingestion (Rag:Ingestion:Background) the files are only queued: 202 with the per-file
            // document ids and the Processing status. Failed files (malformed, not allowed) are reported inside the list.
            return results.Any(result => result.Succeeded && result.Status == RagDocumentStatus.Processing)
                ? Accepted(results)
                : Ok(results);
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary><c>GET api/admin/rag/import-settings</c>. The import limits of the caller's tenant (the defaults when none were saved).</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with <c>{ tenantId, maxUploadBatchSize, maxFileSizeMb, allowedExtensions }</c>.</returns>
    [HttpGet("import-settings")]
    public async Task<IActionResult> GetImportSettings(CancellationToken cancellationToken)
        => Ok(await _settingsStore.GetAsync(TenantId, cancellationToken));

    /// <summary>
    /// <c>PUT api/admin/rag/import-settings</c>. Saves the import limits of the caller's tenant. Extensions are trimmed, lower-cased and de-duplicated, and must start with a dot.
    /// </summary>
    /// <param name="request">The new limits.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with the saved settings; <c>400</c> <c>{ message }</c> when a limit is below 1 or no extension, or one without a leading dot, is given.</returns>
    [HttpPut("import-settings")]
    public async Task<IActionResult> UpdateImportSettings(
        [FromBody] SaveRagImportSettingsRequest request,
        CancellationToken cancellationToken)
    {
        if (request.MaxUploadBatchSize < 1)
        {
            return BadRequest(new { message = "MaxUploadBatchSize must be at least 1." });
        }

        if (request.MaxFileSizeMb < 1)
        {
            return BadRequest(new { message = "MaxFileSizeMb must be at least 1." });
        }

        var extensions = request.AllowedExtensions
            .Where(extension => !string.IsNullOrWhiteSpace(extension))
            .Select(extension => extension.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (extensions.Length == 0
            || extensions.Any(extension => !extension.StartsWith('.')))
        {
            return BadRequest(new
            {
                message = "Provide at least one allowed extension starting with a dot."
            });
        }

        var settings = new RagImportSettings
        {
            TenantId = TenantId,
            MaxUploadBatchSize = request.MaxUploadBatchSize,
            MaxFileSizeMb = request.MaxFileSizeMb,
            AllowedExtensions = extensions
        };
        await _settingsStore.UpsertAsync(settings, cancellationToken);
        return Ok(settings);
    }

    /// <summary>
    /// <c>PUT api/admin/rag/documents/{documentId}</c>. Updates the metadata and, when a non-blank <c>content</c> is sent, the content of a document; a blank content keeps
    /// the stored content and page spans.
    /// </summary>
    /// <param name="documentId">Document id (a GUID route segment).</param>
    /// <param name="request">The new values.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <c>200</c> with the document; <c>404</c> when it does not exist in the tenant; <c>409</c> <c>{ code: "rag_document_duplicate", ... }</c> when another document already
    /// has that content; <c>400</c> <c>{ message }</c> for invalid input.
    /// </returns>
    [HttpPut("documents/{documentId:guid}")]
    public async Task<IActionResult> UpdateDocument(
        Guid documentId,
        [FromBody] SaveRagDocumentRequest request,
        CancellationToken cancellationToken)
    {
        var existing = await _catalog.GetDocumentAsync(
            documentId,
            TenantId,
            cancellationToken);
        if (existing is null)
        {
            return NotFound();
        }

        try
        {
            var updated = await _management.UpdateDocumentAsync(
                documentId,
                TenantId,
                request.ToCommand(existing.Content, existing.PageSpans),
                cancellationToken);
            return updated is null
                ? NotFound()
                : Ok(ToDocumentResponse(updated));
        }
        catch (RagDuplicateDocumentException duplicate)
        {
            return DuplicateConflict(duplicate);
        }
        catch (KeyNotFoundException exception)
        {
            return NotFound(new { message = exception.Message });
        }
        catch (Exception exception)
            when (exception is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary>
    /// Puts a <c>Failed</c> document back into <c>Processing</c> so that the ingestion recovery worker indexes it again from
    /// its stored content: <c>202</c> with the document, <c>409</c> when it is not Failed, <c>404</c> for an unknown
    /// document or another tenant's.
    /// </summary>
    [HttpPost("documents/{documentId:guid}/retry")]
    public async Task<IActionResult> RetryDocument(
        Guid documentId,
        CancellationToken cancellationToken)
    {
        try
        {
            var document = await _management.RetryDocumentAsync(documentId, TenantId, cancellationToken);
            return document is null
                ? NotFound()
                : Accepted(ToDocumentResponse(document));
        }
        catch (RagDocumentNotRetryableException exception)
        {
            return Conflict(new { code = "rag_document_not_failed", message = exception.Message });
        }
        catch (NotSupportedException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary>
    /// Re-extracts only the knowledge graph of a <c>Ready</c> document from its indexed chunks (no new embeddings): <c>202</c> with the
    /// document (<c>graphRebuildRunning</c> true) while the rebuild runs in the background, <c>404</c> for an unknown document or
    /// another tenant's, <c>409</c> when the document is not Ready (<c>rag_document_not_ready</c>), the tenant has no graph store or
    /// entity extractor (<c>rag_graph_store_unavailable</c>) or a rebuild is already running (<c>rag_graph_rebuild_running</c>).
    /// </summary>
    [HttpPost("documents/{documentId:guid}/rebuild-graph")]
    public async Task<IActionResult> RebuildGraph(
        Guid documentId,
        CancellationToken cancellationToken)
    {
        try
        {
            var document = await _management.RebuildGraphAsync(documentId, TenantId, cancellationToken);
            return document is null
                ? NotFound()
                : Accepted(ToDocumentResponse(document));
        }
        catch (RagGraphRebuildNotPossibleException exception)
        {
            return Conflict(new { code = exception.Code, message = exception.Message });
        }
        catch (NotSupportedException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary><c>DELETE api/admin/rag/documents/{documentId}</c>. Deletes a document of the caller's tenant.</summary>
    /// <param name="documentId">Document id (a GUID route segment).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>204</c> when deleted; <c>404</c> when it does not exist in the tenant.</returns>
    [HttpDelete("documents/{documentId:guid}")]
    public async Task<IActionResult> DeleteDocument(
        Guid documentId,
        CancellationToken cancellationToken)
        => await _management.DeleteDocumentAsync(
            documentId,
            TenantId,
            cancellationToken)
            ? NoContent()
            : NotFound();

    /// <summary><c>POST api/admin/rag/collections/{collectionId}/search</c>. Runs a search against a collection (an admin test of retrieval).</summary>
    /// <param name="collectionId">Collection id (a GUID route segment).</param>
    /// <param name="request">Body <c>{ query, limit }</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with the results; <c>404</c> <c>{ message }</c> for an unknown collection; <c>400</c> <c>{ message }</c> for invalid input.</returns>
    [HttpPost("collections/{collectionId:guid}/search")]
    public async Task<IActionResult> Search(
        Guid collectionId,
        [FromBody] RagSearchRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var results = await _management.SearchAsync(
                collectionId,
                TenantId,
                request.Query,
                request.Limit,
                cancellationToken);
            return Ok(results);
        }
        catch (KeyNotFoundException exception)
        {
            return NotFound(new { message = exception.Message });
        }
        catch (Exception exception)
            when (exception is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    private const string DocumentMalformedCode = "document_malformed";
    private const string PolicyNotFoundCode = "rag_policy_not_found";

    /// <summary>
    /// Resolves the chunking options of an ingestion request. Per field the
    /// precedence is: explicit request field, the selected policy's
    /// <see cref="RagPolicy.Chunking"/>, route default. When
    /// <paramref name="applyRouteDefaults"/> is false and neither a policy
    /// chunking nor an explicit field exists, <c>null</c> is returned so the
    /// service default applies. An unknown or other-tenant policy answers 404.
    /// </summary>
    private async Task<(ChunkingOptions? Options, IActionResult? Error)> ResolveChunkingAsync(
        Guid? policyId,
        ChunkingStrategyKind? strategy,
        int? maxTokensPerChunk,
        int? overlapTokens,
        double? semanticBreakpointPercentile,
        bool applyRouteDefaults,
        CancellationToken cancellationToken)
    {
        ChunkingOptions? policyChunking = null;
        if (policyId is { } id)
        {
            var policy = await _policies.GetAsync(id, TenantId, cancellationToken);
            if (policy is null)
            {
                return (null, NotFound(new { code = PolicyNotFoundCode, message = "RAG policy not found." }));
            }

            policyChunking = policy.Chunking;
            if (policyChunking is not null && !IsValid(policyChunking, out _))
            {
                return (null, BadRequest(new { message = "The policy's chunking options are invalid." }));
            }
        }

        var anyExplicit = strategy is not null
            || maxTokensPerChunk is not null
            || overlapTokens is not null
            || semanticBreakpointPercentile is not null;
        if (!applyRouteDefaults && policyChunking is null && !anyExplicit)
        {
            return (null, null);
        }

        var baseline = policyChunking ?? ChunkingOptions.CreateDefault();
        var options = new ChunkingOptions
        {
            Strategy = strategy ?? baseline.Strategy,
            MaxTokensPerChunk = maxTokensPerChunk ?? baseline.MaxTokensPerChunk,
            OverlapTokens = overlapTokens ?? baseline.OverlapTokens,
            SemanticBreakpointPercentile = semanticBreakpointPercentile ?? baseline.SemanticBreakpointPercentile
        };
        if (!IsValid(options, out var message))
        {
            return (null, BadRequest(new { message }));
        }

        return (options, null);
    }

    private static bool IsValid(ChunkingOptions options, out string message)
    {
        try
        {
            options.Validate();
            message = string.Empty;
            return true;
        }
        catch (ArgumentOutOfRangeException exception)
        {
            message = exception.Message.Split(" (Parameter", 2)[0];
            return false;
        }
    }

    private string TenantId
        => User.FindFirstValue(LariClaimTypes.TenantId)
            ?? throw new InvalidOperationException("The tenant claim is required: [RequireTenantClaim] answers 401 before an action runs.");

    private async Task<(string Content, IReadOnlyList<SourceSpan>? PageSpans)> ReadFileContentAsync(
        IFormFile file,
        CancellationToken cancellationToken)
    {
        await using var stream = file.OpenReadStream();
        var extracted = await _contentExtractor.ExtractAsync(
            TenantId,
            stream,
            file.FileName,
            file.ContentType,
            cancellationToken);
        return (extracted.Text, extracted.PageSpans);
    }

    /// <summary>
    /// <c>201</c> with the indexed document; <c>202</c> when background ingestion
    /// (<c>Rag:Ingestion:Background</c>) only queued it as <c>Processing</c> for the recovery worker.
    /// </summary>
    private IActionResult DocumentCreatedOrAccepted(Guid collectionId, RagDocumentRecord document)
        => document.Status == RagDocumentStatus.Processing
            ? Accepted(ToDocumentResponse(document))
            : CreatedAtAction(
                nameof(ListDocuments),
                new { collectionId },
                ToDocumentResponse(document));

    /// <summary>
    /// Adds the document. A collection holds one document per content, and the check lives in
    /// <see cref="IRagManagementService.AddDocumentAsync(Guid, string, SaveRagDocumentCommand, CancellationToken)"/>: its <see cref="RagDuplicateDocumentException"/> answers <c>409</c>
    /// with the code <c>rag_document_duplicate</c> and the existing document. With <paramref name="replace"/> the existing
    /// document is updated instead (same id; the new title, tags, importance and chunking are indexed) and the answer is
    /// <c>200</c> with <c>replaced: true</c>. A document that is being deleted cannot be replaced.
    /// </summary>
    private async Task<IActionResult> AddOrReplaceDocumentAsync(
        Guid collectionId,
        SaveRagDocumentCommand command,
        ChunkingOptions? chunkingOptions,
        bool replace,
        CancellationToken cancellationToken)
    {
        try
        {
            var document = await _management.AddDocumentAsync(
                collectionId,
                TenantId,
                command,
                chunkingOptions,
                cancellationToken);
            return DocumentCreatedOrAccepted(collectionId, document);
        }
        catch (RagDuplicateDocumentException duplicate)
        {
            if (replace && duplicate.ExistingStatus != RagDocumentStatus.Deleting)
            {
                var updated = await _management.UpdateDocumentAsync(
                    duplicate.ExistingDocumentId,
                    TenantId,
                    command,
                    chunkingOptions,
                    cancellationToken);
                if (updated is not null)
                {
                    return Ok(ToDocumentResponse(updated, replaced: true));
                }
            }

            return DuplicateConflict(duplicate);
        }
    }

    private IActionResult DuplicateConflict(RagDuplicateDocumentException duplicate)
        => Conflict(new
        {
            code = RagDuplicateDocumentException.Code,
            message = duplicate.Message,
            existingDocumentId = duplicate.ExistingDocumentId,
            existingTitle = duplicate.ExistingTitle,
            existingStatus = duplicate.ExistingStatus,
            collectionId = duplicate.CollectionId,
            contentHash = duplicate.ContentHash
        });

    private static object ToDocumentResponse(RagDocumentRecord document, bool replaced = false)
        => new
        {
            Replaced = replaced,
            document.ContentHash,
            document.Id,
            document.TenantId,
            document.CollectionId,
            document.Title,
            document.Description,
            document.Tags,
            document.Importance,
            document.FileName,
            document.ContentType,
            document.FileSizeBytes,
            document.LineCount,
            document.Status,
            ChunkCount = document.ChunkIds.Count,
            document.ChunksDone,
            document.ChunksTotal,
            document.Attempt,
            document.Error,
            document.Warning,
            GraphRebuildRunning = document.GraphRebuildUntil > DateTimeOffset.UtcNow,
            document.CreatedAt,
            document.UpdatedAt
        };

    private static IReadOnlyList<string> SplitTags(string? tags)
        => string.IsNullOrWhiteSpace(tags)
            ? []
            : tags.Split(
                    [',', ';'],
                    StringSplitOptions.RemoveEmptyEntries
                    | StringSplitOptions.TrimEntries)
                .ToArray();
}

/// <summary>Body of the create and update calls of <c>api/admin/rag/collections</c>.</summary>
/// <param name="Name">Collection name; trimmed and unique in the tenant.</param>
/// <param name="Description">Free-text description.</param>
/// <param name="EmbeddingDimensions">Embedding vector size; the host default is used on create when omitted.</param>
/// <param name="IsEnabled">Whether the collection is enabled.</param>
/// <param name="HybridSearch">Hybrid search configuration; omitted leaves the stored one unchanged on update.</param>
/// <param name="QueryLogEnabled">Whether searches are query-logged; omitted leaves the stored value unchanged on update.</param>
/// <param name="EmbeddingModuleName">Name of the embedding module to use; omitted leaves the stored value unchanged on update.</param>
/// <param name="EmbeddingModel">Embedding model of that module; omitted leaves the stored value unchanged on update.</param>
public sealed record SaveRagCollectionRequest(
    string Name,
    string? Description,
    int? EmbeddingDimensions,
    bool IsEnabled,
    HybridSearchConfig? HybridSearch = null,
    bool? QueryLogEnabled = null,
    string? EmbeddingModuleName = null,
    string? EmbeddingModel = null)
{
    /// <summary>Maps the request to the create/update command of the management service.</summary>
    public SaveRagCollectionCommand ToCommand()
        => new(Name, Description, EmbeddingDimensions, IsEnabled, HybridSearch, QueryLogEnabled, EmbeddingModuleName, EmbeddingModel);
}

/// <summary>Body of <c>PUT api/admin/rag/import-settings</c>.</summary>
/// <param name="MaxUploadBatchSize">Most files in one import batch; at least 1.</param>
/// <param name="MaxFileSizeMb">Largest accepted file, in megabytes; at least 1.</param>
/// <param name="AllowedExtensions">Accepted file extensions, each with a leading dot; at least one is required.</param>
public sealed record SaveRagImportSettingsRequest(
    int MaxUploadBatchSize,
    int MaxFileSizeMb,
    IReadOnlyList<string> AllowedExtensions);

/// <summary>Form of <c>POST api/admin/rag/collections/{collectionId}/import</c>.</summary>
public sealed class ImportRagCollectionRequest
{
    /// <summary>The files to import (form files); at least one, at most the tenant's batch size.</summary>
    public IReadOnlyList<IFormFile> Files { get; init; } = [];
    /// <summary>Optional RAG policy whose chunking is the default for fields not sent.</summary>
    public Guid? PolicyId { get; init; }
    /// <summary>Chunking strategy; falls back to the policy's, then to the default (Markdown-aware).</summary>
    public ChunkingStrategyKind? Strategy { get; init; }
    /// <summary>Upper bound of tokens per chunk (at least 1); falls back to the policy's, then to 500.</summary>
    public int? MaxTokensPerChunk { get; init; }
    /// <summary>Tokens repeated between chunks (0 or more, less than the chunk size); falls back to the policy's, then to 0.</summary>
    public int? OverlapTokens { get; init; }
    /// <summary>Breakpoint percentile (0 to 1) of the semantic strategy; falls back to the policy's, then to 0.85.</summary>
    public double? SemanticBreakpointPercentile { get; init; }
}

/// <summary>Body of the text document add and update calls of <c>api/admin/rag</c>.</summary>
/// <param name="Title">Document title; also the default file name (<c>{Title}.txt</c>) when none is given.</param>
/// <param name="Description">Free-text description.</param>
/// <param name="Tags">Tags of the document.</param>
/// <param name="Importance">Importance from 1 to 5 (used by search ranking).</param>
/// <param name="FileName">Original file name; defaults to <c>{Title}.txt</c> when blank.</param>
/// <param name="ContentType">Media type; defaults to <c>text/plain</c> when blank.</param>
/// <param name="Content">The text content; on update a blank value keeps the stored content (and its page spans).</param>
public sealed record SaveRagDocumentRequest(
    string Title,
    string? Description,
    IReadOnlyList<string>? Tags,
    int Importance,
    string? FileName,
    string? ContentType,
    string? Content)
{
    /// <summary>Maps the request to the document command, applying the file name and content type defaults.</summary>
    /// <param name="fallbackContent">Content to use when the request content is blank (the stored content on update).</param>
    /// <param name="fallbackPageSpans">Page spans kept only while the stored content is kept.</param>
    public SaveRagDocumentCommand ToCommand(string? fallbackContent = null, IReadOnlyList<SourceSpan>? fallbackPageSpans = null)
        => new(
            Title,
            Description,
            Tags,
            Importance,
            string.IsNullOrWhiteSpace(FileName) ? $"{Title}.txt" : FileName,
            string.IsNullOrWhiteSpace(ContentType)
                ? "text/plain"
                : ContentType,
            string.IsNullOrWhiteSpace(Content) ? fallbackContent ?? string.Empty : Content,
            // Pages describe the stored text: they are kept only while that text is kept.
            PageSpans: string.IsNullOrWhiteSpace(Content) ? fallbackPageSpans : null);
}

/// <summary>Form of <c>POST api/admin/rag/collections/{collectionId}/documents/upload</c>.</summary>
public sealed class UploadRagDocumentRequest
{
    /// <summary>The uploaded file; required and non-empty.</summary>
    public IFormFile? File { get; init; }
    /// <summary>Document title.</summary>
    public string Title { get; init; } = string.Empty;
    /// <summary>Optional description.</summary>
    public string? Description { get; init; }
    /// <summary>Tags separated by commas or semicolons.</summary>
    public string? Tags { get; init; }
    /// <summary>Importance from 1 to 5; default 3.</summary>
    public int Importance { get; init; } = 3;
    /// <summary>Id of a preview of the same file; when set, the previewed content is indexed and the chunking options must match the preview.</summary>
    public Guid? PreviewId { get; init; }
    /// <summary>Optional RAG policy whose chunking is the default for fields not sent.</summary>
    public Guid? PolicyId { get; init; }
    /// <summary>Chunking strategy; falls back to the policy's, then to the indexing default.</summary>
    public ChunkingStrategyKind? Strategy { get; init; }
    /// <summary>Upper bound of tokens per chunk (at least 1); falls back to the policy's, then to the indexing default.</summary>
    public int? MaxTokensPerChunk { get; init; }
    /// <summary>Tokens repeated between chunks (0 or more, less than the chunk size); falls back to the policy's, then to the indexing default.</summary>
    public int? OverlapTokens { get; init; }
    /// <summary>Breakpoint percentile (0 to 1) of the semantic strategy; falls back to the policy's, then to the indexing default.</summary>
    public double? SemanticBreakpointPercentile { get; init; }
}

/// <summary>Form of <c>POST api/admin/rag/collections/{collectionId}/documents/preview</c>.</summary>
public sealed class PreviewRagDocumentRequest
{
    /// <summary>The file to preview; required and non-empty.</summary>
    public IFormFile? File { get; init; }
    /// <summary>Optional RAG policy whose chunking is the default for fields not sent.</summary>
    public Guid? PolicyId { get; init; }
    /// <summary>Chunking strategy; falls back to the policy's, then to the default (Markdown-aware).</summary>
    public ChunkingStrategyKind? Strategy { get; init; }
    /// <summary>Upper bound of tokens per chunk (at least 1); falls back to the policy's, then to 500.</summary>
    public int? MaxTokensPerChunk { get; init; }
    /// <summary>Tokens repeated between chunks (0 or more, less than the chunk size); falls back to the policy's, then to 0.</summary>
    public int? OverlapTokens { get; init; }
    /// <summary>Breakpoint percentile (0 to 1) of the semantic strategy; falls back to the policy's, then to 0.85.</summary>
    public double? SemanticBreakpointPercentile { get; init; }
}

/// <summary>Optional body of <c>POST api/admin/rag/previews/{previewId}/description</c>.</summary>
/// <param name="MaxCharacters">Longest description to generate, in characters; at least 1, 500 when omitted.</param>
/// <param name="Language">Language of the description; the service default when omitted.</param>
public sealed record GenerateRagDescriptionRequest(
    int? MaxCharacters = null,
    string? Language = null);

/// <summary>Body of <c>POST api/admin/rag/collections/{collectionId}/search</c>.</summary>
/// <param name="Query">The search text.</param>
/// <param name="Limit">Most results to return; the service clamps it to its ceiling and to the collection's hybrid search maximum. Default 5.</param>
public sealed record RagSearchRequest(string Query, int Limit = 5);
