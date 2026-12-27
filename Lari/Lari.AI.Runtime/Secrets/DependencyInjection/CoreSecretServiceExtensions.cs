using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Lari.AI.Runtime.Secrets.Recryption;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the Core secret-encryption implementation for LARI hosts.
/// </summary>
public static class CoreSecretServiceExtensions
{
    /// <summary>
    /// Adds AES-GCM secret encryption unless the host supplied an override, and the service that re-encrypts the stored secrets after a key rotation.
    /// The service still requires an explicit <c>LARI_ENCRYPTION_KEY</c> in
    /// the host configuration when first resolved.
    /// </summary>
    public static IServiceCollection AddLariCoreSecretServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<ISecretEncryptionService, AesEncryptionService>();
        services.TryAddSingleton<SecretRecryptionService>();
        return services;
    }
}
