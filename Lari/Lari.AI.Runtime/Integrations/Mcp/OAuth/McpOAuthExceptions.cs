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
/// The connection cannot give a token until an administrator authorizes the server (again). Thrown to the tool call or the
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
