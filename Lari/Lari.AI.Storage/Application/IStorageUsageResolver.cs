using Lari.AI.Storage.Ports;

namespace Lari.AI.Storage.Application;

/// <summary>
/// Resolves the storage provider for a <b>usage</b> (e.g. <c>social-media</c>)
/// with host-driven selection gated on tenant enablement — see
/// <see cref="StorageUsageResolver"/>. Consumers stay provider-agnostic: the
/// host can re-bind a usage to a different provider without touching consumer
/// code.
/// </summary>
public interface IStorageUsageResolver
{
    /// <summary>
    /// Returns the <see cref="IObjectStorage"/> provider selected for
    /// <paramref name="usage"/> and <paramref name="tenantId"/>, or throws
    /// <c>StorageProviderNotConfiguredException</c> /
    /// <c>ModuleNotEnabledException</c> when no enabled provider resolves.
    /// </summary>
    Task<IObjectStorage> ResolveAsync(
        string usage,
        string tenantId,
        CancellationToken cancellationToken = default);
}
