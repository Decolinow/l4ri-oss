using System.Security.Claims;
using Lari.AI.Api.Security;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Extensions.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>A link as its owner sees it, with the number masked.</summary>
public sealed record MyChannelLink(
    Guid Id, string Channel, ChannelSenderLinkState State, string MaskedNumber, DateTimeOffset? ConfirmedAt, DateTimeOffset? CodeExpiresAt);

/// <summary>The signed-in user's own channel links: see them, get a confirmation code and leave.</summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/me/channels/links")]
public sealed class MeChannelLinksController(
    IChannelSenderLinkStore links,
    ISecurityAuditStore? audit = null,
    TimeProvider? clock = null,
    IChannelLinkVerification? verification = null) : ControllerBase
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary><c>GET</c>. The user's links that are not revoked.</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
        => Ok((await MineAsync(cancellationToken))
            .Select(link => new MyChannelLink(
                link.Id, link.Channel, link.State, ChannelSenderLink.Mask(link.SenderId), link.ConfirmedAt, link.CodeExpiresAt))
            .ToArray());

    /// <summary>
    /// <c>POST {id}/code</c>. A new code for a link that awaits confirmation; the previous one stops working. Returns 200, 404 or
    /// 503.
    /// </summary>
    [HttpPost("{id:guid}/code")]
    public async Task<IActionResult> CreateCode(Guid id, CancellationToken cancellationToken)
    {
        if (verification is null)
        {
            return StatusCode(503, new { message = "Linking numbers is not turned on in this installation." });
        }

        return await verification.CreateCodeAsync(TenantId, id, UserId, cancellationToken) is { } code ? Ok(code) : NotFound();
    }

    /// <summary><c>DELETE {id}</c>. Leaves: revokes the user's own link. Returns 204 or 404.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Leave(Guid id, CancellationToken cancellationToken)
    {
        if (!(await MineAsync(cancellationToken)).Any(link => link.Id == id)
            || await links.RevokeAsync(TenantId, id, UserId, _clock.GetUtcNow(), cancellationToken) is not { } link)
        {
            return NotFound();
        }

        if (audit is not null)
        {
            await audit.RecordAsync(
                new SecurityAuditEntry(
                    Guid.CreateVersion7(), link.TenantId, UserId, link.Id.ToString(), SecurityAuditAction.ChannelSenderRevoked,
                    $"Channel {link.Channel}, number {ChannelSenderLink.Mask(link.SenderId)}: left in the console.", _clock.GetUtcNow()),
                CancellationToken.None);
        }

        return NoContent();
    }

    private async Task<IReadOnlyList<ChannelSenderLink>> MineAsync(CancellationToken cancellationToken)
        => (await links.ListAsync(TenantId, cancellationToken)).Where(link => !link.Revoked && link.UserId == UserId).ToArray();

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? string.Empty;

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
}
