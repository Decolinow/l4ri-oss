namespace Lari.AI.Core.Integrations.OAuth;

/// <summary>
/// The reserved tenant secret keys of OAuth-connected MCP servers. A user cannot save, list, name in a server definition or
/// resolve through a placeholder a key under these prefixes: the tokens are written and read by the host only.
/// </summary>
public static class McpOAuthSecretKeys
{
    /// <summary>Prefix of the token secret: <c>mcp-oauth/&lt;serverId&gt;/&lt;subject&gt;</c> holds one JSON document with both tokens.</summary>
    public const string TokenPrefix = "mcp-oauth/";

    /// <summary>Prefix of the client secret of a dynamically registered client: <c>mcp-oauth-client/&lt;serverId&gt;</c>.</summary>
    public const string ClientPrefix = "mcp-oauth-client/";

    /// <summary>Whether <paramref name="key"/> starts with one of the reserved prefixes (ignoring case).</summary>
    public static bool IsReserved(string? key)
    {
        var text = key?.Trim();
        return !string.IsNullOrEmpty(text)
            && (text.StartsWith(TokenPrefix, StringComparison.OrdinalIgnoreCase)
                || text.StartsWith(ClientPrefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The key of the token secret for a server and subject.</summary>
    public static string Token(Guid serverId, string subject) => $"{TokenPrefix}{serverId:N}/{subject}";

    /// <summary>The key of the client secret for a server.</summary>
    public static string Client(Guid serverId) => $"{ClientPrefix}{serverId:N}";

    /// <summary>
    /// The key of the registration access token (RFC 7592) of the dynamically registered client of a server; it is used only to
    /// delete that client.
    /// </summary>
    public static string Registration(Guid serverId) => $"{ClientPrefix}{serverId:N}/registration";
}
