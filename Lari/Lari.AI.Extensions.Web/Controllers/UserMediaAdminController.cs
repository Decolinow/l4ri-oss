using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Storage.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Text.Json;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The media of another user of the tenant, for an administrator with <c>lari.media.manage_all</c>: the list of metadata and the deletion of
/// one item. There is no route to read the content. Every call is written to the security audit and is refused without an audit store.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.MediaManageAll)]
[RequireTenantClaim]
[Route("api/admin/media")]
public sealed class UserMediaAdminController(IUserMediaStore? store = null, ISecurityAuditStore? securityAudit = null) : ControllerBase
{
    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";

    /// <summary><c>GET api/admin/media?userId=</c>: the media metadata of the user, newest first. Never the bytes or the storage key.</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? userId, CancellationToken cancellationToken)
    {
        if (Refused(userId) is { } refused)
        {
            return refused;
        }

        var items = await store!.ListAsync(TenantId, userId!.Trim(), cancellationToken);
        await RecordAsync(SecurityAuditAction.MediaListedByAdmin, userId.Trim(), new { count = items.Count }, cancellationToken);
        return Ok(items.Select(record => new
        {
            mediaId = record.MediaId,
            contentType = record.ContentType,
            sizeBytes = record.SizeBytes,
            source = record.Source,
            createdAt = record.CreatedAt,
            expiresAt = record.ExpiresAt,
            state = record.State.ToString().ToLowerInvariant(),
            sessionId = record.SessionId
        }));
    }

    /// <summary><c>DELETE api/admin/media/{mediaId}?userId=</c>: deletes one item of the user. 204, or 404 when the user has no such item.</summary>
    [HttpDelete("{mediaId}")]
    public async Task<IActionResult> Delete(string mediaId, [FromQuery] string? userId, CancellationToken cancellationToken)
    {
        if (Refused(userId) is { } refused)
        {
            return refused;
        }

        // The entry is written before the deletion: a deletion that cannot be traced does not happen.
        await RecordAsync(SecurityAuditAction.MediaDeletedByAdmin, userId!.Trim(), new { mediaId }, cancellationToken);
        return await store!.DeleteAsync(TenantId, userId.Trim(), mediaId, cancellationToken)
            ? NoContent()
            : NotFound(new { code = "user_media_not_found", message = "The user has no media with that id." });
    }

    private IActionResult? Refused(string? userId)
    {
        if (store is null)
        {
            return NotFound(new { code = "user_media_not_configured", message = "The user media store is not configured on this host." });
        }

        if (securityAudit is null)
        {
            return Conflict(new { code = "audit_required", message = "The media of another user is reached only when a security audit store is configured." });
        }

        return string.IsNullOrWhiteSpace(userId)
            ? BadRequest(new { code = "user_required", message = "userId is required." })
            : null;
    }

    private async Task RecordAsync(SecurityAuditAction action, string userId, object detail, CancellationToken cancellationToken)
        => await securityAudit!.RecordAsync(
            new SecurityAuditEntry(
                Guid.CreateVersion7(),
                TenantId,
                User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty,
                userId,
                action,
                JsonSerializer.Serialize(detail),
                DateTimeOffset.UtcNow),
            cancellationToken);
}
