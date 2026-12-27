using Lari.AI.Core.Integrations.Domain;

namespace Lari.AI.Core.Integrations.Ports;

/// <summary>
/// Creates and changes the managed API tools and MCP servers of a tenant, validating each definition.
/// </summary>
public interface IIntegrationManagementService
{
    /// <summary>Creates an API tool.</summary>
    ValueTask<ApiToolRecord> CreateApiToolAsync(
        string tenantId,
        SaveApiToolCommand command,
        CancellationToken cancellationToken = default);

    /// <summary>Updates the API tool; <c>null</c> when the tenant has none with that id.</summary>
    ValueTask<ApiToolRecord?> UpdateApiToolAsync(
        Guid id,
        string tenantId,
        SaveApiToolCommand command,
        CancellationToken cancellationToken = default);

    /// <summary>Creates an MCP server.</summary>
    ValueTask<McpServerRecord> CreateMcpServerAsync(
        string tenantId,
        SaveMcpServerCommand command,
        CancellationToken cancellationToken = default);

    /// <summary>Updates the MCP server; <c>null</c> when the tenant has none with that id.</summary>
    ValueTask<McpServerRecord?> UpdateMcpServerAsync(
        Guid id,
        string tenantId,
        SaveMcpServerCommand command,
        CancellationToken cancellationToken = default);

    /// <summary>Connects to the server, lists its tools and stores them; returns the updated record.</summary>
    ValueTask<McpServerRecord> DiscoverMcpToolsAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Discovers the tools on behalf of <paramref name="userId"/>: a server where each user has their own connection is read with
    /// that user's account.
    /// </summary>
    ValueTask<McpServerRecord> DiscoverMcpToolsAsync(
        Guid id,
        string tenantId,
        string? userId,
        CancellationToken cancellationToken)
        => DiscoverMcpToolsAsync(id, tenantId, cancellationToken);

    /// <summary>
    /// Changes the access settings of one tool of the server; <c>null</c> when the server or the tool does not exist.
    /// </summary>
    ValueTask<McpServerRecord?> UpdateMcpToolAsync(
        Guid serverId,
        string exposedToolName,
        string tenantId,
        UpdateManagedMcpToolCommand command,
        CancellationToken cancellationToken = default);
}
