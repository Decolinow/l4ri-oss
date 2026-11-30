using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Runtime.Tools.Application;

/// <summary>Combines several tool registries into one.</summary>
public sealed class CompositeToolRegistry : IToolRegistry
{
    private readonly IEnumerable<IToolRegistry> _registries;

    /// <summary>Creates the registry from the registries to combine.</summary>
    public CompositeToolRegistry(IEnumerable<IToolRegistry> registries)
    {
        _registries = registries;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(ToolQuery query, CancellationToken cancellationToken = default)
    {
        var all = new List<ToolDescriptor>();
        foreach (var registry in _registries)
        {
            var results = await registry.ListAsync(query, cancellationToken);
            all.AddRange(results);
        }
        return all;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(
        ToolQuery query,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var all = new List<ToolDescriptor>();
        foreach (var registry in _registries)
        {
            var results = await registry.ListAsync(query, tenantId, cancellationToken);
            all.AddRange(results);
        }

        return all;
    }

    /// <inheritdoc />
    public async ValueTask<ToolDescriptor?> GetDescriptorAsync(string name, CancellationToken cancellationToken = default)
    {
        foreach (var registry in _registries)
        {
            var descriptor = await registry.GetDescriptorAsync(name, cancellationToken);
            if (descriptor != null) return descriptor;
        }
        return null;
    }

    /// <inheritdoc />
    public async ValueTask<ToolDescriptor?> GetDescriptorAsync(
        string name,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        foreach (var registry in _registries)
        {
            var descriptor = await registry.GetDescriptorAsync(
                name,
                tenantId,
                cancellationToken);
            if (descriptor != null) return descriptor;
        }
        return null;
    }
}
