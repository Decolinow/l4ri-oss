using Lari.AI.Core.Modules.Domain;

namespace Lari.AI.Core.Modules.Ports;

/// <summary>
/// Process-wide catalog of the extension packages actually wired into the
/// current host (see <see cref="ModuleDescriptor"/>). Populated at startup
/// from every <c>ModuleDescriptor</c> registered into the DI container by an
/// extension package's own <c>Add*</c> method — not tenant-scoped.
/// </summary>
public interface IModuleRegistry
{
    /// <summary>Lists the modules registered in the host.</summary>
    IReadOnlyList<ModuleDescriptor> ListRegistered();
}
