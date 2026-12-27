using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Billing.Generation;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Runtime.Providers.Application;

/// <summary>
/// Resolves typed image providers using the same module gate and configuration
/// precedence as chat and embedding providers.
/// </summary>
public sealed class TenantAwareImageGenerationClientProvider(
    IModuleEnablementStore enablementStore,
    IEnumerable<IImageGenerationClientFactory> factories,
    IModuleConfigStore? configStore = null,
    ISecretEncryptionService? encryptionService = null,
    IModuleRegistry? moduleRegistry = null,
    IConfiguration? configuration = null,
    IGenerationUsageCapture? usageCapture = null,
    ILogger? logger = null) : IImageGenerationClientProvider, IAsyncDisposable, IDisposable
{
    /// <summary>
    /// Reserved configuration key carrying the resolved tenant id to the factory. Factories read declared keys only,
    /// so providers that do not use it ignore it.
    /// </summary>
    public const string ReservedTenantIdKey = "TenantId";

    private readonly IReadOnlyDictionary<string, IImageGenerationClientFactory> _factoryMap =
        factories.ToDictionary(factory => factory.ModuleName, StringComparer.OrdinalIgnoreCase);
    private readonly TenantModuleClientCache<IImageGenerationClient> _cache = new();

    /// <summary>Returns the names of the registered clients.</summary>
    public IReadOnlyList<string> GetRegisteredClientNames()
        => _factoryMap.Keys.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Returns the client with that name for the tenant; <c>null</c> when there is none.</summary>
    public async ValueTask<IImageGenerationClient?> GetClientAsync(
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

        // Reserved key: the runtime-resolved tenant always wins, so a stored or pinned value can never
        // make a client adopt another tenant's scope (the ComfyUI prompt-id scope is built from it).
        var factoryConfig = new Dictionary<string, string>(config, StringComparer.OrdinalIgnoreCase)
        {
            [ReservedTenantIdKey] = tenantId
        };

        return _cache.GetOrCreate(tenantId, moduleName, factoryConfig, () => WrapForCost(Lari.AI.Runtime.Modules.Application.ModuleConfigurationGuard.Create(descriptor, moduleName, config, () => factory.CreateClient(moduleName, factoryConfig)), tenantId, moduleName, factoryConfig));
    }

    /// <summary>Wraps the client so its successful calls are costed and recorded; the raw client when recording is off.</summary>
    private IImageGenerationClient WrapForCost(IImageGenerationClient client, string tenantId, string moduleName, IReadOnlyDictionary<string, string> config)
        => usageCapture is null ? client : GenerationCostRecording.Wrap(client, usageCapture, tenantId, logger, moduleName, GenerationCostRecording.ConfiguredModel(config, "image"));

    /// <summary>Disposes every client this provider built (host shutdown), after the clients replaced earlier were disposed on their grace period.</summary>
    public ValueTask DisposeAsync() => _cache.DisposeAsync();

    /// <summary>Synchronous form of <see cref="DisposeAsync"/>, for a host that disposes its container synchronously.</summary>
    public void Dispose() => _cache.Dispose();
}
