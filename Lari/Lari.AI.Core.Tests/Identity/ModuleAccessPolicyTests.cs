using System.Security.Claims;
using Lari.AI.Core.Identity.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Identity;

public sealed class ModuleAccessPolicyTests
{
    private static ClaimsPrincipal User(bool administrator, params string[] permissions)
    {
        var claims = permissions.Select(permission => new Claim(LariClaimTypes.Permission, permission)).ToList();
        if (administrator)
        {
            claims.Add(new Claim(ClaimTypes.Role, LariRoles.Administrator));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test", ClaimTypes.Name, ClaimTypes.Role));
    }

    [Fact]
    public void AnAdministratorPassesHasPermissionButNotHasExplicitPermission()
    {
        var administrator = User(administrator: true);

        Assert.True(LariModuleAccessPolicy.HasPermission(administrator, "enterprise.fraud.privileged"));
        Assert.False(LariModuleAccessPolicy.HasExplicitPermission(administrator, "enterprise.fraud.privileged"));
    }

    [Fact]
    public void AnExplicitClaimPassesBothChecksAndIsCaseInsensitive()
    {
        var holder = User(administrator: false, "Enterprise.Fraud.Privileged");

        Assert.True(LariModuleAccessPolicy.HasPermission(holder, "enterprise.fraud.privileged"));
        Assert.True(LariModuleAccessPolicy.HasExplicitPermission(holder, "enterprise.fraud.privileged"));
        Assert.False(LariModuleAccessPolicy.HasExplicitPermission(holder, "enterprise.fraud.review"));
    }
}
