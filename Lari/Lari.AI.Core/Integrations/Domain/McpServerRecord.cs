namespace Lari.AI.Core.Integrations.Domain;

/// <summary>
/// A managed MCP server of a tenant and the tools discovered from it.
/// </summary>
/// <param name="Id">Identifier of the server.</param>
/// <param name="TenantId">Owning tenant.</param>
/// <param name="Name">Name given by the administrator.</param>
/// <param name="Command">Command that starts a <c>stdio</c> server; empty for a remote server.</param>
/// <param name="Arguments">Arguments of the command.</param>
/// <param name="WorkingDirectory">Working directory of the process; <c>null</c> for the default.</param>
/// <param name="IsEnabled">Whether the server's tools are available to agents.</param>
/// <param name="Tools">The tools discovered from the server.</param>
/// <param name="Status">State of the last connection attempt.</param>
/// <param name="LastError">Error of the last failed attempt; <c>null</c> when there was none.</param>
/// <param name="LastDiscoveredAt">When the tools were last discovered; <c>null</c> when never.</param>
/// <param name="CreatedAt">When the server was created.</param>
/// <param name="UpdatedAt">When the server was last updated.</param>
public sealed record McpServerRecord(
    Guid Id,
    string TenantId,
    string Name,
    string Command,
    string Arguments,
    string? WorkingDirectory,
    bool IsEnabled,
    IReadOnlyList<ManagedMcpTool> Tools,
    string Status,
    string? LastError,
    DateTimeOffset? LastDiscoveredAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>
    /// The address of a remote server (<see cref="McpTransports.Http"/> or <see cref="McpTransports.Sse"/>); <c>null</c> for stdio.
    /// It carries no credentials, query or fragment, and its host must be listed in the operator policy.
    /// </summary>
    public string? Url { get; init; }

    /// <summary>
    /// The credential header of a remote server: <see cref="ApiToolAuthenticationType.Bearer"/> or
    /// <see cref="ApiToolAuthenticationType.ApiKey"/> with the key of a tenant secret. <c>null</c> sends no credential.
    /// </summary>
    public ApiToolAuthentication? Authentication { get; init; }

    /// <summary>
    /// The OAuth sign-in of a remote server (a browser authorization made by an administrator). Exclusive with
    /// <see cref="Authentication"/>; <c>null</c> when unused. The connection state and the tokens live elsewhere.
    /// </summary>
    public McpOAuthSettings? OAuth { get; init; }

    /// <summary>
    /// How the server is reached: <see cref="McpTransports.Stdio"/> (a local process), <see cref="McpTransports.Http"/> or
    /// <see cref="McpTransports.Sse"/>. A record saved without it is stdio.
    /// </summary>
    public string Transport
    {
        // A stored document written before the member existed reads back as null.
        get => _transport ?? McpTransports.Stdio;
        init => _transport = value;
    }

    private string? _transport;

    /// <summary>Plain (non-secret) environment values, passed to the process as stored.</summary>
    public IReadOnlyDictionary<string, string> EnvironmentVariables
    {
        get => _environmentVariables ?? NoVariables;
        init => _environmentVariables = value;
    }

    private IReadOnlyDictionary<string, string>? _environmentVariables;
    private static readonly IReadOnlyDictionary<string, string> NoVariables = new Dictionary<string, string>();

    /// <summary>
    /// Environment variable name to the key of a tenant secret. The value is resolved only when the process is started
    /// and is never part of the definition.
    /// </summary>
    public IReadOnlyDictionary<string, string> SecretEnvironmentVariables
    {
        get => _secretEnvironmentVariables ?? NoVariables;
        init => _secretEnvironmentVariables = value;
    }

    private IReadOnlyDictionary<string, string>? _secretEnvironmentVariables;

    /// <summary>
    /// When true, every <c>tools/call</c> carries the identity of the caller (tenant, user, run, session) in <c>_meta</c> so one
    /// shared server process can tell its callers apart. Off by default, because a server that does not expect it may reject
    /// unknown members.
    /// </summary>
    public bool SendCallerIdentity { get; init; }

    /// <summary>Set when moving a credential-like environment value into a secret was attempted and failed.</summary>
    public bool CredentialMigrationFailed { get; init; }
}
