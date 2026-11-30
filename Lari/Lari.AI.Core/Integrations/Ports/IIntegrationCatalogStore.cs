using Lari.AI.Core.Integrations.Domain;

namespace Lari.AI.Core.Integrations.Ports;

/// <summary>Stores the managed API tools and MCP servers of the tenants.</summary>
public interface IIntegrationCatalogStore
{
    /// <summary>Returns the API tool, or <c>null</c> when the tenant has none with that id.</summary>
    ValueTask<ApiToolRecord?> GetApiToolAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);

    // Every tool lookup and listing is tenant-scoped: a tool is owned by one tenant, and an unscoped read would
    // return another tenant's tool.
    /// <summary>Returns the tenant's API tool with that exposed name, or <c>null</c>.</summary>
    ValueTask<ApiToolRecord?> FindApiToolByExposedNameAsync(
        string exposedName,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the API tools of the tenant.</summary>
    ValueTask<IReadOnlyList<ApiToolRecord>> ListApiToolsAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces an API tool.</summary>
    ValueTask UpsertApiToolAsync(
        ApiToolRecord tool,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the API tool; <c>false</c> when there was none.</summary>
    ValueTask<bool> DeleteApiToolAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the MCP server, or <c>null</c> when the tenant has none with that id.</summary>
    ValueTask<McpServerRecord?> GetMcpServerAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the tenant's MCP server that exposes a tool with that name, or <c>null</c>.</summary>
    ValueTask<McpServerRecord?> FindMcpServerByToolNameAsync(
        string exposedToolName,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the MCP servers of the tenant.</summary>
    ValueTask<IReadOnlyList<McpServerRecord>> ListMcpServersAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces an MCP server.</summary>
    ValueTask UpsertMcpServerAsync(
        McpServerRecord server,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the MCP server; <c>false</c> when there was none.</summary>
    ValueTask<bool> DeleteMcpServerAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);
}
