using System.Collections.Concurrent;
using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;

namespace Lari.AI.Core.Home.InMemory;

/// <summary><see cref="IHomeLimitsStore"/> held in memory.</summary>
public sealed class InMemoryHomeLimitsStore : IHomeLimitsStore
{
    private readonly ConcurrentDictionary<string, HomeLimits> _limits = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ValueTask<HomeLimits?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_limits.GetValueOrDefault(tenantId));

    /// <inheritdoc />
    public ValueTask UpsertAsync(string tenantId, HomeLimits limits, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(limits);
        _limits[tenantId] = limits;
        return ValueTask.CompletedTask;
    }
}
