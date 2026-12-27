using System.Collections.Concurrent;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;

namespace Lari.AI.Runtime.Plans.InMemory;

/// <summary>Process-local <see cref="IPlanSettingsStore"/> for development and tests.</summary>
public sealed class InMemoryPlanSettingsStore : IPlanSettingsStore
{
    private readonly ConcurrentDictionary<string, PlanSettings> _settings = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ValueTask<PlanSettings?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_settings.TryGetValue(tenantId, out var settings) ? settings : null);

    /// <inheritdoc />
    public ValueTask<PlanSettings?> TrySaveAsync(PlanSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();
        var next = settings with { Version = settings.Version + 1 };
        var saved = settings.Version == 0
            ? _settings.TryAdd(settings.TenantId, next)
            : _settings.TryGetValue(settings.TenantId, out var current) && current.Version == settings.Version
                && _settings.TryUpdate(settings.TenantId, next, current);
        return ValueTask.FromResult(saved ? next : null);
    }
}
