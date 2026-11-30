namespace Lari.AI.Observability.Logging.Context;

/// <summary>
/// Supplies request-scoped values for log enrichment. The tenant lives in the host (claims, a tenant
/// accessor or a store), so the logging package only defines how it is asked for. A provider must be
/// cheap and must not throw; a null or blank value means "no value" and the property is left out.
/// </summary>
public interface ILogContextProvider
{
    /// <summary>The tenant of the current operation, or null when there is none.</summary>
    string? GetTenantId();
}
