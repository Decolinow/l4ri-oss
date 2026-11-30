using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using System.Security.Claims;

namespace Lari.AI.Api.Security;

internal static class AgentAccessPolicy
{
    public static bool CanRun(ClaimsPrincipal user, AgentDefinition agent)
    {
        if (user.IsInRole(LariRoles.Administrator))
        {
            return true;
        }

        var rolesAllowed = agent.RequiredRoles.Count == 0
            || agent.RequiredRoles.Any(user.IsInRole);
        var profilesAllowed = agent.RequiredProfiles.Count == 0
            || agent.RequiredProfiles.Any(profile => user.Claims.Any(claim =>
                claim.Type.Equals("lari:profile", StringComparison.OrdinalIgnoreCase)
                && claim.Value.Equals(profile, StringComparison.OrdinalIgnoreCase)));
        return rolesAllowed && profilesAllowed;
    }
}
