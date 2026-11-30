namespace Lari.AI.Runtime.Integrations.Mcp;

/// <summary>
/// A remote MCP request failed: the server could not be reached, answered with an error status, broke the protocol, sent more
/// than a bound allows, or did not answer in time. The message names the server, never a credential or the address.
/// </summary>
public sealed class McpRemoteException : InvalidOperationException
{
    /// <summary>
    /// Creates the exception; <paramref name="isTimeout"/> marks a failure caused by the server not answering in time.
    /// </summary>
    public McpRemoteException(string message, bool isTimeout = false)
        : base(message)
    {
        IsTimeout = isTimeout;
    }

    /// <summary>True when the request ran out of time. For a tool call the remote outcome is then unknown.</summary>
    public bool IsTimeout { get; }
}

/// <summary>The header that carries the credential of a remote server, resolved at the moment of a request.</summary>
/// <param name="Name">The header name.</param>
/// <param name="Value">The header value (for a bearer secret, <c>Bearer ...</c>).</param>
/// <param name="Secret">The secret itself, kept only to remove it from failure text.</param>
public sealed record McpAuthHeader(string Name, string Value, string Secret);
