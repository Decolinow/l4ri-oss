using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Runtime.Modules.Application;

/// <summary>A tool registry decorator that takes the module enablement of the tenant into account.</summary>
public sealed class ModuleGatedToolRegistry : IToolRegistry
{
    private readonly IToolRegistry _inner;
    private readonly IModuleEnablementStore _enablementStore;

    /// <summary>Creates the registry over <paramref name="inner"/>.</summary>
    public ModuleGatedToolRegistry(
        IToolRegistry inner,
        IModuleEnablementStore enablementStore)
    {
        _inner = inner;
        _enablementStore = enablementStore;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(
        ToolQuery query,
        CancellationToken cancellationToken = default)
        => _inner.ListAsync(query, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(
        ToolQuery query,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        // The tenant reaches the inner registry, so tenant-owned tools are listed only for their own tenant.
        var all = await _inner.ListAsync(query, tenantId, cancellationToken);

        var moduleOwners = all
            .Select(descriptor => descriptor.OwnerModule)
            .Where(owner => owner is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (moduleOwners.Length == 0)
        {
            return all;
        }

        var enabledModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var owner in moduleOwners)
        {
            var record = await _enablementStore.GetAsync(tenantId, owner!, cancellationToken);
            if (record.IsEnabled)
            {
                enabledModules.Add(owner!);
            }
        }

        return all
            .Where(descriptor => descriptor.OwnerModule is null || enabledModules.Contains(descriptor.OwnerModule))
            .ToArray();
    }

    /// <inheritdoc />
    public ValueTask<ToolDescriptor?> GetDescriptorAsync(
        string name,
        CancellationToken cancellationToken = default)
        => _inner.GetDescriptorAsync(name, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<ToolDescriptor?> GetDescriptorAsync(
        string name,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var descriptor = await _inner.GetDescriptorAsync(name, tenantId, cancellationToken);

        if (descriptor?.OwnerModule != null)
        {
            var record = await _enablementStore.GetAsync(
                tenantId, descriptor.OwnerModule, cancellationToken);

            if (!record.IsEnabled)
            {
                return null;
            }
        }

        return descriptor;
    }
}
