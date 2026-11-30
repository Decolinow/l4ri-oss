using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Authorization;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Runtime.Identity.Authorization;

/// <summary>
/// Authorizes a tool call from the effective access of the user (<see cref="IEffectiveAccessResolver"/>), read at call time so a change to a
/// profile or an assignment applies to the next tool call of a run that is already executing. An Administrator passes every tool (including the
/// permissions that tools define themselves, such as <c>mail.send</c>); anyone else needs one of the tool's required roles (the name of a
/// built-in profile they hold) and all of its required permissions.
/// </summary>
public sealed class DefaultAuthorizationService : ILariAuthorizationService
{
    private readonly IEffectiveAccessResolver? _resolver;

    /// <summary>Creates the service; the effective-access resolver is optional.</summary>
    public DefaultAuthorizationService(IEffectiveAccessResolver? resolver = null)
    {
        _resolver = resolver;
    }

    /// <inheritdoc />
    public ValueTask<bool> IsAuthorizedAsync(
        string action,
        AgentDefinition agent,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            !string.IsNullOrWhiteSpace(action)
            && !string.IsNullOrWhiteSpace(agent.Name));
    }

    /// <inheritdoc />
    public async ValueTask<ToolAuthorizationDecision> AuthorizeToolAsync(
        ToolDescriptor tool,
        ToolInvocationContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (tool.RequiredRoles.Count == 0 && tool.RequiredPermissions.Count == 0)
        {
            return ToolAuthorizationDecision.Allowed();
        }

        if (_resolver is null || string.IsNullOrWhiteSpace(context.UserId))
        {
            return ToolAuthorizationDecision.Denied("The tool requires an authenticated profile.");
        }

        var access = await _resolver.ResolveAsync(context.TenantId, context.UserId, cancellationToken);
        if (access is null)
        {
            return ToolAuthorizationDecision.Denied("The access profile is inactive or does not exist.");
        }

        var hasRequiredRole = tool.RequiredRoles.Count == 0
            || tool.RequiredRoles.Any(required =>
                access.Roles.Contains(required, StringComparer.OrdinalIgnoreCase));
        var hasPermissions = tool.RequiredPermissions.All(required =>
            access.Permissions.Contains(required, StringComparer.OrdinalIgnoreCase));

        return access.IsAdministrator || (hasRequiredRole && hasPermissions)
            ? ToolAuthorizationDecision.Allowed()
            : ToolAuthorizationDecision.Denied(
                $"Execution requires role ({string.Join(", ", tool.RequiredRoles)}) "
                + $"and permissions ({string.Join(", ", tool.RequiredPermissions)}).");
    }
}
