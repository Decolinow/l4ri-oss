using System.Collections.Concurrent;
using Lari.AI.Core.Voice.Ports;

namespace Lari.AI.Runtime.Voice;

/// <summary>Process-local <see cref="IVoiceActivityStore"/> for a host without a database; lost on restart.</summary>
public sealed class InMemoryVoiceActivityStore : IVoiceActivityStore
{
    private readonly ConcurrentDictionary<(string Tenant, string User), VoiceConsent> _consents = new();
    private readonly Dictionary<(string Tenant, string User, DateOnly Day), long> _seconds = [];

    /// <inheritdoc />
    public Task<VoiceConsent?> GetConsentAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => Task.FromResult(_consents.GetValueOrDefault((tenantId, userId)));

    /// <inheritdoc />
    public Task SaveConsentAsync(string tenantId, string userId, VoiceConsent consent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consent);
        _consents[(tenantId, userId)] = consent;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<long> GetSecondsAsync(string tenantId, string userId, DateOnly day, CancellationToken cancellationToken = default)
    {
        lock (_seconds)
        {
            return Task.FromResult(_seconds.GetValueOrDefault((tenantId, userId, day)));
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, long>> ListSecondsAsync(string tenantId, DateOnly day, CancellationToken cancellationToken = default)
    {
        lock (_seconds)
        {
            return Task.FromResult<IReadOnlyDictionary<string, long>>(_seconds
                .Where(pair => pair.Key.Tenant == tenantId && pair.Key.Day == day && pair.Value > 0)
                .ToDictionary(pair => pair.Key.User, pair => pair.Value, StringComparer.Ordinal));
        }
    }

    /// <inheritdoc />
    public Task<bool> TryAddSecondsAsync(string tenantId, string userId, DateOnly day, long seconds, long limitSeconds, CancellationToken cancellationToken = default)
    {
        lock (_seconds)
        {
            var used = _seconds.GetValueOrDefault((tenantId, userId, day));
            if (used + seconds > limitSeconds)
            {
                return Task.FromResult(false);
            }

            _seconds[(tenantId, userId, day)] = used + seconds;
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task RemoveSecondsAsync(string tenantId, string userId, DateOnly day, long seconds, CancellationToken cancellationToken = default)
    {
        lock (_seconds)
        {
            var used = _seconds.GetValueOrDefault((tenantId, userId, day));
            _seconds[(tenantId, userId, day)] = Math.Max(0, used - seconds);
            return Task.CompletedTask;
        }
    }
}
