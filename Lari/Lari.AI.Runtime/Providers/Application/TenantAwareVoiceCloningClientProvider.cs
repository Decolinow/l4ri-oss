using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Providers.Application;

/// <summary>Tenant/module gate and configuration resolver for voice-cloning adapters.</summary>
public sealed class TenantAwareVoiceCloningClientProvider(
    IModuleEnablementStore enablementStore,
    IEnumerable<IVoiceCloningClientFactory> factories,
    IModuleConfigStore? configStore = null,
    ISecretEncryptionService? encryptionService = null,
    IModuleRegistry? moduleRegistry = null,
    IConfiguration? configuration = null) : IVoiceCloningClientProvider, IAsyncDisposable, IDisposable
{
    private readonly IReadOnlyDictionary<string, IVoiceCloningClientFactory> factoryMap =
        factories.ToDictionary(factory => factory.ModuleName, StringComparer.OrdinalIgnoreCase);
    private readonly TenantModuleClientCache<IVoiceCloningClient> cache = new();

    /// <inheritdoc />
    public IReadOnlyList<string> GetRegisteredClientNames()
        => factoryMap.Keys.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <inheritdoc />
    public async ValueTask<IVoiceCloningClient?> GetClientAsync(
        string? name,
        string? tenantId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(tenantId))
        {
            return null;
        }

        var moduleName = name.ToLowerInvariant();
        if (!factoryMap.TryGetValue(moduleName, out var factory))
        {
            return null;
        }

        var enablement = await enablementStore.GetAsync(tenantId, moduleName, cancellationToken).ConfigureAwait(false);
        if (!enablement.IsEnabled)
        {
            throw new ModuleNotEnabledException(moduleName);
        }

        var descriptor = moduleRegistry?.ListRegistered()
            .FirstOrDefault(item => item.Name.Equals(moduleName, StringComparison.OrdinalIgnoreCase));
        var config = await ModuleParameterResolver.ResolveAsync(
            descriptor,
            tenantId,
            moduleName,
            configStore,
            configuration,
            encryptionService,
            cancellationToken).ConfigureAwait(false);

        return cache.GetOrCreate(tenantId, moduleName, config, () => Lari.AI.Runtime.Modules.Application.ModuleConfigurationGuard.Create(descriptor, moduleName, config, () => factory.CreateClient(moduleName, config)));
    }

    /// <summary>Disposes every client this provider built (host shutdown), after the clients replaced earlier were disposed on their grace period.</summary>
    public ValueTask DisposeAsync() => cache.DisposeAsync();

    /// <summary>Synchronous form of <see cref="DisposeAsync"/>, for a host that disposes its container synchronously.</summary>
    public void Dispose() => cache.Dispose();
}
