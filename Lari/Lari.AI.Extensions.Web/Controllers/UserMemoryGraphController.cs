using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Extensions.Web.MemoryGraph;
using Lari.AI.Extensions.Web.RateLimiting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The memory graph and the export of the signed-in user. A user always reads their own; the data of another user needs
/// <c>lari.memories.read_all</c> and is audited.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[EnableRateLimiting(LariRateLimitPolicyNames.MemoryGraphPolicy)]
[Route("api/lari/memories")]
public sealed class UserMemoryGraphController : ControllerBase
{
    /// <summary>Most memories the export of a user's data includes.</summary>
    public const int ExportMaxMemories = 1000;

    private readonly MemoryGraphReader _reader;
    private readonly IMemoryGraphStoreResolver? _stores;
    private readonly IMemoryService? _memory;
    private readonly ISecurityAuditStore? _audit;

    /// <summary>Creates the controller; every service is optional and a route answers 404 when the service it needs is missing.</summary>
    /// <param name="memoryAudit">Memory audit store the map view is read from.</param>
    /// <param name="stores">Resolver of the graph store active for the tenant.</param>
    /// <param name="memory">Memory service used by the export.</param>
    /// <param name="audit">Security audit store for the entries written when another user's data is read.</param>
    public UserMemoryGraphController(
        IMemoryAuditStore? memoryAudit = null,
        IMemoryGraphStoreResolver? stores = null,
        IMemoryService? memory = null,
        ISecurityAuditStore? audit = null)
    {
        _reader = new MemoryGraphReader(memoryAudit, stores);
        _stores = stores;
        _memory = memory;
        _audit = audit;
    }

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
    private string CallerId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    private bool TryResolveTarget(string? requested, out string target, out bool other)
    {
        target = string.IsNullOrWhiteSpace(requested) ? CallerId : requested.Trim();
        other = !string.Equals(target, CallerId, StringComparison.Ordinal);
        return !string.IsNullOrEmpty(target) && (!other || LariAuthorization.Has(User, LariPermissions.MemoriesReadAll));
    }

    private IActionResult MissingPermission()
        => StatusCode(StatusCodes.Status403Forbidden, new
        {
            code = "permission_required",
            permission = LariPermissions.MemoriesReadAll,
            message = $"Reading the memories of another user needs the permission {LariPermissions.MemoriesReadAll}."
        });

    /// <summary>The graph of the caller (<c>mode=map</c> by default, or <c>entities</c>); see <c>GET /api/admin/memory/graph</c> for the filters.</summary>
    [HttpGet("graph")]
    public async Task<IActionResult> Graph([FromQuery] MemoryGraphQuery query, CancellationToken cancellationToken)
    {
        if (!TryResolveTarget(query.UserId, out var target, out var other)) return MissingPermission();

        var result = await _reader.ReadAsync(TenantId, target, query, cancellationToken);
        if (result.Error is { } error) return StatusCode(error.Status, new { code = error.Code, message = error.Message });

        Lari.AI.Runtime.LariDiagnostics.MemoryGraphViewRequestsCounter.Add(
            1,
            new KeyValuePair<string, object?>("mode", result.Mode),
            new KeyValuePair<string, object?>("scope", other ? "other" : "own"));

        if (other)
        {
            await RecordAsync(
                SecurityAuditAction.MemoryGraphViewed,
                target,
                new { mode = result.Mode, filters = result.FilterNames, nodes = result.View!.Nodes.Count },
                cancellationToken);
        }

        return Ok(new
        {
            mode = result.Mode,
            userId = target,
            nodes = result.View!.Nodes,
            edges = result.View.Edges,
            totals = result.View.Totals,
            truncated = result.View.Truncated,
            extractorVersion = result.View.ExtractorVersion
        });
    }

    /// <summary>
    /// The memories of the caller (up to 1000, newest first, with the full content when it can be read) together with the graph derived
    /// from them (entities, relations and their evidence quotes). Another user's export needs <c>lari.memories.read_all</c> and is audited.
    /// </summary>
    [HttpGet("export")]
    public async Task<IActionResult> Export([FromQuery] string? userId, CancellationToken cancellationToken)
    {
        if (_memory is null) return NotFound();
        if (!TryResolveTarget(userId, out var target, out var other)) return MissingPermission();

        var entries = await _memory.ListByUserAsync(TenantId, target, ExportMaxMemories, cancellationToken);
        var memories = new List<object>(entries.Count);
        foreach (var entry in entries)
        {
            var full = string.IsNullOrWhiteSpace(entry.MemoryId) ? null : await _memory.GetAsync(TenantId, target, entry.MemoryId, cancellationToken);
            memories.Add(new
            {
                id = entry.MemoryId,
                content = full?.Content ?? entry.Detail,
                category = full?.Category ?? entry.Category,
                tags = full?.Tags ?? entry.Tags,
                createdAt = entry.Timestamp,
                sessionId = entry.SessionId,
                runId = entry.RunId
            });
        }

        var handle = _stores is null ? null : await _stores.ResolveAsync(TenantId, cancellationToken);
        var graph = handle is null
            ? []
            : await handle.Explorer.ExportUserAsync(TenantId, target, ExportMaxMemories, cancellationToken);

        if (other)
        {
            await RecordAsync(
                SecurityAuditAction.MemoryExported, target, new { memories = memories.Count, graphMemories = graph.Count }, cancellationToken);
        }

        return Ok(new { userId = target, exportedAt = DateTimeOffset.UtcNow, memories, graph });
    }

    private async Task RecordAsync(SecurityAuditAction action, string identifier, object detail, CancellationToken cancellationToken)
    {
        if (_audit is null) return;
        await _audit.RecordAsync(
            new SecurityAuditEntry(
                Guid.CreateVersion7(), TenantId, CallerId, identifier, action, JsonSerializer.Serialize(detail), DateTimeOffset.UtcNow),
            cancellationToken);
    }
}
