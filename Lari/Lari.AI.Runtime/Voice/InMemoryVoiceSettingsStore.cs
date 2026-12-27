using System.Collections.Concurrent;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;

namespace Lari.AI.Runtime.Voice;

/// <summary>Process-local <see cref="IVoiceSettingsStore"/> for a host without a database; lost on restart.</summary>
public sealed class InMemoryVoiceSettingsStore : IVoiceSettingsStore
{
    private readonly ConcurrentDictionary<(string Tenant, string User), VoicePreferences> _preferences = new();
    private readonly ConcurrentDictionary<string, VoiceLimitsOptions> _limits = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, VoiceEngineOptions> _engines = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task<VoicePreferences?> GetPreferencesAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => Task.FromResult(_preferences.GetValueOrDefault((tenantId, userId)));

    /// <inheritdoc />
    public Task SavePreferencesAsync(string tenantId, string userId, VoicePreferences preferences, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        _preferences[(tenantId, userId)] = preferences;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<VoiceLimitsOptions?> GetLimitsAsync(string tenantId, CancellationToken cancellationToken = default)
        => Task.FromResult(_limits.GetValueOrDefault(tenantId));

    /// <inheritdoc />
    public Task SaveLimitsAsync(string tenantId, VoiceLimitsOptions limits, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(limits);
        _limits[tenantId] = limits;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<VoiceEngineOptions?> GetEnginesAsync(string tenantId, CancellationToken cancellationToken = default)
        => Task.FromResult(_engines.GetValueOrDefault(tenantId));

    /// <inheritdoc />
    public Task SaveEnginesAsync(string tenantId, VoiceEngineOptions engines, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(engines);
        _engines[tenantId] = engines;
        return Task.CompletedTask;
    }
}
