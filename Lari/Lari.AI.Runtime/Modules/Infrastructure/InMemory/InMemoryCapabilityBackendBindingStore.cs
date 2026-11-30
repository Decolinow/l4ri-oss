using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Modules.Infrastructure.InMemory;

/// <summary>
/// In-memory <see cref="ICapabilityBackendBindingStore"/>.
/// Mirrors <see cref="InMemoryModuleConfigStore"/>. Intended as the
/// deterministic in-process default; MongoDB deployments use
/// <c>MongoCapabilityBackendBindingStore</c> (Lari.AI.Persistence.MongoDB).
/// </summary>
public sealed class InMemoryCapabilityBackendBindingStore : ICapabilityBackendBindingStore
{
    private readonly ConcurrentDictionary<string, CapabilityBackendBinding> _bindings =
        new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public ValueTask<string?> GetAsync(
        string tenantId,
        ModuleCategory category,
        string capability,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = BuildKey(tenantId, category, capability);
        _bindings.TryGetValue(key, out var binding);
        return ValueTask.FromResult(binding?.ModuleName);
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(
        string tenantId,
        ModuleCategory category,
        string capability,
        string moduleName,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = BuildKey(tenantId, category, capability);
        _bindings[key] = CapabilityBackendBinding.CreateDefault(
            tenantId, category, capability, moduleName);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<CapabilityBackendBinding>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var prefix = $"{tenantId.Trim().ToLowerInvariant()}|";
        IReadOnlyList<CapabilityBackendBinding> bindings = _bindings
            .Where(entry => entry.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Value)
            .OrderBy(binding => binding.Category)
            .ThenBy(binding => binding.Capability, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return ValueTask.FromResult(bindings);
    }

    private static string BuildKey(string tenantId, ModuleCategory category, string capability)
        => $"{tenantId.Trim().ToLowerInvariant()}|{category}|{capability.Trim().ToLowerInvariant()}";
}
