using System.Security.Claims;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Voice.Links;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Api.Controllers;

/// <summary>A linked voice. The voice id and its hash are never part of it.</summary>
public sealed record AlexaVoiceLinkView(Guid Id, DateTimeOffset LinkedAt);

/// <summary>The caller's own linked voices. While the host has no voice linking the list answers 204 and the other routes 404.</summary>
[ApiController]
[Authorize]
[DenyPersonalToken]
[RequireTenantClaim]
[Route("api/me/alexa/voice-links")]
[RequireAlexaAccess]
public sealed class AlexaVoiceLinksController : ControllerBase
{
    private VoiceLinkService? Links => HttpContext.RequestServices.GetService<VoiceLinkService>();

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? string.Empty;

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    /// <summary>The voices linked to the caller.</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
        => Links is { } links && UserId.Length > 0
            ? Ok((await links.ListAsync(TenantId, UserId, cancellationToken))
                .Select(link => new AlexaVoiceLinkView(link.Id, link.LinkedAt)).ToArray())
            : NoContent();

    /// <summary>A code to say to the skill. It is returned once.</summary>
    [HttpPost("code")]
    public async Task<IActionResult> Code(CancellationToken cancellationToken)
    {
        if (Links is not { } links || UserId.Length == 0)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-store";
        return Ok(await links.IssueCodeAsync(TenantId, UserId, cancellationToken));
    }

    /// <summary>Unlinks one of the caller's voices, effective immediately.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Unlink(Guid id, CancellationToken cancellationToken)
        => Links is { } links && UserId.Length > 0 && await links.UnlinkAsync(TenantId, UserId, id, cancellationToken)
            ? NoContent()
            : NotFound();
}
