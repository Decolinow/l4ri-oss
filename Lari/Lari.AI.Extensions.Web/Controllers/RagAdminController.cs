using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Modules.Domain;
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
    private readonly IAgentRegistry? _agents;
    private readonly EmbeddingDimensionProbe? _dimensionProbe;
    private readonly IRagInspectionService? _inspection;
    private readonly IRagSourceSettingsStore? _sourceSettings;
    private readonly IReadOnlyList<IRagCollectionKeeperSource> _keepers;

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
    /// <param name="sourceSettings">Who may download source files; when <see langword="null"/> the source download routes answer <c>501</c> and nothing is downloadable.</param>
    /// <param name="keepers">Modules that keep collections of their own, which are read only here; none when <see langword="null"/>.</param>
    /// <param name="agents">Used to check that an agent a test search simulates belongs to the tenant.</param>
    /// <param name="dimensionProbe">Measures the vector size of an embedding model; when <see langword="null"/> that route answers <c>501</c>.</param>
    public RagAdminController(
        IRagCatalogStore catalog,
        IRagManagementService management,
        IDocumentContentExtractor contentExtractor,
        IImportDocumentsService import,
        IRagImportSettingsStore settingsStore,
        IRagDocumentPreviewService preview,
        IRagPolicyStore policies,
        IRagInspectionService? inspection = null,
        IRagSourceSettingsStore? sourceSettings = null,
        IEnumerable<IRagCollectionKeeperSource>? keepers = null,
        IAgentRegistry? agents = null,
        EmbeddingDimensionProbe? dimensionProbe = null)
    {
        _agents = agents;
        _dimensionProbe = dimensionProbe;
        _keepers = keepers?.ToList() ?? [];
        _sourceSettings = sourceSettings;
        _policies = policies;
        _inspection = inspection;
        _catalog = catalog;
        _management = management;
        _contentExtractor = contentExtractor;
        _import = import;
        _settingsStore = settingsStore;
        _preview = preview;
    }

    /// <summary>
    /// <c>POST api/admin/rag/embedding-dimension</c>. The vector size of an embedding module and model (both optional, as on a
    /// collection), found by embedding one short text: <c>200</c> <c>{ dimensions }</c>, <c>400</c>
    /// <c>{ code: "rag_embedding_probe_failed", message }</c> when the model did not answer.
    /// </summary>
    [HttpPost("embedding-dimension")]
    public async Task<IActionResult> MeasureEmbeddingDimension(
        [FromBody] RagEmbeddingDimensionRequest request,
        CancellationToken cancellationToken)
    {
        if (_dimensionProbe is null)
        {
            return StatusCode(StatusCodes.Status501NotImplemented, new { message = "This host cannot test an embedding model." });
        }

        try
        {
            var dimensions = await _dimensionProbe.MeasureAsync(
                TenantId, request.EmbeddingModuleName, request.EmbeddingModel, cancellationToken);
            return Ok(new { dimensions });
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not ModuleNotEnabledException)
        {
            // The provider's own message may carry addresses or account details, so it is not passed on.
            return BadRequest(new { code = "rag_embedding_probe_failed", message = "The embedding model did not answer the test." });
        }
    }

    /// <summary><c>GET api/admin/rag/collections</c>. Lists the collections of the caller's tenant.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with the collections.</returns>
    [HttpGet("collections")]
    [AgentManagersMayRead]
    public async Task<IActionResult> ListCollections(
        CancellationToken cancellationToken)
        => Ok(await _catalog.ListCollectionsAsync(TenantId, cancellationToken));

    /// <summary><c>GET api/admin/rag/collections/keepers</c>. The collections a module keeps, which are read only.</summary>
    [HttpGet("collections/keepers")]
    [AgentManagersMayRead]
    public async Task<IActionResult> ListCollectionKeepers(CancellationToken cancellationToken)
        => Ok(await KeepersAsync(await _catalog.ListCollectionsAsync(TenantId, cancellationToken), cancellationToken));

    private async Task<IReadOnlyList<RagCollectionKeeper>> KeepersAsync(
        IReadOnlyList<RagCollectionRecord> collections, CancellationToken cancellationToken)
    {
        var found = new List<RagCollectionKeeper>();
        foreach (var source in _keepers) found.AddRange(await source.FindAsync(TenantId, collections, cancellationToken));
        return found;
    }

    // The refusal of a change to a collection a module keeps, or null when people may change it.
    private async Task<IActionResult?> RefuseKeptAsync(Guid collectionId, CancellationToken cancellationToken)
    {
        if (_keepers.Count == 0) return null;
        var collections = await _catalog.ListCollectionsAsync(TenantId, cancellationToken);
        var keeper = (await KeepersAsync(collections, cancellationToken)).FirstOrDefault(kept => kept.CollectionId == collectionId);
        return keeper is null
            ? null
            : Conflict(new { code = "rag_collection_kept", message = "This collection is kept automatically and is read only here." });
    }

    // A collection of the wrong size accepts no vector, so a typed size is held against what the model returns. A model that
    // does not answer is not held against the request: the typed size stands.
    private async Task<IActionResult?> RefuseWrongDimensionsAsync(SaveRagCollectionRequest request, CancellationToken cancellationToken)
    {
        if (_dimensionProbe is null || request.EmbeddingDimensions is not { } expected) return null;
        int actual;
        try
        {
            actual = await _dimensionProbe.MeasureAsync(TenantId, request.EmbeddingModuleName, request.EmbeddingModel, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not ModuleNotEnabledException)
        {
            return null;
        }

        return actual <= 0 || actual == expected
            ? null
            : BadRequest(new
            {
                code = "rag_dimension_mismatch",
                message = $"The embedding model returns {actual} numbers, not {expected}. Leave the dimensions empty to use the size of the model."
            });
    }

    /// <summary><c>POST api/admin/rag/collections</c>. Creates a collection (the name is trimmed; embedding dimensions default to the host default when omitted).</summary>
    /// <param name="request">The collection to create.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>201</c> with the collection (location is <see cref="ListDocuments"/>); <c>400</c> <c>{ message }</c> for invalid input or a duplicate name.</returns>
    [HttpPost("collections")]
    public async Task<IActionResult> CreateCollection(
        [FromBody] SaveRagCollectionRequest request,
        CancellationToken cancellationToken)
    {
        if (await RefuseWrongDimensionsAsync(request, cancellationToken) is { } wrongSize) return wrongSize;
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
        if (await RefuseKeptAsync(collectionId, cancellationToken) is { } kept) return kept;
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
        => await RefuseKeptAsync(collectionId, cancellationToken)
            ?? (await _management.DeleteCollectionAsync(collectionId, TenantId, cancellationToken) ? NoContent() : NotFound());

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
    /// error and warning, <c>graphRebuildRunning</c>, <c>sourceAccess</c>, <c>hasSourceFile</c>, timestamps; never the content); <c>404</c> when the collection does not exist in the tenant.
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

        var documents = await _catalog.ListDocumentSummariesAsync(
            collectionId,
            TenantId,
            cancellationToken);
        var referenceOnly = await ReferenceOnlyAsync(documents.Select(document => document.Id).ToArray(), cancellationToken);
        return Ok(documents.Select(document => ToDocumentResponse(document, referenceOnly.Contains(document.Id))));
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
    /// <c>413</c> <c>{ code: "rag_document_too_large", message, limit, actual, unit }</c> when the text is longer than <c>Rag:Ingestion:MaxContentCharacters</c> or chunks into more than <c>Rag:Ingestion:MaxChunksPerDocument</c>;
    /// <c>404</c> <c>{ message }</c> for an unknown collection; <c>400</c> <c>{ message }</c> for invalid input.
    /// </returns>
    [HttpPost("collections/{collectionId:guid}/documents")]
    public async Task<IActionResult> AddTextDocument(
        Guid collectionId,
        [FromBody] SaveRagDocumentRequest request,
        CancellationToken cancellationToken,
        [FromQuery] bool replace = false)
    {
        if (await RefuseKeptAsync(collectionId, cancellationToken) is { } kept) return kept;
        try
        {
            // Without a policy or a chunking field the service keeps its own default.
            var (chunkingOptions, chunkingError) = await ResolveChunkingAsync(
                request.PolicyId,
                request.Strategy,
                request.MaxTokensPerChunk,
                request.OverlapTokens,
                request.SemanticBreakpointPercentile,
                applyRouteDefaults: false,
                cancellationToken);
            if (chunkingError is not null)
            {
                return chunkingError;
            }

            return await AddOrReplaceDocumentAsync(
                collectionId,
                request.ToCommand(),
                chunkingOptions,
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
        if (await RefuseKeptAsync(collectionId, cancellationToken) is { } kept) return kept;
        if (request.File is null || request.File.Length == 0)
        {
            return BadRequest(new { message = "Select a file." });
        }

        if (SourceAccessError(request.SourceAccess) is { } sourceAccessError)
        {
            return sourceAccessError;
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

                var consumed = await _preview.ConsumePreviewAsync(
                    TenantId,
                    collectionId,
                    previewId,
                    fileBytes,
                    chunkingOptions!,
                    cancellationToken);
                content = consumed.Text;
                pageSpans = consumed.PageSpans;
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
                    pageSpans,
                    ToSourceUpload(request.File),
                    request.SourceAccess),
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
        if (await RefuseKeptAsync(collectionId, cancellationToken) is { } kept) return kept;
        // An unknown (or other tenant's) collection is a 404 for the whole request, not a per-file error inside a 200.
        if (await _catalog.GetCollectionAsync(collectionId, TenantId, cancellationToken) is null)
        {
            return NotFound(new { message = "Collection not found." });
        }

        if (request.Files.Count == 0)
        {
            return BadRequest(new { message = "Select at least one file to import." });
        }

        if (SourceAccessError(request.SourceAccess) is { } sourceAccessError)
        {
            return sourceAccessError;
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
                PageSpans: pageSpans,
                Source: ToSourceUpload(file),
                SourceAccess: request.SourceAccess));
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

    /// <summary><c>GET api/admin/rag/source-settings</c>. Whether the tenant allows downloading source documents (off when never saved).</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with <c>{ allowSourceDownload }</c>; <c>501</c> when the host has no source settings store.</returns>
    [HttpGet("source-settings")]
    public async Task<IActionResult> GetSourceSettings(CancellationToken cancellationToken)
        => _sourceSettings is null
            ? SourceSettingsUnavailable()
            : Ok(new { allowSourceDownload = await _sourceSettings.GetAllowDownloadAsync(TenantId, cancellationToken) });

    /// <summary><c>PUT api/admin/rag/source-settings</c>. Turns the download of source documents on or off for the tenant; effective at once.</summary>
    /// <param name="request">Body <c>{ allowSourceDownload }</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with the saved setting; <c>400</c> without the field; <c>501</c> when the host has no source settings store.</returns>
    [HttpPut("source-settings")]
    public async Task<IActionResult> UpdateSourceSettings(
        [FromBody] SaveRagSourceSettingsRequest request,
        CancellationToken cancellationToken)
    {
        if (request.AllowSourceDownload is not { } allow)
        {
            return BadRequest(new { message = "allowSourceDownload is required." });
        }

        if (_sourceSettings is null)
        {
            return SourceSettingsUnavailable();
        }

        await _sourceSettings.SetAllowDownloadAsync(TenantId, allow, cancellationToken);
        return Ok(new { allowSourceDownload = allow });
    }

    /// <summary>
    /// <c>PUT api/admin/rag/documents/{documentId}/source-access</c>. Makes a document reference only, or lets it follow the
    /// tenant setting again; effective at once, without indexing the document again.
    /// </summary>
    /// <param name="documentId">Document id (a GUID route segment).</param>
    /// <param name="request">Body <c>{ sourceAccess: "FollowTenant" | "ReferenceOnly" }</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <c>200</c> with the document; <c>400</c> without a valid value; <c>404</c> when the document does not exist in the tenant;
    /// <c>501</c> when the host has no source settings store.
    /// </returns>
    [HttpPut("documents/{documentId:guid}/source-access")]
    public async Task<IActionResult> UpdateSourceAccess(
        Guid documentId,
        [FromBody] SaveRagSourceAccessRequest request,
        CancellationToken cancellationToken)
    {
        if (request.SourceAccess is not { } access)
        {
            return BadRequest(new { message = "sourceAccess is required." });
        }

        if (_sourceSettings is null)
        {
            return SourceSettingsUnavailable();
        }

        var document = await _catalog.GetDocumentAsync(documentId, TenantId, cancellationToken);
        if (document is null)
        {
            return NotFound();
        }

        var referenceOnly = access == RagSourceAccess.ReferenceOnly;
        await _sourceSettings.SetReferenceOnlyAsync(TenantId, documentId, referenceOnly, cancellationToken);
        return Ok(ToDocumentResponse(document, referenceOnly));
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

        if (await RefuseKeptAsync(existing.CollectionId, cancellationToken) is { } kept) return kept;

        try
        {
            var updated = await _management.UpdateDocumentAsync(
                documentId,
                TenantId,
                request.ToCommand(existing.Content, existing.PageSpans),
                cancellationToken);
            return updated is null
                ? NotFound()
                : Ok(await DocumentResponseAsync(updated, cancellationToken));
        }
        catch (RagDocumentTooLargeException tooLarge)
        {
            return TooLarge(tooLarge);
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
                : Accepted(await DocumentResponseAsync(document, cancellationToken));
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
                : Accepted(await DocumentResponseAsync(document, cancellationToken));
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

    /// <summary>
    /// <c>GET api/admin/rag/collections/{collectionId}/vectors</c>. Reads the chunks of the collection's Ready documents back from the
    /// vector store and lists the documents that miss some: <c>200</c> with <c>documentsChecked</c>, <c>documentsMissingVectors</c> and
    /// <c>complete</c>, <c>404</c> for an unknown collection or another tenant's.
    /// </summary>
    [HttpGet("collections/{collectionId:guid}/vectors")]
    public async Task<IActionResult> CheckVectors(Guid collectionId, CancellationToken cancellationToken)
    {
        try
        {
            var check = await _management.CheckVectorsAsync(collectionId, TenantId, cancellationToken);
            return check is null
                ? NotFound()
                : Ok(new { collectionId = check.CollectionId, documentsChecked = check.DocumentsChecked, documentsMissingVectors = check.DocumentsMissingVectors, complete = check.IsComplete });
        }
        catch (NotSupportedException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>POST api/admin/rag/collections/{collectionId}/reindex?missingOnly=true</c>. Indexes the Ready documents of the collection again
    /// from the content stored in the catalog (all of them, or only those the vector store lost when <c>missingOnly</c> is true, the
    /// default): <c>200</c> with the counts and the failed document ids, <c>404</c> for an unknown collection or another tenant's.
    /// </summary>
    [HttpPost("collections/{collectionId:guid}/reindex")]
    public async Task<IActionResult> ReindexCollection(
        Guid collectionId,
        [FromQuery] bool missingOnly = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _management.ReindexCollectionAsync(collectionId, TenantId, missingOnly, cancellationToken);
            return result is null
                ? NotFound()
                : Ok(new { collectionId = result.CollectionId, documentsChecked = result.DocumentsChecked, requeued = result.Requeued, ready = result.Ready, failed = result.Failed });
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
    {
        if (_keepers.Count > 0 && await _catalog.GetDocumentAsync(documentId, TenantId, cancellationToken) is { } document
            && await RefuseKeptAsync(document.CollectionId, cancellationToken) is { } kept) return kept;
        return await _management.DeleteDocumentAsync(documentId, TenantId, cancellationToken) ? NoContent() : NotFound();
    }

    /// <summary>
    /// <c>POST api/admin/rag/collections/{collectionId}/search</c>. Runs a search against a collection (an admin test of retrieval).
    /// With <c>agentId</c> the search follows that agent's search rule; <c>tags</c> keeps documents with one of them. The answer is the
    /// list of results; with <c>?explain=true</c> it is <c>{ results, summary, settings }</c> and each result says why it ranked.
    /// </summary>
    /// <param name="collectionId">Collection id (a GUID route segment).</param>
    /// <param name="request">Body <c>{ query, limit, agentId?, tags? }</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="explain">Whether to answer with the explanation.</param>
    /// <returns><c>200</c>; <c>404</c> <c>{ message }</c> for an unknown collection or agent; <c>400</c> <c>{ message }</c> for invalid input.</returns>
    [HttpPost("collections/{collectionId:guid}/search")]
    public async Task<IActionResult> Search(
        Guid collectionId,
        [FromBody] RagSearchRequest request,
        CancellationToken cancellationToken,
        [FromQuery] bool explain = false)
    {
        try
        {
            var filter = new RagDocumentFilter(request.Tags);
            if (!explain && request.AgentId is null && filter.IsEmpty)
            {
                return Ok(await _management.SearchAsync(collectionId, TenantId, request.Query, request.Limit, cancellationToken));
            }

            var (agentId, unknown) = await ResolveSimulatedAgentAsync(request.AgentId, cancellationToken);
            if (unknown is not null)
            {
                return unknown;
            }

            var outcome = await _management.SearchExplainedAsync(
                collectionId, TenantId, request.Query, request.Limit, agentId, filter, cancellationToken);
            return explain
                ? Ok(outcome)
                : Ok(outcome.Results.Select(result => new RagQueryResult(result.Content, result.Score, result.Metadata)).ToList());
        }
        catch (KeyNotFoundException exception)
        {
            return NotFound(new { message = exception.Message });
        }
        catch (Exception exception)
            when (exception is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>GET api/admin/rag/collections/{collectionId}/search-settings/effective?agentId=</c>. The search settings in force, where they
    /// come from and whether this host can expand queries.
    /// </summary>
    [HttpGet("collections/{collectionId:guid}/search-settings/effective")]
    public async Task<IActionResult> EffectiveSearchSettings(
        Guid collectionId,
        [FromQuery] Guid? agentId = null,
        CancellationToken cancellationToken = default)
    {
        var (agent, unknown) = await ResolveSimulatedAgentAsync(agentId, cancellationToken);
        if (unknown is not null)
        {
            return unknown;
        }

        try
        {
            return Ok(await _management.GetSearchSettingsAsync(collectionId, TenantId, agent, cancellationToken));
        }
        catch (KeyNotFoundException exception)
        {
            return NotFound(new { message = exception.Message });
        }
        catch (Exception exception)
            when (exception is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    // An agent of another tenant, or none with that id, is not silently searched with the default rule.
    private async Task<(AgentId? Agent, IActionResult? Error)> ResolveSimulatedAgentAsync(Guid? id, CancellationToken cancellationToken)
    {
        if (id is not { } value)
        {
            return (null, null);
        }

        var agentId = new AgentId(value);
        return _agents is not null && await _agents.GetAsync(agentId, TenantId, cancellationToken: cancellationToken) is not null
            ? (agentId, null)
            : (null, NotFound(new { message = "Agent not found." }));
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
    private async Task<IActionResult> DocumentCreatedOrAcceptedAsync(
        Guid collectionId,
        RagDocumentRecord document,
        CancellationToken cancellationToken)
    {
        var response = await DocumentResponseAsync(document, cancellationToken);
        return document.Status == RagDocumentStatus.Processing
            ? Accepted(response)
            : CreatedAtAction(
                nameof(ListDocuments),
                new { collectionId },
                response);
    }

    private async Task<IReadOnlySet<Guid>> ReferenceOnlyAsync(Guid[] documentIds, CancellationToken cancellationToken)
        => _sourceSettings is null
            ? new HashSet<Guid>()
            : await _sourceSettings.GetReferenceOnlyAsync(TenantId, documentIds, cancellationToken);

    private async Task<object> DocumentResponseAsync(
        RagDocumentRecord document,
        CancellationToken cancellationToken,
        bool replaced = false)
    {
        var referenceOnly = await ReferenceOnlyAsync([document.Id], cancellationToken);
        return ToDocumentResponse(document, referenceOnly.Contains(document.Id), replaced);
    }

    private ObjectResult SourceSettingsUnavailable()
        => StatusCode(StatusCodes.Status501NotImplemented, new { message = "Source downloads are not available on this host." });

    private IActionResult? SourceAccessError(RagSourceAccess? access)
        => access is { } value && !Enum.IsDefined(value)
            ? BadRequest(new { message = "sourceAccess must be FollowTenant or ReferenceOnly." })
            : null;

    private static RagSourceUpload ToSourceUpload(IFormFile file)
        => new(
            file.OpenReadStream,
            file.Length,
            Path.GetFileName(file.FileName),
            string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType);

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
            return await DocumentCreatedOrAcceptedAsync(collectionId, document, cancellationToken);
        }
        catch (RagDocumentTooLargeException tooLarge)
        {
            return TooLarge(tooLarge);
        }
        catch (RagDuplicateDocumentException duplicate)
        {
            if (replace && duplicate.ExistingStatus != RagDocumentStatus.Deleting)
            {
                try
                {
                    var updated = await _management.UpdateDocumentAsync(
                        duplicate.ExistingDocumentId,
                        TenantId,
                        command,
                        chunkingOptions,
                        cancellationToken);
                    if (updated is not null)
                    {
                        return Ok(await DocumentResponseAsync(updated, cancellationToken, replaced: true));
                    }
                }
                catch (RagDocumentTooLargeException tooLarge)
                {
                    return TooLarge(tooLarge);
                }
            }

            return DuplicateConflict(duplicate);
        }
    }

    private IActionResult TooLarge(RagDocumentTooLargeException tooLarge)
        => StatusCode(StatusCodes.Status413PayloadTooLarge, new
        {
            code = RagDocumentTooLargeException.Code,
            message = tooLarge.Message,
            limit = tooLarge.Limit,
            actual = tooLarge.Actual,
            unit = tooLarge.LimitName
        });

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

    private static object ToDocumentResponse(RagDocumentRecord document, bool referenceOnly, bool replaced = false)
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
            SourceAccess = referenceOnly ? RagSourceAccess.ReferenceOnly : RagSourceAccess.FollowTenant,
            HasSourceFile = document.SourceFile is not null,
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
/// <param name="ScopeLabel">Scope the collection belongs to; omitted leaves it unchanged on update, blank removes it.</param>
public sealed record SaveRagCollectionRequest(
    string Name,
    string? Description,
    int? EmbeddingDimensions,
    bool IsEnabled,
    HybridSearchConfig? HybridSearch = null,
    bool? QueryLogEnabled = null,
    string? EmbeddingModuleName = null,
    string? EmbeddingModel = null,
    string? ScopeLabel = null)
{
    /// <summary>Maps the request to the create/update command of the management service.</summary>
    public SaveRagCollectionCommand ToCommand()
        => new(Name, Description, EmbeddingDimensions, IsEnabled, HybridSearch, QueryLogEnabled, EmbeddingModuleName, EmbeddingModel, ScopeLabel)
        {
            ClearHybridSearch = ClearHybridSearch
        };

    /// <summary>On update, removes the collection's own search settings, so it follows the common ones again.</summary>
    public bool ClearHybridSearch { get; init; }
}

/// <summary>Body of <c>POST api/admin/rag/embedding-dimension</c>.</summary>
/// <param name="EmbeddingModuleName">Embedding module; empty follows the host default.</param>
/// <param name="EmbeddingModel">Embedding model of that module; empty uses the module's.</param>
public sealed record RagEmbeddingDimensionRequest(string? EmbeddingModuleName = null, string? EmbeddingModel = null);

/// <summary>Body of <c>PUT api/admin/rag/import-settings</c>.</summary>
/// <param name="MaxUploadBatchSize">Most files in one import batch; at least 1.</param>
/// <param name="MaxFileSizeMb">Largest accepted file, in megabytes; at least 1.</param>
/// <param name="AllowedExtensions">Accepted file extensions, each with a leading dot; at least one is required.</param>
public sealed record SaveRagImportSettingsRequest(
    int MaxUploadBatchSize,
    int MaxFileSizeMb,
    IReadOnlyList<string> AllowedExtensions);

/// <summary>Body of <c>PUT api/admin/rag/source-settings</c>.</summary>
/// <param name="AllowSourceDownload">Whether the tenant allows downloading source documents; required.</param>
public sealed record SaveRagSourceSettingsRequest(bool? AllowSourceDownload = null);

/// <summary>Body of <c>PUT api/admin/rag/documents/{documentId}/source-access</c>.</summary>
/// <param name="SourceAccess">The choice for the document, by name; required.</param>
public sealed record SaveRagSourceAccessRequest(
    [property: System.Text.Json.Serialization.JsonConverter(typeof(NamedEnumConverter<RagSourceAccess>))]
    RagSourceAccess? SourceAccess = null);

/// <summary>Form of <c>POST api/admin/rag/collections/{collectionId}/import</c>.</summary>
public sealed class ImportRagCollectionRequest
{
    /// <summary>The files to import (form files); at least one, at most the tenant's batch size.</summary>
    public IReadOnlyList<IFormFile> Files { get; init; } = [];
    /// <summary>Whether the files may be downloaded (<c>FollowTenant</c> or <c>ReferenceOnly</c>); omitted follows the tenant for new documents.</summary>
    public RagSourceAccess? SourceAccess { get; init; }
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
/// <param name="PolicyId">Add only: RAG policy whose chunking is the default for fields not sent.</param>
/// <param name="Strategy">Add only: chunking strategy, as on an upload.</param>
/// <param name="MaxTokensPerChunk">Add only: upper bound of tokens per chunk.</param>
/// <param name="OverlapTokens">Add only: tokens repeated between chunks.</param>
/// <param name="SemanticBreakpointPercentile">Add only: breakpoint percentile of the semantic strategy.</param>
public sealed record SaveRagDocumentRequest(
    string Title,
    string? Description,
    IReadOnlyList<string>? Tags,
    int Importance,
    string? FileName,
    string? ContentType,
    string? Content,
    Guid? PolicyId = null,
    ChunkingStrategyKind? Strategy = null,
    int? MaxTokensPerChunk = null,
    int? OverlapTokens = null,
    double? SemanticBreakpointPercentile = null)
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
    /// <summary>Whether the file may be downloaded (<c>FollowTenant</c> or <c>ReferenceOnly</c>); omitted follows the tenant, or keeps the choice of a replaced document.</summary>
    public RagSourceAccess? SourceAccess { get; init; }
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
/// <param name="AgentId">Agent whose search policy is simulated; none when omitted.</param>
/// <param name="Tags">Only documents that carry these tags; all documents when omitted.</param>
public sealed record RagSearchRequest(string Query, int Limit = 5, Guid? AgentId = null, IReadOnlyList<string>? Tags = null);
