using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Integrations.Infrastructure.InMemory;

/// <summary>
/// An integration catalog store that keeps API tools and MCP servers in memory, for a single process.
/// </summary>
public sealed class InMemoryIntegrationCatalogStore : IIntegrationCatalogStore
{
    private readonly ConcurrentDictionary<Guid, ApiToolRecord> _apiTools = [];
    private readonly ConcurrentDictionary<Guid, McpServerRecord> _mcpServers = [];

    /// <inheritdoc />
    public ValueTask<ApiToolRecord?> GetApiToolAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            _apiTools.TryGetValue(id, out var tool)
            && HasTenant(tool.TenantId, tenantId)
                ? tool
                : null);
    }

    /// <inheritdoc />
    public ValueTask<ApiToolRecord?> FindApiToolByExposedNameAsync(
        string exposedName,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            _apiTools.Values.FirstOrDefault(tool =>
                HasTenant(tool.TenantId, tenantId)
                && tool.ExposedName.Equals(
                    exposedName,
                    StringComparison.OrdinalIgnoreCase)));
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ApiToolRecord>> ListApiToolsAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<ApiToolRecord>>(
            _apiTools.Values
                .Where(tool => HasTenant(tool.TenantId, tenantId))
                .OrderBy(tool => tool.Name)
                .ToArray());
    }

    /// <inheritdoc />
    public ValueTask UpsertApiToolAsync(
        ApiToolRecord tool,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _apiTools[tool.Id] = tool;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteApiToolAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_apiTools.TryGetValue(id, out var tool)
            || !HasTenant(tool.TenantId, tenantId))
        {
            return ValueTask.FromResult(false);
        }

        return ValueTask.FromResult(_apiTools.TryRemove(id, out _));
    }

    /// <inheritdoc />
    public ValueTask<McpServerRecord?> GetMcpServerAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            _mcpServers.TryGetValue(id, out var server)
            && HasTenant(server.TenantId, tenantId)
                ? server
                : null);
    }

    /// <inheritdoc />
    public ValueTask<McpServerRecord?> FindMcpServerByToolNameAsync(
        string exposedToolName,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            _mcpServers.Values.FirstOrDefault(server =>
                HasTenant(server.TenantId, tenantId)
                && server.Tools.Any(tool => tool.ExposedName.Equals(
                    exposedToolName,
                    StringComparison.OrdinalIgnoreCase))));
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<McpServerRecord>> ListMcpServersAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<McpServerRecord>>(
            _mcpServers.Values
                .Where(server => HasTenant(server.TenantId, tenantId))
                .OrderBy(server => server.Name)
                .ToArray());
    }

    /// <inheritdoc />
    public ValueTask UpsertMcpServerAsync(
        McpServerRecord server,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _mcpServers[server.Id] = server;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteMcpServerAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_mcpServers.TryGetValue(id, out var server)
            || !HasTenant(server.TenantId, tenantId))
        {
            return ValueTask.FromResult(false);
        }

        return ValueTask.FromResult(_mcpServers.TryRemove(id, out _));
    }

    private static bool HasTenant(string left, string right)
        => left.Equals(right, StringComparison.OrdinalIgnoreCase);
}
