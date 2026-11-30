using Lari.AI.Core.Modules.Domain;

namespace Lari.AI.Core.Modules.Ports;

/// <summary>Creates the collections a module needs in its store.</summary>
public interface IModuleCollectionProvisioner
{
    /// <summary>Creates the collection described by the requirement if it does not exist.</summary>
    Task ProvisionAsync(ModuleCollectionRequirement requirement, CancellationToken cancellationToken = default);
}
