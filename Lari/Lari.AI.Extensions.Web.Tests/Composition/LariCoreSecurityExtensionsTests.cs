using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Identity.Authentication;
using LariDefaultAuthorizationService = Lari.AI.Runtime.Identity.Authorization.DefaultAuthorizationService;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Composition;

public sealed class LariCoreSecurityExtensionsTests
{
    [Fact]
    public async Task AddLariCoreAuthentication_RegistersBearerAndConfiguredExternalSchemes()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:Google:ClientId"] = "google-id",
                ["Authentication:Google:ClientSecret"] = "google-secret",
                ["Authentication:GitHub:ClientId"] = "github-id",
                ["Authentication:GitHub:ClientSecret"] = "github-secret"
            })
            .Build();

        services.AddLariCoreAuthentication(configuration);
        using var provider = services.BuildServiceProvider();

        var schemes = await provider.GetRequiredService<IAuthenticationSchemeProvider>()
            .GetAllSchemesAsync();
        Assert.Contains(schemes, scheme => scheme.Name == LariBearerAuthenticationHandler.SchemeName);
        Assert.Contains(schemes, scheme => scheme.Name == LariExternalAuthentication.ExternalCookieScheme);
        Assert.Contains(schemes, scheme => scheme.Name == LariExternalAuthentication.GoogleScheme);
        Assert.Contains(schemes, scheme => scheme.Name == LariExternalAuthentication.GitHubScheme);
        Assert.Equal(
            LariBearerAuthenticationHandler.SchemeName,
            provider.GetRequiredService<IOptions<AuthenticationOptions>>().Value.DefaultScheme);
        Assert.Contains(services, descriptor =>
            descriptor.ServiceType == typeof(ILariAuthenticationService)
            && descriptor.ImplementationType == typeof(PasswordAuthenticationService));
        Assert.Contains(services, descriptor =>
            descriptor.ServiceType == typeof(ILariAuthorizationService)
            && descriptor.ImplementationType == typeof(LariDefaultAuthorizationService));
    }

    [Fact]
    public void AddLariCoreAuthentication_PreservesHostServiceOverrides()
    {
        var services = new ServiceCollection();
        var hostAuthentication = Mock.Of<ILariAuthenticationService>();
        var hostAuthorization = Mock.Of<ILariAuthorizationService>();
        services.AddSingleton(hostAuthentication);
        services.AddSingleton(hostAuthorization);

        services.AddLariCoreAuthentication(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();

        Assert.Same(hostAuthentication, provider.GetRequiredService<ILariAuthenticationService>());
        Assert.Same(hostAuthorization, provider.GetRequiredService<ILariAuthorizationService>());
    }

    [Fact]
    public async Task AddLariCoreAuthentication_DoesNotRegisterPartiallyConfiguredOAuthProvider()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:Google:ClientId"] = "google-id",
                ["Authentication:GitHub:ClientSecret"] = "github-secret"
            })
            .Build();

        services.AddLariCoreAuthentication(configuration);
        using var provider = services.BuildServiceProvider();

        var schemes = await provider.GetRequiredService<IAuthenticationSchemeProvider>()
            .GetAllSchemesAsync();
        Assert.DoesNotContain(schemes, scheme => scheme.Name == LariExternalAuthentication.GoogleScheme);
        Assert.DoesNotContain(schemes, scheme => scheme.Name == LariExternalAuthentication.GitHubScheme);
    }

    [Fact]
    public async Task AddLariCoreAuthorization_RequiresAuthenticationAndTenantCatalogPermission()
    {
        var services = new ServiceCollection();
        services.AddLariCoreAuthorization();
        using var provider = services.BuildServiceProvider();
        var policyProvider = provider.GetRequiredService<IAuthorizationPolicyProvider>();

        var fallback = await policyProvider.GetFallbackPolicyAsync();
        Assert.NotNull(fallback);
        Assert.Contains(fallback.Requirements, requirement =>
            requirement is DenyAnonymousAuthorizationRequirement);

        var tenantCatalog = await policyProvider.GetPolicyAsync(
            LariAuthorizationPolicyNames.TenantCatalogManage);
        Assert.NotNull(tenantCatalog);
        var permission = Assert.Single(tenantCatalog.Requirements);
        var claim = Assert.IsType<ClaimsAuthorizationRequirement>(permission);
        Assert.Equal(LariClaimTypes.Permission, claim.ClaimType);
        Assert.Contains(LariPermissions.TenantsManage, claim.AllowedValues!);
    }

    [Fact]
    public async Task AddLariCoreAuthorization_AllowsHostToAddPolicy()
    {
        const string hostPolicy = "HostFeatureManage";
        var services = new ServiceCollection();
        services.AddLariCoreAuthorization(options =>
            options.AddPolicy(hostPolicy, policy => policy.RequireRole("HostAdmin")));
        using var provider = services.BuildServiceProvider();

        var policy = await provider.GetRequiredService<IAuthorizationPolicyProvider>()
            .GetPolicyAsync(hostPolicy);

        Assert.NotNull(policy);
        Assert.Contains(policy.Requirements, requirement =>
            requirement is RolesAuthorizationRequirement roles
            && roles.AllowedRoles.Contains("HostAdmin"));
    }
}
