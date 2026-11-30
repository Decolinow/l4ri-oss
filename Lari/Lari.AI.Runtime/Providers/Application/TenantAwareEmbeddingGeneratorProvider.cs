using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Providers.Application;

/// <summary>
/// Tenant-resolved <see cref="IEmbeddingGeneratorProvider"/> implementation.
/// Resolves embedding generators per-tenant using module configuration precedence
/// (host config > tenant config > declared default), mirroring the pattern used
/// by <see cref="TenantAwareChatClientProvider"/>. A built generator is reused for a short time-to-live
/// (<see cref="ModuleResolutionCacheOptions.Ttl"/>); after it the module configuration is read again, so a
/// module or parameter change takes effect without a restart.
/// </summary>
public sealed class TenantAwareEmbeddingGeneratorProvider : IEmbeddingGeneratorProvider, IAsyncDisposable, IDisposable
{
    private readonly IEmbeddingGenerator<string, Embedding<float>> _defaultGenerator;
    private readonly IModuleEnablementStore? _enablementStore;
    private readonly IModuleConfigStore? _configStore;
    private readonly ISecretEncryptionService? _encryptionService;
    private readonly IModuleRegistry? _moduleRegistry;
    private readonly IConfiguration? _configuration;
    private readonly IReadOnlyDictionary<string, IEmbeddingGeneratorFactory> _factoryMap;
    private readonly TenantModuleResolutionCache<(string TenantId, string ModuleName), IEmbeddingGenerator<string, Embedding<float>>> _tenantGenerators;

    /// <summary>Creates the provider with the default generator and the generator factories.</summary>
    public TenantAwareEmbeddingGeneratorProvider(
        IEmbeddingGenerator<string, Embedding<float>> defaultGenerator,
        IEnumerable<IEmbeddingGeneratorFactory> factories,
        IModuleEnablementStore? enablementStore = null,
        IModuleConfigStore? configStore = null,
        ISecretEncryptionService? encryptionService = null,
        IModuleRegistry? moduleRegistry = null,
        IConfiguration? configuration = null,
        TimeSpan? cacheTtl = null,
        TimeProvider? clock = null,
        TimeSpan? retireGrace = null,
        ILogger? logger = null)
    {
        _tenantGenerators = new(cacheTtl, clock, retireGrace, logger);
        _defaultGenerator = defaultGenerator;
        _enablementStore = enablementStore;
        _configStore = configStore;
        _encryptionService = encryptionService;
        _moduleRegistry = moduleRegistry;
        _configuration = configuration;
        _factoryMap = factories.ToDictionary(f => f.ModuleName, StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public IEmbeddingGenerator<string, Embedding<float>> GetGenerator()
        => _defaultGenerator;

    /// <inheritdoc />
    public async ValueTask<IEmbeddingGenerator<string, Embedding<float>>> GetGeneratorAsync(
        string? moduleName,
        string? tenantId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(moduleName) || string.IsNullOrWhiteSpace(tenantId))
        {
            return _defaultGenerator;
        }

        var normalizedModuleName = moduleName.ToLowerInvariant();

        if (_enablementStore is not null)
        {
            var enablement = await _enablementStore.GetAsync(tenantId, normalizedModuleName, cancellationToken);
            if (!enablement.IsEnabled)
            {
                throw new ModuleNotEnabledException(normalizedModuleName);
            }
        }

        if (_tenantGenerators.TryGetFresh((tenantId, normalizedModuleName), out var cached))
        {
            return cached;
        }

        if (!_factoryMap.TryGetValue(normalizedModuleName, out var factory))
        {
            return _defaultGenerator;
        }

        var descriptor = _moduleRegistry?.ListRegistered()
            .FirstOrDefault(d => d.Name.Equals(normalizedModuleName, StringComparison.OrdinalIgnoreCase));
        var config = await ModuleParameterResolver.ResolveAsync(
            descriptor, tenantId, normalizedModuleName, _configStore, _configuration, _encryptionService, cancellationToken);
        if (config.Count == 0)
        {
            _tenantGenerators.Remove((tenantId, normalizedModuleName));
            return _defaultGenerator;
        }


        return _tenantGenerators.Store(
            (tenantId, normalizedModuleName),
            config,
            () => ModuleConfigurationGuard.Create(descriptor, normalizedModuleName, config, () => factory.CreateGenerator(normalizedModuleName, config)));
    }

    /// <summary>
    /// Disposes every object this resolver built for a tenant (a store handle that owns a driver, a client), so a host
    /// shutdown closes their connections. Objects replaced earlier are disposed after the retire grace period
    /// (<see cref="ModuleResolutionCacheOptions.RetireGrace"/>) so a request that still holds one can finish.
    /// </summary>
    public ValueTask DisposeAsync() => _tenantGenerators.DisposeAsync();

    /// <summary>Synchronous form of <see cref="DisposeAsync"/>, for a host that disposes its container synchronously.</summary>
    public void Dispose() => _tenantGenerators.Dispose();
}
