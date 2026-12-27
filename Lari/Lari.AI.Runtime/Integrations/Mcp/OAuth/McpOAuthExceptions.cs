using Lari.AI.Core.Integrations.Domain;

namespace Lari.AI.Runtime.Integrations.Mcp.OAuth;

/// <summary>
/// A step of the OAuth sign-in failed. The message is written for the administrator and never carries a token, a code, a state, a
/// client secret or the query of a URL.
/// </summary>
public class McpOAuthException : InvalidOperationException
{
    /// <summary>Creates the exception with a message.</summary>
    public McpOAuthException(string message)
        : base(message)
    {
    }
}

/// <summary>The server answers without asking for authorization (<c>initialize</c> succeeded with no credential).</summary>
public sealed class McpOAuthNotRequiredException : McpOAuthException
{
    /// <summary>Creates the exception for a server that answered without a credential.</summary>
    public McpOAuthNotRequiredException(string serverName)
        : base($"MCP server '{serverName}' does not require sign-in: it answered without a credential.")
    {
    }
}

/// <summary>
/// The connection cannot give a token until it is authorized (again): by an administrator, or by the user for a per-user server. Thrown to the tool call or the
/// discovery that needed the token; the message names the server only.
/// </summary>
public sealed class McpOAuthAuthorizationRequiredException : McpOAuthException
{
    /// <summary>
    /// Creates the exception; <paramref name="again"/> is <c>true</c> when the server was authorized before and must be reconnected.
    /// </summary>
    public McpOAuthAuthorizationRequiredException(string serverName, bool again)
        : base(again
            ? $"MCP server '{serverName}' needs to be authorized again. An administrator must reconnect it in Integrations."
            : $"MCP server '{serverName}' needs to be authorized. An administrator must connect it in Integrations.")
    {
    }

    private McpOAuthAuthorizationRequiredException(string message)
        : base(message)
    {
    }

    // For a per-user server the person to act is the user, not an administrator.
    internal static McpOAuthAuthorizationRequiredException For(McpServerRecord server, bool again)
        => !McpOAuthTokenService.IsPerUser(server)
            ? new McpOAuthAuthorizationRequiredException(server.Name, again)
            : new McpOAuthAuthorizationRequiredException(
                $"MCP server '{server.Name}' needs your own account to be connected{(again ? " again" : string.Empty)}. Connect it under Connected accounts in Preferences.");
}

/// <summary>The route or the call needs the OAuth sign-in, and the host operator has not enabled it.</summary>
public sealed class McpOAuthDisabledException : McpOAuthException
{
    /// <summary>Creates the exception for a host where OAuth sign-in is not enabled.</summary>
    public McpOAuthDisabledException()
        : base($"OAuth sign-in for MCP servers is not enabled on this host. The host operator must set {McpOAuthOptions.ConfigurationSection}:Enabled.")
    {
    }
}
