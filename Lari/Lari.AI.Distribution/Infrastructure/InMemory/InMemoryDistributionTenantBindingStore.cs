using System.Collections.Concurrent;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Ports;

namespace Lari.AI.Distribution.Infrastructure.InMemory;

/// <summary>
/// In-memory <see cref="IDistributionTenantBindingStore"/> — the default
/// for tests/Standalone; a real deployment wires a persistent
/// implementation (e.g. Persistence.MongoDB) instead.
/// </summary>
public sealed class InMemoryDistributionTenantBindingStore : IDistributionTenantBindingStore
{
    private readonly ConcurrentDictionary<(string TenantId, string Capability), DistributionTenantBinding> _bindings =
        new();

    /// <inheritdoc/>
    /// <remarks>The tenant id and capability are matched exactly (case-sensitive).</remarks>
    public ValueTask<DistributionTenantBinding?> GetAsync(
        string tenantId, string capability, CancellationToken cancellationToken = default)
    {
        _bindings.TryGetValue((tenantId, capability), out var binding);
        return ValueTask.FromResult(binding);
    }

    /// <inheritdoc/>
    /// <remarks>The capability and target name are matched case-insensitively.</remarks>
    public ValueTask<IReadOnlyList<DistributionTenantBinding>> ListByTargetAsync(
        string targetName, string capability, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<DistributionTenantBinding> result = _bindings.Values
            .Where(b => b.Capability.Equals(capability, StringComparison.OrdinalIgnoreCase)
                        && b.TargetName.Equals(targetName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc/>
    /// <remarks>Replaces the binding stored for the (tenant id, capability) pair.</remarks>
    public ValueTask UpsertAsync(DistributionTenantBinding binding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);
        _bindings[(binding.TenantId, binding.Capability)] = binding;
        return ValueTask.CompletedTask;
    }
}
