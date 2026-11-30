using System.Security.Claims;
using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Extensions.Web.Tests;

/// <summary>
/// The claims a bearer token carries for a user that holds built-in access profiles: the profile claims, the role claims (the names of the
/// built-in profiles) and one permission claim per permission of the union. Mirrors what the bearer handler emits from the effective access.
/// </summary>
internal static class TestAccess
{
    public static IReadOnlyList<Claim> Claims(params string[] profileIds) => Claims(profileIds, hostLevelPermissions: []);

    public static IReadOnlyList<Claim> Claims(IEnumerable<string> profileIds, IEnumerable<string> hostLevelPermissions)
    {
        var claims = new List<Claim>();
        var permissions = new HashSet<string>(hostLevelPermissions, StringComparer.OrdinalIgnoreCase);
        foreach (var id in profileIds)
        {
            claims.Add(new Claim(LariClaimTypes.Profile, id));
            var profile = BuiltInAccessProfiles.Find(id) ?? throw new ArgumentException($"'{id}' is not a built-in profile.", nameof(profileIds));
            claims.Add(new Claim(ClaimTypes.Role, profile.Name));
            foreach (var permission in profile.Permissions)
            {
                permissions.Add(permission);
            }
        }

        claims.AddRange(permissions.Order(StringComparer.Ordinal).Select(permission => new Claim(LariClaimTypes.Permission, permission)));
        return claims;
    }

    /// <summary>The claims of a user holding the built-in Administrator profile.</summary>
    public static IReadOnlyList<Claim> Administrator() => Claims(BuiltInAccessProfiles.AdministratorId);

    /// <summary>The claims of a user holding the built-in Viewer profile.</summary>
    public static IReadOnlyList<Claim> Viewer() => Claims(BuiltInAccessProfiles.ViewerId);
}
