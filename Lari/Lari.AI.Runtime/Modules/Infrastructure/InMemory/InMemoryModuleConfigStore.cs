using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Modules.Infrastructure.InMemory;

/// <summary>A module configuration store that keeps values in memory, for a single process.</summary>
public sealed class InMemoryModuleConfigStore : IModuleConfigStore
{
    private readonly ConcurrentDictionary<string, ModuleConfigValue> _values =
        new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public ValueTask<ModuleConfigValue?> GetAsync(
        string tenantId,
        string moduleName,
        string parameterName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = BuildKey(tenantId, moduleName, parameterName);
        _values.TryGetValue(key, out var value);
        return ValueTask.FromResult(value);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ModuleConfigValue>> ListAsync(
        string tenantId,
        string moduleName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var prefix = BuildPrefix(tenantId, moduleName);
        IReadOnlyList<ModuleConfigValue> matches = _values
            .Where(entry => entry.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Value)
            .ToArray();
        return ValueTask.FromResult(matches);
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(
        ModuleConfigValue value,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = BuildKey(value.TenantId, value.ModuleName, value.ParameterName);
        _values[key] = value;
        return ValueTask.CompletedTask;
    }

    private static string BuildKey(string tenantId, string moduleName, string parameterName)
        => $"{tenantId.Trim().ToLowerInvariant()}|{moduleName.Trim().ToLowerInvariant()}|{parameterName.Trim().ToLowerInvariant()}";

    private static string BuildPrefix(string tenantId, string moduleName)
        => $"{tenantId.Trim().ToLowerInvariant()}|{moduleName.Trim().ToLowerInvariant()}|";
}
