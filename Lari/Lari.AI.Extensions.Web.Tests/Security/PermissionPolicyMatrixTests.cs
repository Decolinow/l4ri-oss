using System.Reflection;
using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

/// <summary>
/// The enforcement matrix: every policy a controller names is a permission of the catalogue (or one of the two host policies), each
/// built-in profile passes exactly the policies of its permissions, the host policies need a host-level grant that no profile carries, and
/// a custom profile passes the policy of each permission it holds and no other.
/// </summary>
public sealed class PermissionPolicyMatrixTests
{
    private static readonly string[] HostPolicies =
    [
        LariAuthorizationPolicyNames.TenantCatalogManage,
        LariAuthorizationPolicyNames.HostPricingManage
    ];

    private static IEnumerable<Type> ControllerTypes
        => typeof(AdminController).Assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && typeof(ControllerBase).IsAssignableFrom(type));

    private static IAuthorizationService Authorization()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariCoreAuthorization();
        return services.BuildServiceProvider().GetRequiredService<IAuthorizationService>();
    }

    private static ClaimsPrincipal Principal(IEnumerable<Claim> claims) => new(new ClaimsIdentity(claims, "test"));

    [Fact]
    public void EveryPolicyNamedByAControllerIsAPermissionOfTheCatalogueOrAHostPolicy()
    {
        var known = LariPermissionCatalog.TenantLevelIds.Concat(HostPolicies).ToHashSet(StringComparer.Ordinal);
        var unknown = ControllerTypes
            .SelectMany(type => type.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                .Concat(type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                    .SelectMany(method => method.GetCustomAttributes<AuthorizeAttribute>(inherit: true)))
                .Select(attribute => attribute.Policy)
                .Where(policy => !string.IsNullOrWhiteSpace(policy))
                .Select(policy => $"{type.Name}: {policy}"))
            .Where(entry => !known.Contains(entry[(entry.IndexOf(':') + 2)..]))
            .Distinct()
            .ToArray();

        Assert.Empty(unknown);
    }

    [Fact]
    public async Task ABuiltInProfilePassesExactlyThePoliciesOfItsPermissions()
    {
        var authorization = Authorization();
        foreach (var profile in BuiltInAccessProfiles.All)
        {
            var user = Principal(TestAccess.Claims(profile.Id));
            foreach (var permission in LariPermissionCatalog.TenantLevelIds)
            {
                var result = await authorization.AuthorizeAsync(user, null, LariPolicies.For(permission));
                Assert.True(
                    result.Succeeded == profile.Permissions.Contains(permission),
                    $"{profile.Id} / {permission}: expected {profile.Permissions.Contains(permission)}");
            }

            foreach (var host in HostPolicies)
            {
                Assert.False((await authorization.AuthorizeAsync(user, null, host)).Succeeded, $"{profile.Id} / {host}");
            }
        }
    }

    [Fact]
    public async Task TheHostPoliciesNeedTheHostLevelGrantOfTheMembership()
    {
        var authorization = Authorization();
        var host = Principal(TestAccess.Claims([BuiltInAccessProfiles.ViewerId], [LariPermissions.TenantsManage]));
        var platformOnly = Principal(TestAccess.Claims([BuiltInAccessProfiles.AdministratorId], [LariPermissions.PlatformView]));

        foreach (var policy in HostPolicies)
        {
            Assert.True((await authorization.AuthorizeAsync(host, null, policy)).Succeeded, policy);
            Assert.False((await authorization.AuthorizeAsync(platformOnly, null, policy)).Succeeded, policy);
        }
    }

    [Fact]
    public async Task ACustomProfilePassesTheNamedPolicyOfEachPermissionItHoldsAndNoOther()
    {
        var authorization = Authorization();
        var held = new[] { LariPermissions.AuditRead, LariPermissions.UsageRead };
        var user = Principal(
        [
            new Claim(LariClaimTypes.Profile, "apf_aaaaaaaaaaaaaaaaaaaaaaaaaa"),
            .. held.Select(permission => new Claim(LariClaimTypes.Permission, permission))
        ]);

        foreach (var permission in LariPermissionCatalog.TenantLevelIds)
        {
            var result = await authorization.AuthorizeAsync(user, null, LariPolicies.For(permission));
            Assert.Equal(held.Contains(permission), result.Succeeded);
        }

        // A role claim alone grants nothing: the policies read permissions, not roles.
        var roleOnly = Principal([new Claim(ClaimTypes.Role, LariRoles.Administrator)]);
        foreach (var permission in LariPermissionCatalog.TenantLevelIds)
        {
            Assert.False((await authorization.AuthorizeAsync(roleOnly, null, LariPolicies.For(permission))).Succeeded, permission);
        }
    }

    [Fact]
    public async Task AnAnonymousCallerPassesNoPolicy()
    {
        var authorization = Authorization();
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());

        foreach (var permission in LariPermissionCatalog.TenantLevelIds)
        {
            Assert.False((await authorization.AuthorizeAsync(anonymous, null, LariPolicies.For(permission))).Succeeded, permission);
        }

        Assert.False(LariAuthorization.Has(anonymous, LariPermissions.RunsExecute));
        Assert.False(LariAuthorization.Has(null, LariPermissions.RunsExecute));
    }
}
