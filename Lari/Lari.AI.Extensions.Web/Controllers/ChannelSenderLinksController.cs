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

/// <summary>Body of <c>POST api/admin/channels/sender-links</c>.</summary>
public sealed record CreateChannelSenderLinkRequest(string? Channel, string? ChannelAccountId, string? SenderId, string? UserId);

/// <summary>Body of <c>PUT api/admin/channels/sender-links/{id}/permissions</c>.</summary>
public sealed record ChannelSenderPermissionsRequest(
    bool CanConverse, bool CanReceiveNotices, bool CanApproveLow, bool CanApproveMedium, DateTimeOffset? ValidUntil);

/// <summary>
/// Links of channel senders to users of the tenant: who a phone number is, so a reply from it can decide an approval. Binding an
/// identity is user administration, so it needs <c>lari.profiles.manage</c>. Every change is audited.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.ProfilesManage)]
[RequireTenantClaim]
[Route("api/admin/channels/sender-links")]
public sealed class ChannelSenderLinksController(
    IChannelSenderLinkStore links,
    IEffectiveAccessResolver access,
    ISecurityAuditStore? audit = null,
    TimeProvider? clock = null,
    IChannelLinkVerification? verification = null,
    IChannelStepUpAvailability? stepUp = null) : ControllerBase
{
    private const int MaxFieldLength = 128;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary><c>GET</c>. The links of the tenant, revoked ones included.</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
        => Ok(await links.ListAsync(TenantId, cancellationToken));

    /// <summary>
    /// <c>POST</c>. Links a sender to an active user of the tenant. Returns 201, 400 for missing fields or a user without access
    /// to the tenant, or 409 when the sender already has a link. On a channel that needs proof the registered number is
    /// active at once, without the person's confirmation: 503 when the host does not offer it, 400 for a number that is not valid, and the 409 names who has it.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateChannelSenderLinkRequest request, CancellationToken cancellationToken)
    {
        if (!Valid(request.Channel) || !Valid(request.ChannelAccountId) || !Valid(request.SenderId) || !Valid(request.UserId)
            || ChannelSenderLink.NormalizeSender(request.SenderId!).Length == 0)
        {
            return BadRequest(new { message = $"Channel, account, sender and user are required, each at most {MaxFieldLength} characters." });
        }

        if (await access.ResolveAsync(TenantId, request.UserId!.Trim(), cancellationToken) is not { } user)
        {
            return BadRequest(new { message = "The user has no access to this organization." });
        }

        if (ChannelSenderLink.RequiresProof(request.Channel!))
        {
            if (verification is null)
            {
                return Unavailable();
            }

            var written = request.SenderId!;
            var number = string.Concat(written.Where(char.IsAsciiDigit));
            if (number.Length is < 8 or > 15
                || written.Any(character => !char.IsAsciiDigit(character) && character is not ('+' or ' ' or '-' or '(' or ')' or '.')))
            {
                return BadRequest(new { message = "The number is not valid. Write it with the country and area codes." });
            }

            if (await links.FindBySenderAsync(TenantId, ChannelSenderLink.NormalizeChannel(request.Channel!), request.ChannelAccountId!.Trim(),
                    number, cancellationToken) is { } taken)
            {
                var owner = (await access.ResolveAsync(TenantId, taken.UserId, cancellationToken))?.DisplayName;
                return Conflict(new
                {
                    message = string.IsNullOrWhiteSpace(owner)
                        ? "This number is already linked. Revoke that link first."
                        : $"This number is already linked to {owner}. Revoke that link first.",
                    userId = taken.UserId
                });
            }

            return await verification.AuthorizeAsync(
                    TenantId, request.Channel!, request.ChannelAccountId!, request.SenderId!, user.UserId, UserId, cancellationToken)
                is { } authorized
                ? Created($"api/admin/channels/sender-links/{authorized.Id}", authorized)
                : Conflict(new { message = "The number is not valid or is already linked. Check it, or revoke its link first." });
        }

        var link = new ChannelSenderLink
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            Channel = ChannelSenderLink.NormalizeChannel(request.Channel!),
            ChannelAccountId = request.ChannelAccountId!.Trim(),
            SenderId = ChannelSenderLink.NormalizeSender(request.SenderId!),
            UserId = user.UserId,
            CreatedBy = UserId,
            CreatedAt = _clock.GetUtcNow()
        };
        if (!await links.TryAddAsync(link, cancellationToken))
        {
            return Conflict(new { message = "This sender is already linked. Revoke the link first." });
        }

        await AuditAsync(SecurityAuditAction.ChannelSenderLinked, link);
        return Created($"api/admin/channels/sender-links/{link.Id}", link);
    }

    /// <summary><c>DELETE {id}</c>. Revokes a link. Returns 204 or 404.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken cancellationToken)
    {
        if (await links.RevokeAsync(TenantId, id, UserId, _clock.GetUtcNow(), cancellationToken) is not { } link)
        {
            return NotFound();
        }

        await AuditAsync(SecurityAuditAction.ChannelSenderRevoked, link);
        return NoContent();
    }

    /// <summary><c>POST {id}/pause</c>. Stops an active link for a while. Returns 200, 404 or 503.</summary>
    [HttpPost("{id:guid}/pause")]
    public Task<IActionResult> Pause(Guid id, CancellationToken cancellationToken) => SetPausedAsync(id, true, cancellationToken);

    /// <summary><c>POST {id}/resume</c>. Turns a paused link back on. Returns 200, 404 or 503.</summary>
    [HttpPost("{id:guid}/resume")]
    public Task<IActionResult> Resume(Guid id, CancellationToken cancellationToken) => SetPausedAsync(id, false, cancellationToken);

    /// <summary><c>GET {id}/authenticator</c>. Whether the linked person can approve medium-risk actions.</summary>
    [HttpGet("{id:guid}/authenticator")]
    public async Task<IActionResult> Authenticator(Guid id, CancellationToken cancellationToken)
        => await FindAsync(id, cancellationToken) is { } link
            ? Ok(new
            {
                hasAuthenticator = stepUp is not null && await stepUp.CanStepUpAsync(TenantId, link.UserId, cancellationToken)
            })
            : NotFound();

    /// <summary><c>PUT {id}/permissions</c>. What the number may do, and until when. Returns 200, 400, 404 or 409.</summary>
    [HttpPut("{id:guid}/permissions")]
    public async Task<IActionResult> SetPermissions(
        Guid id, [FromBody] ChannelSenderPermissionsRequest request, CancellationToken cancellationToken)
    {
        if (await FindAsync(id, cancellationToken) is not { } link)
        {
            return NotFound();
        }

        if (request.ValidUntil <= _clock.GetUtcNow())
        {
            return BadRequest(new { message = "The end of the validity has to be in the future." });
        }

        var changed = link with
        {
            CanConverse = request.CanConverse,
            CanReceiveNotices = request.CanReceiveNotices,
            CanApproveLow = request.CanApproveLow,
            CanApproveMedium = request.CanApproveMedium,
            ValidUntil = request.ValidUntil
        };
        if (!await links.TryUpdateAsync(changed, cancellationToken))
        {
            return Conflict(new { message = "The link changed meanwhile. Try again." });
        }

        await AuditAsync(SecurityAuditAction.ChannelSenderPermissionsChanged, changed);
        return Ok(changed with { Version = changed.Version + 1 });
    }

    /// <summary>
    /// <c>POST {id}/code</c>. Drops the pending code and asks the person to get a new one; no code is returned here.
    /// Returns 200, 404 or 503.
    /// </summary>
    [HttpPost("{id:guid}/code")]
    public async Task<IActionResult> RestartConfirmation(Guid id, CancellationToken cancellationToken)
    {
        if (verification is null)
        {
            return Unavailable();
        }

        return await verification.RestartConfirmationAsync(TenantId, id, UserId, cancellationToken) is { } link
            ? Ok(link)
            : NotFound();
    }

    private async Task<ChannelSenderLink?> FindAsync(Guid id, CancellationToken cancellationToken)
        => (await links.ListAsync(TenantId, cancellationToken)).FirstOrDefault(link => link.Id == id && !link.Revoked);

    private async Task<IActionResult> SetPausedAsync(Guid id, bool paused, CancellationToken cancellationToken)
    {
        if (verification is null)
        {
            return Unavailable();
        }

        return await verification.SetPausedAsync(TenantId, id, paused, UserId, cancellationToken) is { } link
            ? Ok(link)
            : NotFound();
    }

    private ObjectResult Unavailable()
        => StatusCode(503, new { message = "Linking numbers is not turned on in this installation." });

    private static bool Valid(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= MaxFieldLength && !value.Any(char.IsControl);

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? string.Empty;

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    // Not the request token: the change is made, so its trace must be written. The sender id is personal data and stays out.
    private async Task AuditAsync(SecurityAuditAction action, ChannelSenderLink link)
    {
        if (audit is not null)
        {
            await audit.RecordAsync(
                new SecurityAuditEntry(
                    Guid.CreateVersion7(), link.TenantId, UserId, link.Id.ToString(), action,
                    $"Channel {link.Channel}, account {link.ChannelAccountId}, user {link.UserId}.", _clock.GetUtcNow()),
                CancellationToken.None);
        }
    }
}
