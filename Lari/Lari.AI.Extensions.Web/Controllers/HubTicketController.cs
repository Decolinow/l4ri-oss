using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>A ticket that opens one hub connection.</summary>
/// <param name="Ticket">The value to send as the <c>access_token</c> of the connection.</param>
/// <param name="ExpiresAt">When the ticket stops being accepted.</param>
public sealed record HubTicketView(string Ticket, DateTimeOffset ExpiresAt);

/// <summary>
/// Issues the single-use tickets that browsers put in the URL of a WebSocket connection to a hub, so that the session token never
/// travels in a URL. A ticket lives for 30 seconds, is accepted once and only under <c>/hubs/lari</c>.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[DenyPersonalToken]
[Route("api/auth/hub-ticket")]
public sealed class HubTicketController : ControllerBase
{
    private readonly IExternalSignInCodeStore _codes;

    /// <summary>Creates the controller.</summary>
    /// <param name="codes">Single-use code store; tickets are kept under their own <c>hub:</c> key prefix.</param>
    public HubTicketController(IExternalSignInCodeStore codes) => _codes = codes;

    /// <summary>
    /// <c>POST api/auth/hub-ticket</c>. Returns a new ticket for the signed-in caller, with <c>Cache-Control: no-store</c>. A personal
    /// access token gets 403: the connection would not keep the token's restricted permissions.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Issue(CancellationToken cancellationToken)
    {
        var ticket = HubTickets.Prefix + PasswordAuthenticationService.CreateOpaqueToken();
        var expiresAt = DateTimeOffset.UtcNow.Add(HubTickets.Lifetime);
        await _codes.SetAsync(
            new ExternalSignInCode(
                HubTickets.StoreKey(ticket),
                User.FindFirstValue(LariClaimTypes.TenantId)!,
                User.FindFirstValue(ClaimTypes.NameIdentifier)!,
                expiresAt),
            cancellationToken);

        Response.Headers.CacheControl = "no-store";
        return Ok(new HubTicketView(ticket, expiresAt));
    }
}

/// <summary>Format and storage key of hub tickets.</summary>
internal static class HubTickets
{
    /// <summary>Start of every ticket value; tells a ticket apart from a session token.</summary>
    internal const string Prefix = "lhub_";

    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    internal static string StoreKey(string ticket)
        => "hub:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ticket)));
}
