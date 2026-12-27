using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.OAuthServer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Extensions.Web.OAuthServer;

/// <summary>The account-linking client as administrators see it. The secret is never returned after it was created.</summary>
public sealed record OAuthClientView(string? ClientId, IReadOnlyList<string> RedirectUris, DateTimeOffset? UpdatedAt);

/// <summary>A new client secret, shown once.</summary>
public sealed record OAuthClientSecretView(string ClientId, string ClientSecret);

/// <summary>The redirect URLs to accept, exactly as the skill console shows them.</summary>
public sealed record OAuthRedirectUrisRequest(IReadOnlyList<string> RedirectUris);

/// <summary>Administration of the tenant's account-linking client. While the authorization server is off the reads answer 204 and the other routes 404.</summary>
[ApiController]
[Authorize(Policy = LariPermissions.ChannelsManage)]
[DenyPersonalToken]
[RequireTenantClaim]
[Route("api/admin/oauth/alexa")]
public sealed class OAuthClientAdminController : ControllerBase
{
    private OAuthServerService? Server
        => HttpContext.RequestServices.GetService<OAuthServerService>() is { Enabled: true } server ? server : null;

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? string.Empty;

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    /// <summary>The client id and accepted redirect URLs.</summary>
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
        => Server is { } server ? Ok(View(await server.GetClientByTenantAsync(TenantId, cancellationToken))) : NoContent();

    /// <summary>Creates a new client id and secret. Devices linked before are unlinked.</summary>
    [HttpPost("secret")]
    public async Task<IActionResult> CreateSecret(CancellationToken cancellationToken)
    {
        if (Server is not { } server)
        {
            return NotFound();
        }

        var (client, secret) = await server.CreateClientAsync(TenantId, UserId, cancellationToken);
        Response.Headers.CacheControl = "no-store";
        return Ok(new OAuthClientSecretView(client.ClientId, secret));
    }

    /// <summary>Replaces the accepted redirect URLs. A client must have been created first.</summary>
    [HttpPut("redirect-uris")]
    public async Task<IActionResult> SetRedirectUris([FromBody] OAuthRedirectUrisRequest request, CancellationToken cancellationToken)
    {
        if (Server is not { } server)
        {
            return NotFound();
        }

        if (request.RedirectUris is not { Count: <= OAuthServerService.MaxRedirectUris } uris)
        {
            return BadRequest(new { message = $"Send at most {OAuthServerService.MaxRedirectUris} redirect URLs." });
        }

        if (uris.Select(server.RedirectUriProblem).FirstOrDefault(problem => problem is not null) is { } invalid)
        {
            return BadRequest(new { message = invalid });
        }

        return await server.SetRedirectUrisAsync(TenantId, UserId, uris, cancellationToken) is { } client
            ? Ok(View(client))
            : Conflict(new { message = "Create the client credentials first." });
    }

    /// <summary>Every linked device of the tenant.</summary>
    [HttpGet("devices")]
    public async Task<IActionResult> Devices(CancellationToken cancellationToken)
        => Server is { } server
            ? Ok((await server.ListDevicesAsync(TenantId, userId: null, cancellationToken)).Select(LinkedDeviceView.From).ToArray())
            : NoContent();

    /// <summary>Unlinks any user's device, effective immediately.</summary>
    [HttpDelete("devices/{id:guid}")]
    public async Task<IActionResult> RevokeDevice(Guid id, CancellationToken cancellationToken)
        => Server is { } server && await server.RevokeDeviceAsync(TenantId, userId: null, UserId, id, cancellationToken)
            ? NoContent()
            : NotFound();

    private static OAuthClientView View(OAuthLinkClient? client)
        => new(client?.ClientId, client?.RedirectUris ?? [], client?.UpdatedAt);
}
