using System.Text.Json.Nodes;

namespace Lari.AI.Core.Integrations.Mcp;

/// <summary>
/// A tool an MCP server offers.
/// </summary>
/// <param name="Name">Tool name at the server.</param>
/// <param name="Description">What the tool does; <c>null</c> when the server gives none.</param>
/// <param name="InputSchema">JSON schema of the arguments; <c>null</c> when none.</param>
public sealed record McpTool(
    string Name,
    string? Description,
    JsonNode? InputSchema);

/// <summary>
/// A resource an MCP server offers.
/// </summary>
/// <param name="Uri">Resource URI.</param>
/// <param name="Name">Resource name.</param>
/// <param name="Description">What the resource is; <c>null</c> when the server gives none.</param>
/// <param name="MimeType">Media type; <c>null</c> when unknown.</param>
public sealed record McpResource(
    string Uri,
    string Name,
    string? Description,
    string? MimeType);

/// <summary>
/// The answer of an MCP <c>tools/call</c>. <paramref name="IsError"/> is the server's own <c>isError</c> flag: a tool that
/// failed still answers normally, with its message in <paramref name="Content"/>.
/// </summary>
public sealed record McpToolCallResult(JsonNode? Content, bool IsError, JsonNode? StructuredContent);

/// <summary>
/// A client of one MCP server over one transport (a stdio process, Streamable HTTP or HTTP with SSE). Disposing it closes
/// the connection; a client that also implements <see cref="IAsyncDisposable"/> closes it gracefully when awaited.
/// </summary>
public interface IMcpClient : IDisposable
{
    /// <summary>Performs the MCP initialize handshake. Call it once before the other operations.</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>Sends the MCP <c>ping</c> request; it returns when the server has answered.</summary>
    Task PingAsync(CancellationToken cancellationToken = default);

    /// <summary>Lists the tools of the server.</summary>
    Task<IReadOnlyList<McpTool>> ListToolsAsync(CancellationToken cancellationToken = default);
    /// <summary>Calls a tool with the given JSON arguments.</summary>
    Task<McpToolCallResult> CallToolAsync(string name, JsonNode? arguments, CancellationToken cancellationToken = default);

    /// <summary>
    /// Calls a tool and sends <paramref name="meta"/> as the <c>_meta</c> member of the request params (see
    /// <see cref="McpCallIdentity"/>). A client that does not support it ignores <paramref name="meta"/>.
    /// </summary>
    Task<McpToolCallResult> CallToolAsync(string name, JsonNode? arguments, System.Text.Json.Nodes.JsonObject? meta, CancellationToken cancellationToken)
        => CallToolAsync(name, arguments, cancellationToken);

    /// <summary>Lists the resources of the server.</summary>
    Task<IReadOnlyList<McpResource>> ListResourcesAsync(CancellationToken cancellationToken = default);
    /// <summary>Reads a resource and returns its text.</summary>
    Task<string> ReadResourceAsync(string uri, CancellationToken cancellationToken = default);
}
