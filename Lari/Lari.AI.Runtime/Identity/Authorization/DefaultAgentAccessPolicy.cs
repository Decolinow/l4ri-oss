using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Runtime.Identity.Authorization;

/// <summary>
/// Decides whether a user may run an agent. An agent with no restriction is open to everyone who can reach it. Otherwise the user must
/// be an Administrator, or satisfy both restrictions that are set: <c>RequiredRoles</c> (any one of them is the name of a built-in profile the
/// user holds) and <c>RequiredProfiles</c> (any one of them is the id of a profile the user holds). The access is the effective access
/// of the user (<see cref="IEffectiveAccessResolver"/>), never the copy stored on the account.
/// </summary>
public sealed class DefaultAgentAccessPolicy(IEffectiveAccessResolver? resolver = null) : IAgentAccessPolicy
{
    /// <inheritdoc />
    public async ValueTask<bool> CanRunAsync(
        AgentDefinition agent,
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!agent.IsEnabled
            || (!string.IsNullOrWhiteSpace(agent.TenantId)
                && !agent.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (agent.RequiredRoles.Count == 0 && agent.RequiredProfiles.Count == 0)
        {
            return true;
        }

        if (resolver is null || string.IsNullOrWhiteSpace(userId))
        {
            return false;
        }

        var access = await resolver.ResolveAsync(tenantId, userId, cancellationToken);
        if (access is null)
        {
            return false;
        }

        if (access.IsAdministrator)
        {
            return true;
        }

        var roleAllowed = agent.RequiredRoles.Count == 0
            || agent.RequiredRoles.Any(required =>
                access.Roles.Contains(required, StringComparer.OrdinalIgnoreCase));
        var profileAllowed = agent.RequiredProfiles.Count == 0
            || agent.RequiredProfiles.Any(required =>
                access.ProfileIds.Contains(required, StringComparer.OrdinalIgnoreCase));

        return roleAllowed && profileAllowed;
    }
}
