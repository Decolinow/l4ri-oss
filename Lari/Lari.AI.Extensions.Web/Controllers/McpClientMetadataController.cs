using Lari.AI.Runtime.Integrations.Mcp;
using Lari.AI.Runtime.Integrations.Mcp.OAuth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Extensions.Web.Controllers;

/// <summary>
/// The client ID metadata document of the MCP OAuth sign-in. Authorization servers fetch it without a session, so it is anonymous
/// and holds nothing about any tenant.
/// </summary>
[ApiController]
[AllowAnonymous]
public sealed class McpClientMetadataController(McpRemoteOptions options) : ControllerBase
{
    /// <summary>The document; <c>404</c> when the sign-in or the document is off, or the host has no public <c>https</c> address.</summary>
    [HttpGet(McpOAuthOptions.ClientMetadataPath)]
    public IActionResult Get()
    {
        var oauth = options.OAuth;
        if (!oauth.Enabled || oauth.ClientMetadataUri is not { } document)
        {
            return NotFound();
        }

        return new JsonResult(new Dictionary<string, object>
        {
            ["client_id"] = document.AbsoluteUri,
            ["client_name"] = "Lari.AI",
            ["client_uri"] = oauth.PublicBaseUrl,
            ["redirect_uris"] = new[] { oauth.CallbackUri!.AbsoluteUri },
            ["grant_types"] = new[] { "authorization_code", "refresh_token" },
            ["response_types"] = new[] { "code" },
            ["token_endpoint_auth_method"] = "none"
        });
    }
}
