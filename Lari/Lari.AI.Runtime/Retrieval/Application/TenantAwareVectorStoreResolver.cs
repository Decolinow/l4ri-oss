using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Resolves the vector store for a tenant's currently active VectorStorage
/// module. <c>defaultStore</c> answers when the tenant chose no module, or
/// chose one that declares no settings and has none. A module the tenant chose
/// that has no registered <see cref="IVectorStoreFactory"/>, or lacks its
/// settings, is refused with <see cref="ModuleNotConfiguredException"/>: the
/// default store never receives the data of a tenant that chose another one.
/// </summary>
public sealed class TenantAwareVectorStoreResolver : IVectorStoreResolver, IAsyncDisposable, IDisposable
{
    private readonly IVectorStore _defaultStore;
    private readonly IActiveVectorStoreProvider _activeVectorStoreProvider;
    private readonly IModuleConfigStore? _configStore;
    private readonly ISecretEncryptionService? _encryptionService;
    private readonly IModuleRegistry? _moduleRegistry;
    private readonly IConfiguration? _configuration;
    private readonly ILogger? _logger;
    private readonly IReadOnlyDictionary<string, IVectorStoreFactory> _factoryMap;
    private readonly TenantModuleResolutionCache<(string TenantId, string Capability, string ModuleName), IVectorStore> _tenantStores;

    /// <summary>
    /// Creates the resolver with the default store, the provider of the active store and the store factories.
    /// </summary>
    public TenantAwareVectorStoreResolver(
        IVectorStore defaultStore,
        IActiveVectorStoreProvider activeVectorStoreProvider,
        IEnumerable<IVectorStoreFactory> factories,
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
        _activeVectorStoreProvider = activeVectorStoreProvider;
        _configStore = configStore;
        _encryptionService = encryptionService;
        _moduleRegistry = moduleRegistry;
        _configuration = configuration;
        _logger = logger;
        _factoryMap = factories.ToDictionary(f => f.ModuleName, StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public async ValueTask<IVectorStore> ResolveAsync(
        string tenantId,
        string capability,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return _defaultStore;
        }

        var moduleName = await _activeVectorStoreProvider.GetActiveVectorStoreAsync(tenantId, capability, cancellationToken);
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
            throw Refuse(tenantId, capability, moduleName, "no_factory", ["another VectorStorage module"]);
        }

        // P4:
        // resolves host config (env var/appsettings, always wins) > tenant
        // config (IModuleConfigStore) > declared default, mirroring
        // TenantAwareChatClientProvider (P1).
        var descriptor = _moduleRegistry?.ListRegistered()
            .FirstOrDefault(d => d.Name.Equals(moduleName, StringComparison.OrdinalIgnoreCase));
        var config = await ModuleParameterResolver.ResolveAsync(
            descriptor, tenantId, moduleName, _configStore, _configuration, _encryptionService, cancellationToken);
        if (config.Count == 0)
        {
            _tenantStores.Remove((tenantId, capability, moduleName));
            // A module that declares no settings (the in-memory one) has nothing to be missing.
            if (descriptor is { Parameters.Count: 0 })
            {
                return _defaultStore;
            }

            throw Refuse(
                tenantId, capability, moduleName, "no_config",
                descriptor?.Parameters.Select(parameter => parameter.Name) ?? ["its settings"]);
        }

        return _tenantStores.Store(
            (tenantId, capability, moduleName),
            config,
            () => factory.CreateStore(moduleName, config));
    }

    // The tenant chose a module that cannot be built. Using the host default store would put the data of the tenant in a store it did
    // not pick, so the call fails; the refusal is counted and logged without the configuration.
    private ModuleNotConfiguredException Refuse(
        string tenantId, string capability, string moduleName, string reason, IEnumerable<string> missing)
    {
        LariDiagnostics.VectorStoreRefusedCounter.Add(1, new KeyValuePair<string, object?>("reason", reason));
        _logger?.LogWarning(
            "Tenant {TenantId} selected the vector store module {ModuleName} for {Capability}, but it has {Reason}; the call is refused.",
            tenantId,
            moduleName,
            capability,
            reason == "no_factory" ? "no registered factory" : "no configuration");
        return new ModuleNotConfiguredException(moduleName, missing);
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
