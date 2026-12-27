using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Billing.Generation;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Providers.Application;

/// <summary>Tenant/module gate and configuration resolver for typed talking avatar adapters.</summary>
public sealed class TenantAwareTalkingAvatarGenerationClientProvider(
    IModuleEnablementStore enablementStore,
    IEnumerable<ITalkingAvatarGenerationClientFactory> factories,
    IModuleConfigStore? configStore = null,
    ISecretEncryptionService? encryptionService = null,
    IModuleRegistry? moduleRegistry = null,
    IConfiguration? configuration = null,
    IGenerationUsageCapture? usageCapture = null,
    ILogger? logger = null) : ITalkingAvatarGenerationClientProvider, IAsyncDisposable, IDisposable
{
    private readonly IReadOnlyDictionary<string, ITalkingAvatarGenerationClientFactory> _factoryMap =
        factories.ToDictionary(factory => factory.ModuleName, StringComparer.OrdinalIgnoreCase);
    private readonly TenantModuleClientCache<ITalkingAvatarGenerationClient> _cache = new();

    /// <summary>Returns the names of the registered clients.</summary>
    public IReadOnlyList<string> GetRegisteredClientNames()
        => _factoryMap.Keys.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Returns the client with that name for the tenant; <c>null</c> when there is none.</summary>
    public async ValueTask<ITalkingAvatarGenerationClient?> GetClientAsync(
        string? name,
        string? tenantId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(tenantId))
        {
            return null;
        }

        var moduleName = name.ToLowerInvariant();
        if (!_factoryMap.TryGetValue(moduleName, out var factory))
        {
            return null;
        }

        var enablement = await enablementStore.GetAsync(tenantId, moduleName, cancellationToken);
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
            cancellationToken);
        if (config.Count == 0)
        {
            return null;
        }

        return _cache.GetOrCreate(tenantId, moduleName, config, () => WrapForCost(Lari.AI.Runtime.Modules.Application.ModuleConfigurationGuard.Create(descriptor, moduleName, config, () => factory.CreateClient(moduleName, config)), tenantId, moduleName, config));
    }

    /// <summary>Wraps the client so its successful calls are costed and recorded; the raw client when recording is off.</summary>
    private ITalkingAvatarGenerationClient WrapForCost(ITalkingAvatarGenerationClient client, string tenantId, string moduleName, IReadOnlyDictionary<string, string> config)
        => usageCapture is null ? client : GenerationCostRecording.Wrap(client, usageCapture, tenantId, logger, moduleName, GenerationCostRecording.ConfiguredModel(config, "avatar"));

    /// <summary>Disposes every client this provider built (host shutdown), after the clients replaced earlier were disposed on their grace period.</summary>
    public ValueTask DisposeAsync() => _cache.DisposeAsync();

    /// <summary>Synchronous form of <see cref="DisposeAsync"/>, for a host that disposes its container synchronously.</summary>
    public void Dispose() => _cache.Dispose();
}
