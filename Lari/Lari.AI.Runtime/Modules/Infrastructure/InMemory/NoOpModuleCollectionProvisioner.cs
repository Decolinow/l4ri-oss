using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;

namespace Lari.AI.Runtime.Modules.Infrastructure.InMemory;

/// <summary>A provisioner that creates nothing.</summary>
public sealed class NoOpModuleCollectionProvisioner : IModuleCollectionProvisioner
{
    /// <inheritdoc />
    public Task ProvisionAsync(ModuleCollectionRequirement requirement, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}
