namespace Lari.AI.Core.Integrations.Domain;

/// <summary>How the client of an OAuth-protected MCP server is registered with the authorization server.</summary>
public enum McpOAuthRegistrationMode
{
    /// <summary>Dynamic registration (RFC 7591) when the operator allows it and the server offers it; otherwise the connect step asks for a client id.</summary>
    Auto,

    /// <summary>The administrator entered the client id (and optionally the key of a client secret) of a client registered by hand.</summary>
    PreRegistered
}

/// <summary>Who signs in to an OAuth-protected MCP server, and so whose access a tool call has.</summary>
public enum McpOAuthConnectionMode
{
    /// <summary>One connection of the tenant, made by an administrator and used by every user of the tenant. The default.</summary>
    Tenant,

    /// <summary>Each user connects their own account, and a call of a user uses that user's token only.</summary>
    User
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
    McpOAuthRegistrationMode Registration)
{
    /// <summary>
    /// Who signs in. <c>null</c> in a stored record means <see cref="McpOAuthConnectionMode.Tenant"/>; in a save command it keeps
    /// the stored mode.
    /// </summary>
    public McpOAuthConnectionMode? ConnectionMode { get; init; }
}
