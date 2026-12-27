using System.Collections.Concurrent;
using System.Collections.Frozen;
using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;

namespace Lari.AI.Core.Home.InMemory;

/// <summary><see cref="IHomeEntityGrantStore"/> held in memory.</summary>
public sealed class InMemoryHomeEntityGrantStore : IHomeEntityGrantStore
{
    private readonly ConcurrentDictionary<(string TenantId, HomeGrantSubject Subject), FrozenSet<string>> _grants = new();
    private readonly ConcurrentDictionary<(string TenantId, string EntityId), HomeEntitySettings> _settings = new();

    /// <inheritdoc />
    public ValueTask<IReadOnlySet<string>> GetGrantsAsync(string tenantId, HomeGrantSubject subject, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlySet<string>>(_grants.GetValueOrDefault((tenantId, subject)) ?? FrozenSet<string>.Empty);

    /// <inheritdoc />
    public ValueTask SetGrantsAsync(string tenantId, HomeGrantSubject subject, IReadOnlyCollection<string> entityIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(entityIds);
        _grants[(tenantId, subject)] = entityIds.ToFrozenSet(StringComparer.Ordinal);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<HomeEntitySettings>> ListSettingsAsync(string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<HomeEntitySettings>>(
            [.. _settings.Where(pair => pair.Key.TenantId == tenantId).Select(pair => pair.Value).OrderBy(value => value.EntityId, StringComparer.Ordinal)]);

    /// <inheritdoc />
    public ValueTask UpsertSettingsAsync(string tenantId, HomeEntitySettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings[(tenantId, settings.EntityId)] = settings;
        return ValueTask.CompletedTask;
    }
}
