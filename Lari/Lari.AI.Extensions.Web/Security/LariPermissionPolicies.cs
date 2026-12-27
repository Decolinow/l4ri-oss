using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Security.Claims;
using System.Text.Json;

namespace Lari.AI.Extensions.Web;

/// <summary>Names of the per-permission authorization policies. A permission's policy is named after the permission itself.</summary>
public static class LariPolicies
{
    /// <summary>The policy that requires <paramref name="permission"/> (the permission id itself), for <c>[Authorize(Policy = ...)]</c>.</summary>
    public static string For(string permission) => permission;
}

/// <summary>Requires the <c>lari:permission</c> claim with the given permission id. Carried to the result handler so a <c>403</c> can name it.</summary>
public sealed class PermissionRequirement(string permission) : IAuthorizationRequirement
{
    /// <summary>The permission id the <c>lari:permission</c> claim must carry.</summary>
    public string Permission { get; } = permission;
}

/// <summary>
/// Marks a <c>GET</c> that <c>lari.agents.manage</c> also opens: what an agent points to, read only. It changes no other method.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AgentManagersMayReadAttribute : Attribute;

/// <summary>Satisfies a <see cref="PermissionRequirement"/> from the <c>lari:permission</c> claims the bearer handler emitted from the effective access.</summary>
public sealed class PermissionAuthorizationHandler : AuthorizationHandler<PermissionRequirement>
{
    /// <summary>Succeeds the requirement when the user has a <c>lari:permission</c> claim equal to the required id (case-insensitive); otherwise leaves it unsatisfied.</summary>
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        if (LariAuthorization.Has(context.User, requirement.Permission)
            || (context.Resource is HttpContext http
                && HttpMethods.IsGet(http.Request.Method)
                && http.GetEndpoint()?.Metadata.GetMetadata<AgentManagersMayReadAttribute>() is not null
                && LariAuthorization.Has(context.User, LariPermissions.AgentsManage)))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Inline permission checks for actions that serve more than one caller (for example "the run's owner or <c>lari.runs.manage_all</c>").</summary>
public static class LariAuthorization
{
    /// <summary>Whether <paramref name="user"/> is authenticated and carries a <c>lari:permission</c> claim equal to <paramref name="permission"/> (case-insensitive).</summary>
    /// <param name="user">The principal to check; <see langword="null"/> or anonymous yields <see langword="false"/>.</param>
    /// <param name="permission">The permission id to look for.</param>
    public static bool Has(ClaimsPrincipal? user, string permission)
        => user?.Identity?.IsAuthenticated == true
            && user.HasClaim(claim =>
                claim.Type == LariClaimTypes.Permission
                && string.Equals(claim.Value, permission, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Turns the refusal of a permission policy into the body the console reads: <c>{ "message", "code": "permission_required", "permission" }</c>.
/// Every other outcome is the framework's default. The permission id is not secret to a signed-in caller and lets the console say what is missing.
/// </summary>
public sealed class PermissionRequiredResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    /// <summary>
    /// Writes the <c>permission_required</c> <c>403</c> body when the failure came from a <see cref="PermissionRequirement"/> and the response has not started;
    /// every other case is delegated to the framework default handler.
    /// </summary>
    public async Task HandleAsync(
        RequestDelegate next,
        HttpContext context,
        AuthorizationPolicy policy,
        PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Forbidden
            && authorizeResult.AuthorizationFailure?.FailedRequirements.OfType<PermissionRequirement>().FirstOrDefault() is { } missing
            && !context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(
                JsonSerializer.Serialize(new
                {
                    message = Lari.AI.Extensions.Web.Localization.PortugueseErrorCatalog.PrefersPortuguese(context.Request)
                        ? $"Esta ação exige a permissão '{missing.Permission}'."
                        : $"This action requires the permission '{missing.Permission}'.",
                    code = "permission_required",
                    permission = missing.Permission
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                context.RequestAborted);
            return;
        }

        await _default.HandleAsync(next, context, policy, authorizeResult);
    }
}

/// <summary>Registration helpers for the permission policies and their handlers.</summary>
public static class LariPermissionPolicyExtensions
{
    /// <summary>Adds one policy per tenant-level permission of the catalogue (named after the permission), each requiring that permission.</summary>
    public static AuthorizationOptions AddLariPermissionPolicies(this AuthorizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        foreach (var permission in LariPermissionCatalog.TenantLevelIds)
        {
            options.AddPolicy(LariPolicies.For(permission), policy => policy
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(permission)));
        }

        return options;
    }

    /// <summary>Registers the requirement handler and the <c>permission_required</c> result handler (without replacing a host's own result handler).</summary>
    public static IServiceCollection AddLariPermissionPolicies(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IAuthorizationHandler, PermissionAuthorizationHandler>();
        // Replace the framework default (MVC registers it first) but never a host's own handler.
        var existing = services.LastOrDefault(descriptor => descriptor.ServiceType == typeof(IAuthorizationMiddlewareResultHandler));
        if (existing is null || existing.ImplementationType == typeof(AuthorizationMiddlewareResultHandler))
        {
            services.Replace(ServiceDescriptor.Singleton<IAuthorizationMiddlewareResultHandler, PermissionRequiredResultHandler>());
        }

        return services;
    }
}
