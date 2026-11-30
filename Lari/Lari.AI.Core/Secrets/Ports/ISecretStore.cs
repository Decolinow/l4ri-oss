using Lari.AI.Core.Secrets.Domain;

namespace Lari.AI.Core.Secrets.Ports;

/// <summary>Stores the secrets of the tenants.</summary>
public interface ISecretStore
{
    /// <summary>Returns the secret, or <c>null</c> when the tenant has none with that key.</summary>
    ValueTask<SecretRecord?> GetAsync(string tenantId, string key, CancellationToken cancellationToken = default);
    /// <summary>Lists the secrets of the tenant.</summary>
    ValueTask<IReadOnlyList<SecretRecord>> ListAsync(string tenantId, CancellationToken cancellationToken = default);
    /// <summary>Creates or replaces a secret.</summary>
    ValueTask UpsertAsync(SecretRecord secret, CancellationToken cancellationToken = default);
    /// <summary>Deletes the secret; <c>false</c> when there was none.</summary>
    ValueTask<bool> DeleteAsync(string tenantId, string key, CancellationToken cancellationToken = default);
}
