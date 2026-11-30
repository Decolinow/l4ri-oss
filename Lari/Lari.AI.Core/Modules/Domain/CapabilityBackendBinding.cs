namespace Lari.AI.Core.Modules.Domain;

/// <summary>
/// A single per-tenant, per-capability binding from a backend category to a
/// registered module name — the row persisted by
/// <see cref="Ports.ICapabilityBackendBindingStore"/>.
/// The store stamps <see cref="UpdatedAt"/> on write.
/// </summary>
public sealed record CapabilityBackendBinding(
    string TenantId,
    ModuleCategory Category,
    string Capability,
    string ModuleName,
    DateTimeOffset UpdatedAt)
{
    /// <summary>Creates a binding stamped with the current time.</summary>
    public static CapabilityBackendBinding CreateDefault(
        string tenantId,
        ModuleCategory category,
        string capability,
        string moduleName)
        => new(tenantId, category, capability, moduleName, DateTimeOffset.UtcNow);
}
