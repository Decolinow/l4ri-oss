using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Lari.AI.Observability.Logging.Context;

/// <summary>
/// Reads the tenant from the <c>lari:tenant_id</c> claim of the current request principal. Outside a
/// request, or before authentication, there is no tenant.
/// </summary>
public sealed class HttpContextLogContextProvider : ILogContextProvider
{
    /// <summary>Default claim type of the tenant id.</summary>
    public const string DefaultTenantClaimType = "lari:tenant_id";

    private readonly IHttpContextAccessor _accessor;
    private readonly string _tenantClaimType;

    /// <summary>
    /// Creates the provider that reads the tenant from the claim <paramref name="tenantClaimType"/> of the current user.
    /// </summary>
    public HttpContextLogContextProvider(IHttpContextAccessor accessor, string tenantClaimType = DefaultTenantClaimType)
    {
        _accessor = accessor ?? throw new ArgumentNullException(nameof(accessor));
        _tenantClaimType = tenantClaimType;
    }

    /// <inheritdoc />
    public string? GetTenantId() => _accessor.HttpContext?.User?.FindFirst(_tenantClaimType)?.Value;
}
