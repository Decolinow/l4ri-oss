using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;

namespace Lari.AI.Runtime.Modules.Infrastructure.InMemory;

/// <summary>A module registry that keeps the descriptors in memory.</summary>
public sealed class InMemoryModuleRegistry : IModuleRegistry
{
    private readonly IReadOnlyList<ModuleDescriptor> _modules;

    /// <summary>Creates the registry with the descriptors.</summary>
    public InMemoryModuleRegistry(IEnumerable<ModuleDescriptor> descriptors)
    {
        _modules = descriptors
            .GroupBy(descriptor => descriptor.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last())
            .OrderBy(descriptor => descriptor.Category)
            .ThenBy(descriptor => descriptor.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <inheritdoc />
    public IReadOnlyList<ModuleDescriptor> ListRegistered() => _modules;
}
