using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Default <see cref="IActiveVectorStoreProvider"/>: thin wrapper over
/// <see cref="CapabilityBackendBindingResolver"/> for
/// <see cref="ModuleCategory.VectorStorage"/>.
/// </summary>
public sealed class DefaultActiveVectorStoreProvider : IActiveVectorStoreProvider
{
    private readonly IModuleRegistry _moduleRegistry;
    private readonly IModuleEnablementStore _enablementStore;
    private readonly IModuleConfigStore? _configStore;
    private readonly ICapabilityBackendBindingStore? _bindingStore;

    /// <summary>
    /// Creates the provider; the vector store backend is chosen from the module registry, enablement and the optional configuration and bindings.
    /// </summary>
    public DefaultActiveVectorStoreProvider(
        IModuleRegistry moduleRegistry,
        IModuleEnablementStore enablementStore,
        IModuleConfigStore? configStore = null,
        ICapabilityBackendBindingStore? bindingStore = null)
    {
        _moduleRegistry = moduleRegistry;
        _enablementStore = enablementStore;
        _configStore = configStore;
        _bindingStore = bindingStore;
    }

    /// <inheritdoc />
    public ValueTask<string?> GetActiveVectorStoreAsync(
        string tenantId,
        string capability,
        CancellationToken cancellationToken = default)
        => CapabilityBackendBindingResolver.ResolveAsync(
            _moduleRegistry,
            _enablementStore,
            _bindingStore,
            _configStore,
            ModuleCategory.VectorStorage,
            configKeyBase: "active_vector_store",
            tenantId,
            capability,
            cancellationToken);
}
