using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Runtime.Integrations.Mcp.OAuth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The signed-in user's own connections to the MCP servers where each user signs in (<c>api/me/mcp-connections</c>). Any user of
/// the tenant may use it: tenant and user come from the token, never from the request, so a caller reaches only their own
/// connection, and the shared connection of a server is never reachable here. Connecting needs a session (not a personal access
/// token). While the OAuth sign-in is not enabled the list is empty and every other route answers <c>404</c>.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[DenyPersonalToken]
[Route("api/me/mcp-connections")]
public sealed class McpConnectionsController : ControllerBase
{
    private readonly McpOAuthFlowService? _oauth;

    /// <summary>Creates the controller. Without the flow service the list is empty and every other route answers <c>404</c>.</summary>
    public McpConnectionsController(McpOAuthFlowService? oauth = null) => _oauth = oauth;

    /// <summary><c>GET api/me/mcp-connections</c>. The per-user servers and the state of the caller's connection to each.</summary>
    [HttpGet]
    public Task<IActionResult> List(CancellationToken cancellationToken)
        => _oauth is not { Enabled: true }
            // The preferences screen always asks: an empty list keeps the browser console clean where the sign-in is off.
            ? Task.FromResult<IActionResult>(Ok(Array.Empty<object>()))
            : RunAsync(async (flow, userId) => Ok(await flow.ListPersonalAsync(TenantId, userId, cancellationToken)));

    /// <summary><c>POST api/me/mcp-connections/{serverId}/preview</c>. What a sign-in would use, without starting it.</summary>
    [HttpPost("{serverId:guid}/preview")]
    public Task<IActionResult> Preview(Guid serverId, CancellationToken cancellationToken)
        => RunAsync(async (flow, _) => Ok(await flow.PreviewPersonalAsync(TenantId, serverId, cancellationToken)));

    /// <summary><c>POST api/me/mcp-connections/{serverId}/authorize</c>. Starts the caller's sign-in with the saved scopes.</summary>
    [HttpPost("{serverId:guid}/authorize")]
    public Task<IActionResult> Authorize(Guid serverId, CancellationToken cancellationToken)
        => RunAsync(async (flow, userId) => Ok(await flow.AuthorizePersonalAsync(TenantId, userId, serverId, cancellationToken)));

    /// <summary><c>POST api/me/mcp-connections/callback</c>. Completes the sign-in the caller started.</summary>
    [HttpPost("callback")]
    public Task<IActionResult> Callback([FromBody] McpOAuthCallbackBody request, CancellationToken cancellationToken)
        => RunAsync(async (flow, userId) => Ok(await flow.CompletePersonalAsync(
            TenantId, userId, new McpOAuthCallbackRequest(request?.Code, request?.State, request?.Iss, request?.Error, request?.ErrorDescription), cancellationToken)));

    /// <summary><c>POST api/me/mcp-connections/{serverId}/disconnect</c>. Revokes (best effort) and deletes the caller's token.</summary>
    [HttpPost("{serverId:guid}/disconnect")]
    public Task<IActionResult> Disconnect(Guid serverId, CancellationToken cancellationToken)
        => RunAsync(async (flow, userId) => Ok(await flow.DisconnectPersonalAsync(TenantId, userId, serverId, cancellationToken)));

    private async Task<IActionResult> RunAsync(Func<McpOAuthFlowService, string, Task<IActionResult>> action)
    {
        if (_oauth is null || !_oauth.Enabled)
        {
            return NotFound();
        }

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Unauthorized();
        }

        try
        {
            return await action(_oauth, userId);
        }
        catch (Exception exception) when (exception is McpOAuthDisabledException or KeyNotFoundException)
        {
            return NotFound();
        }
        catch (McpOAuthException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? throw new InvalidOperationException("The tenant claim is missing.");
}
