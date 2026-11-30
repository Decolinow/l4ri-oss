using Serilog.Core;
using Serilog.Events;

namespace Lari.AI.Observability.Logging.Context;

/// <summary>
/// Adds <c>tenant_id</c> to events when the provider has a tenant. With no tenant the property is
/// absent, never empty. A throwing or missing provider never breaks logging.
/// </summary>
public sealed class TenantIdEnricher : ILogEventEnricher
{
    /// <summary>Name of the log property.</summary>
    public const string PropertyName = "tenant_id";

    private readonly ILogContextProvider? _provider;

    /// <summary>Creates the enricher; without a provider nothing is added.</summary>
    public TenantIdEnricher(ILogContextProvider? provider) => _provider = provider;

    /// <summary>
    /// Adds the tenant id to the event when the provider returns one; a failing provider adds nothing.
    /// </summary>
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        if (_provider is null) return;

        string? tenant;
        try
        {
            tenant = _provider.GetTenantId();
        }
        catch (Exception)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(tenant)) return;
        logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty(PropertyName, tenant.Trim()));
    }
}
