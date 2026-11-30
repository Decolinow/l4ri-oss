using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Read-only explorer over the graph store that is active for the tenant (the RAG document graph: entities extracted from chunks, the
/// chunks that mention them and which entities are mentioned together). Administrators only, scoped to the caller's tenant, bounded
/// (page size, neighbors, sources) and typed: a client sends a name, a type or an entity id, never a query. The store behind it
/// answers through <see cref="IGraphExplorer"/>; a store that does not implement it answers 501.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.KnowledgeManage)]
[RequireTenantClaim]
[Route("api/admin/graph")]
public sealed class GraphAdminController(IGraphStoreResolver? graphStores = null, IRagInspectionService? inspection = null) : ControllerBase
{
    internal const int MaxPageSize = 100;
    internal const int MaxOffset = 10_000;
    internal const int MaxNeighbors = 50;
    internal const int MaxSources = 50;
    internal const int MaxQueryLength = 100;
    internal const int MaxTypeLength = 64;
    internal const int MaxIdLength = 200;

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";

    /// <summary>
    /// <c>GET api/admin/graph/summary</c>. Totals of the tenant's active RAG document graph, as the graph store reports them. Needs
    /// <c>lari.knowledge.manage</c>. Returns 200 with the store's summary, or 501 when the active graph store does not support exploration.
    /// </summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpGet("summary")]
    public async Task<IActionResult> Summary(CancellationToken cancellationToken)
    {
        var explorer = await ResolveAsync(cancellationToken);
        if (explorer is null) return Unavailable();
        return Ok(await explorer.GetSummaryAsync(TenantId, cancellationToken));
    }

    /// <summary>
    /// <c>GET api/admin/graph/entities?q=&amp;type=&amp;limit=&amp;offset=</c>. Searches the entities by name text and type. Needs
    /// <c>lari.knowledge.manage</c>. Returns 200 with <c>items</c>, <c>limit</c>, <c>offset</c> and <c>hasMore</c>; 400 when <paramref name="limit"/>
    /// is outside 1 to 100 (default 25), <paramref name="offset"/> is outside 0 to 10000, <paramref name="q"/> is over 100 characters,
    /// <paramref name="type"/> is over 64 characters, or either contains control characters; 501 when the store does not support exploration.
    /// </summary>
    /// <param name="q">Optional text to search in the entity name.</param>
    /// <param name="type">Optional entity type filter.</param>
    /// <param name="limit">Page size, 1 to 100.</param>
    /// <param name="offset">Entities to skip, 0 to 10000.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpGet("entities")]
    public async Task<IActionResult> Search(
        [FromQuery] string? q,
        [FromQuery] string? type,
        [FromQuery] int limit = 25,
        [FromQuery] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > MaxPageSize) return BadRequest(new { message = $"limit must be between 1 and {MaxPageSize}." });
        if (offset is < 0 or > MaxOffset) return BadRequest(new { message = $"offset must be between 0 and {MaxOffset}." });
        if (q is { Length: > MaxQueryLength }) return BadRequest(new { message = $"q cannot exceed {MaxQueryLength} characters." });
        if (type is { Length: > MaxTypeLength }) return BadRequest(new { message = $"type cannot exceed {MaxTypeLength} characters." });
        if (HasControlCharacters(q) || HasControlCharacters(type)) return BadRequest(new { message = "q and type cannot contain control characters." });

        var explorer = await ResolveAsync(cancellationToken);
        if (explorer is null) return Unavailable();
        // One more than asked, so the caller knows whether another page exists without a count query.
        var found = await explorer.SearchEntitiesAsync(TenantId, q, type, limit + 1, offset, cancellationToken);
        return Ok(new { items = found.Take(limit), limit, offset, hasMore = found.Count > limit });
    }

    /// <summary>
    /// <c>GET api/admin/graph/entities/{entityId}</c>. One entity with up to 50 neighbors and 50 source chunks (the totals and a
    /// <c>truncated</c> flag say when more exist), each source linked to its RAG collection and vector point when it is in the catalog. Needs
    /// <c>lari.knowledge.manage</c>. Returns 200 with a <see cref="GraphEntityDetailResponse"/>; 400 for a blank id, one over 200 characters or with
    /// control characters; 404 when the entity does not exist; 501 when the store does not support exploration.
    /// </summary>
    /// <param name="entityId">The entity id as the graph store reports it.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpGet("entities/{entityId}")]
    public async Task<IActionResult> Entity(string entityId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(entityId) || entityId.Length > MaxIdLength || HasControlCharacters(entityId))
        {
            return BadRequest(new { message = "A valid entity id is required." });
        }

        var explorer = await ResolveAsync(cancellationToken);
        if (explorer is null) return Unavailable();
        var detail = await explorer.GetEntityAsync(TenantId, entityId, MaxNeighbors, MaxSources, cancellationToken);
        if (detail is null) return NotFound();

        // Each source carries where it lives in the RAG catalog, so the explorer can link to the RAG tab.
        var links = inspection is null
            ? new Dictionary<(string DocumentId, int ChunkIndex), RagSourceLink>()
            : await inspection.ResolveSourcesAsync(TenantId, detail.Sources, cancellationToken);
        return Ok(new GraphEntityDetailResponse(
            detail.Entity, detail.Neighbors, detail.TotalNeighbors,
            detail.Sources.Select(source => ToSourceResponse(source, links)).ToList(),
            detail.TotalSources, detail.Truncated));
    }

    private static GraphEntitySourceResponse ToSourceResponse(
        GraphEntitySource source, IReadOnlyDictionary<(string DocumentId, int ChunkIndex), RagSourceLink> links)
    {
        RagSourceLink? link = source.DocumentId is null ? null : links.GetValueOrDefault((source.DocumentId, source.ChunkIndex));
        return new GraphEntitySourceResponse(
            source.DocumentId, source.DocumentTitle, source.ChunkId, source.ChunkIndex, source.Excerpt,
            link?.CollectionId, link?.VectorPointId);
    }

    private async Task<IGraphExplorer?> ResolveAsync(CancellationToken cancellationToken)
    {
        if (graphStores is null) return null;
        var handle = await graphStores.ResolveAsync(TenantId, "retrieval", cancellationToken);
        return handle.DocumentStore as IGraphExplorer;
    }

    private ObjectResult Unavailable()
        => StatusCode(StatusCodes.Status501NotImplemented, new { message = "The active graph store does not support exploration." });

    private static bool HasControlCharacters(string? value) => value is not null && value.Any(char.IsControl);
}

/// <summary>An entity with its neighbors and sources; each source says where it lives in the RAG catalog (null when it is not there).</summary>
public sealed record GraphEntityDetailResponse(
    GraphEntitySummary Entity,
    IReadOnlyList<GraphNeighbor> Neighbors,
    int TotalNeighbors,
    IReadOnlyList<GraphEntitySourceResponse> Sources,
    int TotalSources,
    bool Truncated);

/// <summary>A chunk that mentions a graph entity, with where it lives in the RAG catalog.</summary>
/// <param name="DocumentId">The source document id, or null.</param>
/// <param name="DocumentTitle">The document title, or null.</param>
/// <param name="ChunkId">The chunk id.</param>
/// <param name="ChunkIndex">The position of the chunk in its document.</param>
/// <param name="Excerpt">A short excerpt of the chunk text.</param>
/// <param name="CollectionId">The RAG collection holding the document, or null when it is not in the catalog.</param>
/// <param name="VectorPointId">The vector point of the chunk, or null when unknown.</param>
public sealed record GraphEntitySourceResponse(
    string? DocumentId,
    string? DocumentTitle,
    string ChunkId,
    int ChunkIndex,
    string Excerpt,
    Guid? CollectionId,
    string? VectorPointId);
