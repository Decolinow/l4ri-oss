namespace Lari.AI.Core.Integrations.Domain;

/// <summary>How the client of an OAuth-protected MCP server is registered with the authorization server.</summary>
public enum McpOAuthRegistrationMode
{
    /// <summary>Dynamic registration (RFC 7591) when the operator allows it and the server offers it; otherwise the connect step asks for a client id.</summary>
    Auto,

    /// <summary>The administrator entered the client id (and optionally the key of a client secret) of a client registered by hand.</summary>
    PreRegistered
}

/// <summary>
/// The OAuth sign-in of a remote MCP server: the optional pre-registered client and the scopes to ask for. It is a separate
/// member of <see cref="McpServerRecord"/> (not a value of <see cref="ApiToolAuthenticationType"/>) and exclusive with
/// <see cref="McpServerRecord.Authentication"/>. The definition never holds a token, a code or a client secret value:
/// <see cref="ClientSecretKey"/> names a tenant secret.
/// </summary>
public sealed record McpOAuthSettings(
    string? ClientId,
    string? ClientSecretKey,
    string? Scopes,
    McpOAuthRegistrationMode Registration);
