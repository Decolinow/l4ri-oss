using System.Security.Claims;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.OAuthServer;
using Lari.AI.Extensions.Web.OAuthServer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Api.Controllers;

/// <summary>A linked device. No token or hash is ever part of it.</summary>
public sealed record LinkedDeviceView(
    Guid Id, string UserId, string Scope, DateTimeOffset LinkedAt, DateTimeOffset? LastUsedAt, DateTimeOffset ExpiresAt)
{
    internal static LinkedDeviceView From(OAuthLinkGrant grant)
        => new(grant.Id, grant.UserId, grant.Scope, grant.CreatedAt, grant.LastUsedAt, grant.RefreshExpiresAt);
}

/// <summary>The caller's own linked devices. While the authorization server is off the list answers 204 and the other routes 404.</summary>
[ApiController]
[Authorize]
[DenyPersonalToken]
[RequireTenantClaim]
[Route("api/me/linked-devices")]
[RequireAlexaAccess]
public sealed class LinkedDevicesController : ControllerBase
{
    private OAuthServerService? Server
        => HttpContext.RequestServices.GetService<OAuthServerService>() is { Enabled: true } server ? server : null;

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? string.Empty;

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    /// <summary>The devices linked to the caller's account.</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
        => Server is { } server && UserId.Length > 0
            ? Ok((await server.ListDevicesAsync(TenantId, UserId, cancellationToken)).Select(LinkedDeviceView.From).ToArray())
            : NoContent();

    /// <summary>Unlinks one of the caller's devices, effective immediately.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Unlink(Guid id, CancellationToken cancellationToken)
        => Server is { } server && UserId.Length > 0
            && await server.RevokeDeviceAsync(TenantId, UserId, UserId, id, cancellationToken)
            ? NoContent()
            : NotFound();
}
