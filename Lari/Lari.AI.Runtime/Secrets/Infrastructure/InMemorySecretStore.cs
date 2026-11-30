using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Secrets.Infrastructure;

/// <summary>A secret store that keeps secrets in memory, for a single process.</summary>
public sealed class InMemorySecretStore : ISecretStore
{
    private readonly ConcurrentDictionary<(string, string), SecretRecord> _secrets = new();

    /// <inheritdoc />
    public ValueTask<SecretRecord?> GetAsync(string tenantId, string key, CancellationToken cancellationToken = default)
    {
        _secrets.TryGetValue((tenantId, key), out var secret);
        return new ValueTask<SecretRecord?>(secret);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<SecretRecord>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var list = _secrets.Values
            .Where(s => s.TenantId == tenantId)
            .ToList();
        return new ValueTask<IReadOnlyList<SecretRecord>>(list);
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(SecretRecord secret, CancellationToken cancellationToken = default)
    {
        _secrets[(secret.TenantId, secret.Key)] = secret;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteAsync(string tenantId, string key, CancellationToken cancellationToken = default)
    {
        return new ValueTask<bool>(_secrets.TryRemove((tenantId, key), out _));
    }
}
