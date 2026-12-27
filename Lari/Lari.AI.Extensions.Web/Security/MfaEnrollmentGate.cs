using Lari.AI.Core.Identity.Domain;
using Lari.AI.Extensions.Web.Localization;
using Microsoft.AspNetCore.Http;

namespace Lari.AI.Api.Security;

/// <summary>
/// Refuses, with <c>403</c> <c>mfa_enrollment_required</c>, everything but the account routes to a session whose account still has
/// to enroll its required second factor.
/// </summary>
internal static class MfaEnrollmentGate
{
    private static readonly string[] Open =
    [
        "/api/auth/status", "/api/auth/me", "/api/auth/mfa", "/api/auth/logout", "/api/auth/logout-all", "/api/auth/tenants",
        "/api/auth/roles", "/api/auth/switch-tenant", "/api/auth/login", "/api/auth/external", "/api/lari/status", "/health"
    ];

    public static Task InvokeAsync(HttpContext context, Func<Task> next)
    {
        if (!context.User.HasClaim(claim => claim.Type == LariClaimTypes.MfaEnrollmentRequired)
            || Open.Any(path => context.Request.Path.StartsWithSegments(path)))
        {
            return next();
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return context.Response.WriteAsJsonAsync(new
        {
            message = PortugueseErrorCatalog.PrefersPortuguese(context.Request)
                ? "Configure a verificação em duas etapas para continuar."
                : "Set up two-step verification to continue.",
            code = "mfa_enrollment_required"
        });
    }
}
