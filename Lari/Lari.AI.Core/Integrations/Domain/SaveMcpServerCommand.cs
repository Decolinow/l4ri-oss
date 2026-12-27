namespace Lari.AI.Core.Integrations.Domain;

/// <summary>
/// The definition of an MCP server. A <c>stdio</c> server needs <paramref name="Command"/>; an <c>http</c> or <c>sse</c> server
/// needs <see cref="Url"/> and takes no command, arguments, working directory or environment.
/// </summary>
public sealed record SaveMcpServerCommand(
    string Name,
    string Command,
    string? Arguments,
    string? WorkingDirectory,
    bool IsEnabled)
{
    /// <summary>The transport: <c>stdio</c>, <c>http</c> or <c>sse</c>; blank means stdio.</summary>
    public string? Transport { get; init; }

    /// <summary>The address of a remote server. Required for <c>http</c> and <c>sse</c>, not allowed for stdio.</summary>
    public string? Url { get; init; }

    /// <summary>
    /// The credential header of a remote server (bearer or API key, from a tenant secret). <c>null</c> keeps the stored one on
    /// update; a <c>None</c> type clears it.
    /// </summary>
    public ApiToolAuthentication? Authentication { get; init; }

    /// <summary>
    /// The OAuth sign-in of a remote server. Exclusive with <see cref="Authentication"/> (a type other than <c>None</c>). <c>null</c>
    /// keeps the stored settings unless <see cref="Authentication"/> is given, which replaces the sign-in.
    /// </summary>
    public McpOAuthSettings? OAuth { get; init; }

    /// <summary>Whether calls carry the caller identity in <c>_meta</c>. <c>null</c> keeps the stored value on update (off on create).</summary>
    public bool? SendCallerIdentity { get; init; }

    /// <summary>Environment variables passed to a <c>stdio</c> server, name to value.</summary>
    public IReadOnlyDictionary<string, string>? EnvironmentVariables { get; init; }

    /// <summary>Environment variable name to secret key. <c>null</c> keeps the stored references; an empty map clears them.</summary>
    public IReadOnlyDictionary<string, string>? SecretEnvironmentVariables { get; init; }
}
