using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Extensions.Web;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Lists and erases the long-term memories of a user. Every user may list and erase their own memories; an
/// administrator may do so for any user of the tenant. The list holds memory ids and short excerpts, not the full
/// memory content.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/memories")]
public sealed class UserMemoriesController(IMemoryService? memory = null, IMemoryAuditStore? memoryAudit = null) : ControllerBase
{
    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
    private string CallerId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
    private bool ManagesAllMemories => LariAuthorization.Has(User, LariPermissions.MemoriesManageAll);

    /// <summary>
    /// <c>GET api/lari/memories?userId=</c>. Lists the long-term memories of a user (id, excerpt, createdAt, sessionId, runId, category and tiers).
    /// Without <paramref name="userId"/> it is the caller's own; another user needs <c>lari.memories.manage_all</c>. Returns 200; 403 when the
    /// target is another user and the caller lacks that permission; 404 when no memory service is configured.
    /// </summary>
    /// <param name="userId">Optional user whose memories to list; defaults to the caller.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? userId, CancellationToken cancellationToken)
    {
        if (memory is null) return NotFound();
        if (!TryResolveTarget(userId, out var target)) return StatusCode(StatusCodes.Status403Forbidden);
        var entries = await memory.ListByUserAsync(TenantId, target, cancellationToken: cancellationToken);
        return Ok(entries.Select(e => new { id = e.MemoryId, excerpt = e.Detail, createdAt = e.Timestamp, e.SessionId, e.RunId, e.Category, Tiers = TierNames(e) }));
    }

    /// <summary>
    /// <c>DELETE api/lari/memories?userId=</c>. Erases every memory of a user from all backends. Without <paramref name="userId"/> it is the
    /// caller's own; another user needs <c>lari.memories.manage_all</c>. Returns 200 with <c>deleted</c> (the count); 403 when the target is
    /// another user and the caller lacks that permission; 404 when no memory service is configured. Not undoable.
    /// </summary>
    /// <param name="userId">Optional user whose memories to erase; defaults to the caller.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpDelete]
    public async Task<IActionResult> EraseAll([FromQuery] string? userId, CancellationToken cancellationToken)
    {
        if (memory is null) return NotFound();
        if (!TryResolveTarget(userId, out var target)) return StatusCode(StatusCodes.Status403Forbidden);
        var deleted = await memory.DeleteAllForUserAsync(TenantId, target, cancellationToken);
        return Ok(new { deleted });
    }

    /// <summary>
    /// Administrators only: the live memories of every user of the tenant, newest first, with optional filters (user, agent, session,
    /// run, a case-insensitive text in the excerpt, a date range) and paging. The window is the newest <see cref="BrowseWindow"/>
    /// audit entries of the tenant (or of the filtered user); each item carries the id, the owner, the excerpt (not the full
    /// content), where it came from, its category and the tiers it was written to (both are null for a memory saved before the audit
    /// entry recorded them, and such a memory is left out when the category or tier filter is used).
    /// </summary>
    [HttpGet("browse")]
    public async Task<IActionResult> Browse(
        [FromQuery] string? userId,
        [FromQuery] Guid? agentId,
        [FromQuery] string? sessionId,
        [FromQuery] string? runId,
        [FromQuery] string? category,
        [FromQuery] string? tier,
        [FromQuery] string? q,
        [FromQuery] DateTimeOffset? from,
        [FromQuery] DateTimeOffset? to,
        [FromQuery] int limit = 25,
        [FromQuery] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        if (!ManagesAllMemories) return StatusCode(StatusCodes.Status403Forbidden);
        if (memoryAudit is null) return NotFound();
        if (limit is < 1 or > 100) return BadRequest(new { message = "limit must be between 1 and 100." });
        if (offset < 0) return BadRequest(new { message = "offset cannot be negative." });

        MemoryTierKind? wantedTier = null;
        if (!string.IsNullOrWhiteSpace(tier))
        {
            if (!Enum.TryParse<MemoryTierKind>(tier.Trim(), ignoreCase: true, out var parsedTier))
            {
                return BadRequest(new { message = "tier must be FullText, Vector or Graph." });
            }

            wantedTier = parsedTier;
        }

        var window = await memoryAudit.ListAsync(
            TenantId, string.IsNullOrWhiteSpace(userId) ? null : userId.Trim(), BrowseWindow, cancellationToken);
        var needle = q?.Trim();
        var matches = window
            .Where(IsLiveWrite)
            .Where(entry => agentId is null || entry.AgentId?.Value == agentId)
            .Where(entry => string.IsNullOrWhiteSpace(sessionId) || string.Equals(entry.SessionId, sessionId.Trim(), StringComparison.Ordinal))
            .Where(entry => string.IsNullOrWhiteSpace(runId) || string.Equals(entry.RunId, runId.Trim(), StringComparison.Ordinal))
            .Where(entry => string.IsNullOrWhiteSpace(category) || string.Equals(entry.Category, category.Trim(), StringComparison.OrdinalIgnoreCase))
            .Where(entry => wantedTier is null || entry.Tiers?.Contains(wantedTier.Value) == true)
            .Where(entry => string.IsNullOrEmpty(needle) || entry.Detail.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .Where(entry => from is null || entry.Timestamp >= from)
            .Where(entry => to is null || entry.Timestamp <= to)
            .OrderByDescending(entry => entry.Timestamp)
            .ToList();

        return Ok(new
        {
            total = matches.Count,
            truncated = window.Count >= BrowseWindow,
            limit,
            offset,
            items = matches.Skip(offset).Take(limit).Select(e => new
            {
                id = e.MemoryId,
                userId = e.UserId,
                excerpt = e.Detail,
                createdAt = e.Timestamp,
                sessionId = e.SessionId,
                runId = e.RunId,
                agentId = e.AgentId?.Value,
                category = e.Category,
                tiers = TierNames(e)
            })
        });
    }

    /// <summary>
    /// Deletes one memory from every backend. An administrator may delete any memory of the tenant, any other user only their own;
    /// a memory that does not exist, is already deleted, or is not the caller's to delete is 404 in each case.
    /// </summary>
    [HttpDelete("{memoryId}")]
    public async Task<IActionResult> EraseOne(string memoryId, CancellationToken cancellationToken)
    {
        if (memory is null || memoryAudit is null) return NotFound();
        return await TryEraseAsync(memoryId, cancellationToken) ? Ok(new { deleted = 1 }) : NotFound();
    }

    /// <summary>Deletes up to <see cref="MaxBulk"/> memories by id under the rule of <see cref="EraseOne"/>; ids that cannot be deleted are counted as skipped.</summary>
    [HttpPost("delete")]
    public async Task<IActionResult> EraseMany([FromBody] EraseMemoriesRequest request, CancellationToken cancellationToken)
    {
        if (memory is null || memoryAudit is null) return NotFound();
        var ids = (request?.Ids ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return BadRequest(new { message = "At least one memory id is required." });
        if (ids.Count > MaxBulk) return BadRequest(new { message = $"At most {MaxBulk} memories can be deleted at once." });

        var deleted = 0;
        foreach (var id in ids)
        {
            if (await TryEraseAsync(id, cancellationToken)) deleted++;
        }

        return Ok(new { deleted, skipped = ids.Count - deleted });
    }

    private async Task<bool> TryEraseAsync(string memoryId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(memoryId) || memoryId.Length > 200) return false;
        var entry = await memoryAudit!.GetWriteEntryAsync(TenantId, memoryId.Trim(), cancellationToken);
        if (entry is null || !IsLiveWrite(entry)) return false;
        if (!ManagesAllMemories && !string.Equals(entry.UserId, CallerId, StringComparison.Ordinal)) return false;
        await memory!.DeleteAsync(TenantId, entry.UserId, entry.MemoryId!, cancellationToken);
        return true;
    }

    private static string[]? TierNames(MemoryAuditEntry entry)
        => entry.Tiers?.Select(tier => tier.ToString()).ToArray();

    private static bool IsLiveWrite(MemoryAuditEntry entry)
        => entry.Action == MemoryAuditAction.Write && entry.DeletedAt is null && !string.IsNullOrWhiteSpace(entry.MemoryId);

    internal const int BrowseWindow = 1_000;
    internal const int MaxBulk = 100;

    /// <summary>Body of the bulk erase call.</summary>
    /// <param name="Ids">The memory ids to delete: at least one and at most 100 after trimming blanks and duplicates.</param>
    public sealed record EraseMemoriesRequest(IReadOnlyList<string>? Ids);

    private bool TryResolveTarget(string? requested, out string target)
    {
        target = string.IsNullOrWhiteSpace(requested) ? CallerId : requested.Trim();
        if (string.IsNullOrEmpty(target)) return false;
        return ManagesAllMemories || string.Equals(target, CallerId, StringComparison.Ordinal);
    }
}
