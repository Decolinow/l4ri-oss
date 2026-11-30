using Lari.AI.Core.Providers.Domain;

namespace Lari.AI.Core.Providers.Ports;

/// <summary>
/// Provider configurations, including their API keys, are <b>host-global</b>: the operator owns the provider
/// credentials and every tenant uses the same ones. The store therefore takes no tenant. A tenant-owned credential
/// would need its own port with a tenant on every method.
/// </summary>
public interface IProviderStore
{
    /// <summary>Lists the stored provider configurations.</summary>
    ValueTask<IReadOnlyList<ProviderConfiguration>> ListAsync(CancellationToken ct = default);
    /// <summary>Returns the configuration with that name, or <c>null</c>.</summary>
    ValueTask<ProviderConfiguration?> GetAsync(string name, CancellationToken ct = default);
    /// <summary>Creates or replaces a configuration.</summary>
    ValueTask UpsertAsync(ProviderConfiguration config, CancellationToken ct = default);
    /// <summary>Deletes the configuration with that name.</summary>
    ValueTask DeleteAsync(string name, CancellationToken ct = default);
}
