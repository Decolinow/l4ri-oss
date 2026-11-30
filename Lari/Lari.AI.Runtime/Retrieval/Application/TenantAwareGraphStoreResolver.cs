using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Resolves the graph store handle for a tenant's currently active GraphStorage
/// module and capability. The straight mirror of
/// <see cref="TenantAwareVectorStoreResolver"/>: falls
/// back to <c>defaultStore</c> whenever no active module is set, no
/// configuration exists for it (host or tenant), or no
/// <see cref="IGraphStoreFactory"/> is registered for it. Handles are cached per
/// (tenant, capability, module) so two capabilities bound to different clusters
/// resolve independently.
/// </summary>
public sealed class TenantAwareGraphStoreResolver : IGraphStoreResolver, IAsyncDisposable, IDisposable
{
    private readonly IGraphStoreHandle _defaultStore;
    private readonly IActiveGraphStoreProvider _activeGraphStoreProvider;
    private readonly IModuleConfigStore? _configStore;
    private readonly ISecretEncryptionService? _encryptionService;
    private readonly IModuleRegistry? _moduleRegistry;
    private readonly IConfiguration? _configuration;
    private readonly IReadOnlyDictionary<string, IGraphStoreFactory> _factoryMap;
    private readonly TenantModuleResolutionCache<(string TenantId, string Capability, string ModuleName), IGraphStoreHandle> _tenantStores;

    /// <summary>
    /// Creates the resolver with the default store, the provider of the active store and the store factories.
    /// </summary>
    public TenantAwareGraphStoreResolver(
        IGraphStoreHandle defaultStore,
        IActiveGraphStoreProvider activeGraphStoreProvider,
        IEnumerable<IGraphStoreFactory> factories,
        IModuleConfigStore? configStore = null,
        ISecretEncryptionService? encryptionService = null,
        IModuleRegistry? moduleRegistry = null,
        IConfiguration? configuration = null,
        TimeSpan? cacheTtl = null,
        TimeProvider? clock = null,
        TimeSpan? retireGrace = null,
        ILogger? logger = null)
    {
        _tenantStores = new(cacheTtl, clock, retireGrace, logger);
        _defaultStore = defaultStore;
        _activeGraphStoreProvider = activeGraphStoreProvider;
        _configStore = configStore;
        _encryptionService = encryptionService;
        _moduleRegistry = moduleRegistry;
        _configuration = configuration;
        _factoryMap = factories.ToDictionary(f => f.ModuleName, StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public async ValueTask<IGraphStoreHandle> ResolveAsync(
        string tenantId,
        string capability,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return _defaultStore;
        }

        var moduleName = await _activeGraphStoreProvider.GetActiveGraphStoreAsync(tenantId, capability, cancellationToken);
        if (moduleName is null)
        {
            return _defaultStore;
        }

        if (_tenantStores.TryGetFresh((tenantId, capability, moduleName), out var cached))
        {
            return cached;
        }

        if (!_factoryMap.TryGetValue(moduleName, out var factory))
        {
            return _defaultStore;
        }

        // Module configuration precedence: host config
        // (env var/appsettings, always wins) > tenant config (IModuleConfigStore)
        // > declared default, mirroring TenantAwareVectorStoreResolver.
        var descriptor = _moduleRegistry?.ListRegistered()
            .FirstOrDefault(d => d.Name.Equals(moduleName, StringComparison.OrdinalIgnoreCase));
        var config = await ModuleParameterResolver.ResolveAsync(
            descriptor, tenantId, moduleName, _configStore, _configuration, _encryptionService, cancellationToken);
        if (config.Count == 0)
        {
            _tenantStores.Remove((tenantId, capability, moduleName));
            return _defaultStore;
        }

        return _tenantStores.Store(
            (tenantId, capability, moduleName),
            config,
            () => factory.CreateStore(moduleName, config));
    }

    /// <summary>
    /// Disposes every object this resolver built for a tenant (a store handle that owns a driver, a client), so a host
    /// shutdown closes their connections. Objects replaced earlier are disposed after the retire grace period
    /// (<see cref="ModuleResolutionCacheOptions.RetireGrace"/>) so a request that still holds one can finish.
    /// </summary>
    public ValueTask DisposeAsync() => _tenantStores.DisposeAsync();

    /// <summary>Synchronous form of <see cref="DisposeAsync"/>, for a host that disposes its container synchronously.</summary>
    public void Dispose() => _tenantStores.Dispose();
}
