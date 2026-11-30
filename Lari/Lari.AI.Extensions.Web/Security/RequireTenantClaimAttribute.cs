using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Security;

/// <summary>
/// Marks a controller whose routes are scoped to the caller's tenant: the request is answered <c>401</c> before any action runs when the
/// authenticated principal carries no tenant claim, so a token without one never falls back to a shared <c>default</c> tenant.
/// Put it next to <c>[Authorize]</c>. The only controllers without it are the sign-in/sign-up, tenant-switching and external-login
/// ones (<c>AuthController</c>, <c>ExternalAuthController</c>, <c>TenantAdminController</c>), which run before a tenant is chosen or manage
/// tenants themselves, and the controllers that already refuse a missing claim in their own code.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
public sealed class RequireTenantClaimAttribute() : TypeFilterAttribute(typeof(RequireTenantClaimActionFilter));
