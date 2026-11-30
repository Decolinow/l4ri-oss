using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Modules.Infrastructure.InMemory;

/// <summary>A module enablement store that keeps records in memory, for a single process.</summary>
public sealed class InMemoryModuleEnablementStore : IModuleEnablementStore
{
    private readonly ConcurrentDictionary<string, ModuleEnablementRecord> _records =
        new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public ValueTask<ModuleEnablementRecord> GetAsync(
        string tenantId,
        string moduleName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedTenant = tenantId.Trim().ToLowerInvariant();
        return ValueTask.FromResult(
            _records.GetOrAdd(
                BuildKey(normalizedTenant, moduleName),
                _ => ModuleEnablementRecord.CreateDefault(tenantId, moduleName)));
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ModuleEnablementRecord>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedTenant = tenantId.Trim().ToLowerInvariant();
        var prefix = $"{normalizedTenant}|";
        IReadOnlyList<ModuleEnablementRecord> matches = _records
            .Where(entry => entry.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Value)
            .ToArray();
        return ValueTask.FromResult(matches);
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(
        ModuleEnablementRecord record,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedTenant = record.TenantId.Trim().ToLowerInvariant();
        _records[BuildKey(normalizedTenant, record.ModuleName)] = record;
        return ValueTask.CompletedTask;
    }

    private static string BuildKey(string normalizedTenantId, string moduleName)
        => $"{normalizedTenantId}|{moduleName.Trim().ToLowerInvariant()}";
}
