using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Text.Json;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Lists and erases the long-term memories of a user. Every user may list and erase their own memories; an
/// administrator may do so for any user of the tenant, and each such read or erase of another user's memories is
/// recorded in the security audit (who, which user, never the text), and so is a search of the administrator browse. The list holds memory ids and short excerpts, not the full
/// memory content.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/memories")]
public sealed class UserMemoriesController(
    IMemoryService? memory = null,
    IMemoryAuditStore? memoryAudit = null,
    ISecurityAuditStore? securityAudit = null,
    IUserPreferencesStore? preferences = null) : ControllerBase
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
        if (IsOther(target))
        {
            await RecordAsync(SecurityAuditAction.MemoriesListedByOther, target, new { count = entries.Count }, cancellationToken);
        }

        return Ok(entries.Select(e => new { id = e.MemoryId, excerpt = e.Detail, createdAt = e.Timestamp, e.SessionId, e.RunId, e.Category, e.AgentScope, Tiers = TierNames(e) }));
    }

    /// <summary>
    /// <c>GET api/lari/memories/choices?sessionId=</c>. The caller's own memory choices: <c>paused</c> and whether that
    /// conversation is <c>excluded</c>. Returns 200; 404 when no memory service is configured; 501 when preferences are not stored.
    /// </summary>
    [HttpGet("choices")]
    public async Task<IActionResult> GetChoices([FromQuery] string? sessionId, CancellationToken cancellationToken)
    {
        if (memory is null) return NotFound();
        if (preferences is null) return ChoicesNotSupported();
        var choices = await MemoryUserChoices.ReadAsync(preferences, TenantId, CallerId, cancellationToken);
        return Ok(Describe(choices, sessionId));
    }

    /// <summary>
    /// <c>PUT api/lari/memories/choices</c>. Pauses or resumes the caller's memory, or stops and restarts remembering one
    /// conversation. What was already remembered stays. Returns 200, 400, 404, 409 (too many excluded conversations) or 501.
    /// </summary>
    [HttpPut("choices")]
    public async Task<IActionResult> PutChoices([FromBody] UpdateMemoryChoicesRequest request, CancellationToken cancellationToken)
    {
        if (memory is null) return NotFound();
        if (preferences is null) return ChoicesNotSupported();
        var sessionId = request.SessionId?.Trim();
        if (request.Excluded is not null && !MemoryUserChoices.IsSessionId(sessionId))
        {
            return BadRequest(new { message = "A valid sessionId is required to change one conversation." });
        }

        var stored = await preferences.GetAsync(TenantId, CallerId, cancellationToken);
        var values = new Dictionary<string, string>(stored?.Values ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        if (request.Paused is { } paused) values[MemoryUserChoices.PausedKey] = paused ? "on" : "off";
        if (request.Excluded is { } excluded)
        {
            var key = MemoryUserChoices.ExcludedPrefix + sessionId;
            if (!excluded)
            {
                values.Remove(key);
            }
            else if (!values.ContainsKey(key))
            {
                // The oldest exclusion is never dropped to make room: that conversation would be remembered again.
                if (MemoryUserChoices.From(values).ExcludedSessions.Count >= MemoryUserChoices.MaxExcludedSessions)
                {
                    return Conflict(new { message = "Too many conversations are excluded. Pause the memory instead." });
                }

                values[key] = "on";
            }
        }

        var saved = await preferences.UpsertAsync(
            new UserPreferences(TenantId, CallerId, values, DateTimeOffset.UtcNow), cancellationToken);
        return Ok(Describe(MemoryUserChoices.From(saved.Values), sessionId));
    }

    private static object Describe(MemoryUserChoices choices, string? sessionId)
        => new { paused = choices.Paused, excluded = sessionId is not null && choices.ExcludedSessions.Contains(sessionId.Trim()) };

    private ObjectResult ChoicesNotSupported()
        => StatusCode(StatusCodes.Status501NotImplemented, new { message = "This host does not store user preferences." });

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
        if (IsOther(target))
        {
            // Erasing the data of another user leaves a trace or does not happen: without an audit store the request is refused, and the
            // entry that says it started is written before anything is deleted (a failed write stops the request with nothing erased).
            if (securityAudit is null) return AuditRequired();
            await RecordAsync(SecurityAuditAction.MemoriesErasedByOther, target, new { phase = "started" }, cancellationToken);
        }

        var deleted = await memory.DeleteAllForUserAsync(TenantId, target, cancellationToken);
        if (IsOther(target))
        {
            await RecordAsync(SecurityAuditAction.MemoriesErasedByOther, target, new { phase = "completed", deleted }, cancellationToken);
        }

        return Ok(new { deleted });
    }

    /// <summary>
    /// Administrators only: the live memories of every user of the tenant, newest first, with optional filters (user, agent, session,
    /// run, a case-insensitive text in the excerpt, a date range) and paging. The view reads the live memories page by page, newest
    /// first, up to <see cref="BrowseWindow"/> memories before the filters that the store cannot apply; <c>truncated</c> says it stopped there; each item carries the id, the owner, the excerpt (not the full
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
        if (offset is < 0 or > MaxOffset) return BadRequest(new { message = $"offset must be between 0 and {MaxOffset}." });

        MemoryTierKind? wantedTier = null;
        if (!string.IsNullOrWhiteSpace(tier))
        {
            if (!Enum.TryParse<MemoryTierKind>(tier.Trim(), ignoreCase: true, out var parsedTier))
            {
                return BadRequest(new { message = "tier must be FullText, Vector or Graph." });
            }

            wantedTier = parsedTier;
        }

        var needle = q?.Trim();
        var matches = new List<MemoryAuditEntry>();
        var scanned = 0;
        var truncated = false;
        MemoryMapCursor? cursor = null;
        while (true)
        {
            // The store answers one page of the live memories at a time by a keyset cursor, newest first; the filters it cannot
            // apply (session, run, tier, the excerpt text) are applied here, so the view is not limited to the newest rows.
            var page = await memoryAudit.QueryLiveWritesAsync(
                TenantId,
                new MemoryMapQuery(
                    string.IsNullOrWhiteSpace(userId) ? null : userId.Trim(),
                    agentId,
                    string.IsNullOrWhiteSpace(category) ? null : category.Trim(),
                    Tags: null,
                    Text: null,
                    from,
                    to,
                    MemoryMapQuery.MaximumLimit,
                    cursor),
                cancellationToken);
            scanned += page.Items.Count;
            matches.AddRange(page.Items
                .Where(entry => string.IsNullOrWhiteSpace(sessionId) || string.Equals(entry.SessionId, sessionId.Trim(), StringComparison.Ordinal))
                .Where(entry => string.IsNullOrWhiteSpace(runId) || string.Equals(entry.RunId, runId.Trim(), StringComparison.Ordinal))
                .Where(entry => wantedTier is null || entry.Tiers?.Contains(wantedTier.Value) == true)
                .Where(entry => string.IsNullOrEmpty(needle) || entry.Detail.Contains(needle, StringComparison.OrdinalIgnoreCase)));
            truncated |= page.ScanTruncated;
            if (page.Next is null)
            {
                break;
            }

            if (scanned >= BrowseWindow)
            {
                truncated = true;
                break;
            }

            cursor = page.Next;
        }

        var targetUser = userId?.Trim();
        if (string.IsNullOrEmpty(targetUser) || IsOther(targetUser))
        {
            var filters = new (string Name, bool Set)[]
            {
                ("agent", agentId is not null), ("session", !string.IsNullOrWhiteSpace(sessionId)), ("run", !string.IsNullOrWhiteSpace(runId)),
                ("category", !string.IsNullOrWhiteSpace(category)), ("tier", wantedTier is not null), ("text", !string.IsNullOrEmpty(needle)),
                ("from", from is not null), ("to", to is not null)
            };
            await RecordAsync(
                SecurityAuditAction.MemoriesBrowsed,
                string.IsNullOrEmpty(targetUser) ? "*" : targetUser,
                new { filters = filters.Where(f => f.Set).Select(f => f.Name), total = matches.Count, offset, limit },
                cancellationToken);
        }

        return Ok(new
        {
            total = matches.Count,
            truncated,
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
                agentScope = e.AgentScope,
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
        var owner = await TryEraseAsync(
            memoryId,
            cancellationToken,
            // The entry is written before the delete, so a failed write erases nothing.
            audited: (other, id) => RecordAsync(SecurityAuditAction.MemoriesErasedByOther, other, new { memoryIds = new[] { id } }, cancellationToken));
        if (owner is null) return NotFound();
        if (owner.Length == 0) return AuditRequired();
        return Ok(new { deleted = 1 });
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
        var erasedOfOthers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var owner = await TryEraseAsync(id, cancellationToken);
            if (owner is null) continue;
            if (owner.Length == 0) return deleted == 0 ? AuditRequired() : Ok(new { deleted, skipped = ids.Count - deleted });
            deleted++;
            if (IsOther(owner))
            {
                if (!erasedOfOthers.TryGetValue(owner, out var erased)) erasedOfOthers[owner] = erased = [];
                erased.Add(id);
            }
        }

        foreach (var (owner, erased) in erasedOfOthers)
        {
            await RecordAsync(SecurityAuditAction.MemoriesErasedByOther, owner, new { memoryIds = erased }, cancellationToken);
        }

        return Ok(new { deleted, skipped = ids.Count - deleted });
    }

    /// <summary>Deletes the memory when the caller may; returns the id of the user it belonged to, or <c>null</c> when nothing was deleted.</summary>
    private async Task<string?> TryEraseAsync(
        string memoryId, CancellationToken cancellationToken, Func<string, string, Task>? audited = null)
    {
        if (string.IsNullOrWhiteSpace(memoryId) || memoryId.Length > 200) return null;
        var entry = await memoryAudit!.GetWriteEntryAsync(TenantId, memoryId.Trim(), cancellationToken);
        if (entry is null || !IsLiveWrite(entry)) return null;
        if (!ManagesAllMemories && !string.Equals(entry.UserId, CallerId, StringComparison.Ordinal)) return null;
        if (IsOther(entry.UserId))
        {
            // The memory of another user is not erased when the erasure cannot be traced: an empty owner says so to the caller.
            if (securityAudit is null) return string.Empty;
            if (audited is not null) await audited(entry.UserId, entry.MemoryId!);
        }

        await memory!.DeleteAsync(TenantId, entry.UserId, entry.MemoryId!, cancellationToken);
        return entry.UserId;
    }

    private ObjectResult AuditRequired()
        => Conflict(new { message = "The memories of another user are erased only when a security audit store is configured, so that the erasure is recorded." });

    private bool IsOther(string userId) => !string.Equals(userId, CallerId, StringComparison.Ordinal);

    private async Task RecordAsync(SecurityAuditAction action, string identifier, object detail, CancellationToken cancellationToken)
    {
        if (securityAudit is null) return;
        await securityAudit.RecordAsync(
            new SecurityAuditEntry(
                Guid.CreateVersion7(), TenantId, CallerId, identifier, action, JsonSerializer.Serialize(detail), DateTimeOffset.UtcNow),
            cancellationToken);
    }

    private static string[]? TierNames(MemoryAuditEntry entry)
        => entry.Tiers?.Select(tier => tier.ToString()).ToArray();

    private static bool IsLiveWrite(MemoryAuditEntry entry)
        => entry.Action == MemoryAuditAction.Write && entry.DeletedAt is null && !string.IsNullOrWhiteSpace(entry.MemoryId);

    internal const int BrowseWindow = 10_000;
    internal const int MaxBulk = 100;
    internal const int MaxOffset = 10_000;

    /// <summary>Body of the bulk erase call.</summary>
    /// <param name="Ids">The memory ids to delete: at least one and at most 100 after trimming blanks and duplicates.</param>
    public sealed record EraseMemoriesRequest(IReadOnlyList<string>? Ids);

    /// <summary>Body of the memory choices call; a field left out keeps its stored value.</summary>
    /// <param name="Paused">Pauses (true) or resumes (false) the memory.</param>
    /// <param name="SessionId">The conversation <paramref name="Excluded"/> is about.</param>
    /// <param name="Excluded">Stops (true) or restarts (false) remembering that conversation.</param>
    public sealed record UpdateMemoryChoicesRequest(bool? Paused, string? SessionId, bool? Excluded);

    private bool TryResolveTarget(string? requested, out string target)
    {
        target = string.IsNullOrWhiteSpace(requested) ? CallerId : requested.Trim();
        if (string.IsNullOrEmpty(target)) return false;
        return ManagesAllMemories || string.Equals(target, CallerId, StringComparison.Ordinal);
    }
}
