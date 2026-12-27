using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Identity.Authentication;
using LariDefaultAuthorizationService = Lari.AI.Runtime.Identity.Authorization.DefaultAuthorizationService;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Composes the generic authentication and authorization used by LARI Web hosts.</summary>
public static class LariCoreSecurityExtensions
{
    /// <summary>
    /// Registers LARI's bearer authentication scheme, generic authentication services, and the
    /// optional Google/GitHub OAuth schemes when both credentials are configured.
    /// Existing host-provided authentication service implementations are preserved.
    /// </summary>
    public static AuthenticationBuilder AddLariCoreAuthentication(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddLariAccessProfiles();
        services.AddOptions<LariAuthenticationOptions>().Bind(configuration.GetSection(LariAuthenticationOptions.SectionName));
        services.TryAddSingleton<ILariAuthenticationService, PasswordAuthenticationService>();
        var challenge = configuration.GetSection(LariHumanChallengeOptions.SectionName).Get<LariHumanChallengeOptions>();
        if (challenge?.IsConfigured == true)
        {
            services.AddHttpClient(TurnstileHumanChallengeVerifier.HttpClientName);
            services.TryAddSingleton(challenge);
            services.TryAddSingleton<IHumanChallengeVerifier, TurnstileHumanChallengeVerifier>();
        }
        services.TryAddSingleton<ILariAuthorizationService, LariDefaultAuthorizationService>();

        var authentication = services
            .AddAuthentication(LariBearerAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, LariBearerAuthenticationHandler>(
                LariBearerAuthenticationHandler.SchemeName,
                _ => { });

        return authentication.AddLariExternalProviders(configuration);
    }

    /// <summary>
    /// Requires authentication by default and registers the generic tenant-catalog management
    /// policy and one policy per tenant-level permission (<see cref="LariPolicies.For"/>). Hosts may add or replace policies through <paramref name="configure"/>.
    /// </summary>
    public static IServiceCollection AddLariCoreAuthorization(
        this IServiceCollection services,
        Action<AuthorizationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Before AddAuthorization, which would register the framework's result handler first (TryAdd).
        services.AddLariPermissionPolicies();
        services.AddAuthorization(options =>
        {
            options.FallbackPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build();
            options.AddLariPermissionPolicies();
            options.AddPolicy(LariAuthorizationPolicyNames.TenantCatalogManage, policy =>
                policy.RequireClaim(
                    LariClaimTypes.Permission,
                    LariPermissions.TenantsManage));
            options.AddPolicy(LariAuthorizationPolicyNames.HostPricingManage, policy =>
                policy.RequireClaim(
                    LariClaimTypes.Permission,
                    LariPermissions.TenantsManage));
            configure?.Invoke(options);
        });

        return services;
    }
}
