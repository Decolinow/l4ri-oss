namespace Lari.AI.Core.Integrations.Domain;

/// <summary>The transport names of an MCP server.</summary>
public static class McpTransports
{
    /// <summary>A local process that speaks MCP over its standard input and output.</summary>
    public const string Stdio = "stdio";

    /// <summary>MCP Streamable HTTP: JSON-RPC is posted to one endpoint and answered as JSON or as an event stream.</summary>
    public const string Http = "http";

    /// <summary>The earlier HTTP with SSE transport: a stream announces the address that JSON-RPC is posted to.</summary>
    public const string Sse = "sse";

    /// <summary>The transports a server can be saved with.</summary>
    public static IReadOnlyList<string> Implemented { get; } = [Stdio, Http, Sse];

    /// <summary>
    /// Whether the transport is blank (stdio) or one of <see cref="Implemented"/>, ignoring case.
    /// </summary>
    public static bool IsImplemented(string? transport)
        => string.IsNullOrWhiteSpace(transport)
            || Implemented.Contains(transport.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>The canonical (lower case) name; a blank value is stdio. An unknown name is returned trimmed and lower case.</summary>
    public static string Normalize(string? transport)
        => string.IsNullOrWhiteSpace(transport) ? Stdio : transport.Trim().ToLowerInvariant();

    /// <summary>True for <see cref="Http"/> and <see cref="Sse"/>, the transports that reach a server by URL.</summary>
    public static bool IsRemote(string? transport)
        => Normalize(transport) is Http or Sse;
}
