using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Authorization;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Voice.Domain;

namespace Lari.AI.Runtime.Identity.Authorization;

/// <summary>
/// Authorizes a tool call from the effective access of the user (<see cref="IEffectiveAccessResolver"/>), read at call time so a change to a
/// profile or an assignment applies to the next tool call of a run that is already executing. An Administrator passes every tool (including the
/// permissions that tools define themselves, such as <c>mail.send</c>), except a tool that requires a grant-restricted permission the
/// Administrator does not hold explicitly; anyone else needs one of the tool's required roles (the name of a
/// built-in profile they hold) and all of its required permissions.
/// <para>
/// When the call carries a <see cref="ToolInvocationContext.PermissionCeiling"/>, every required permission must also be inside it (the
/// Administrator shortcut included), and a tool that only requires roles is refused. With no ceiling stored, the decision is the one
/// above: the user's stored access alone, however the request that started the run was authenticated.
/// </para>
/// </summary>
public sealed class DefaultAuthorizationService : ILariAuthorizationService
{
    private readonly IEffectiveAccessResolver? _resolver;
    private readonly IPermissionCatalog? _catalog;

    /// <summary>
    /// Creates the service; the effective-access resolver is optional. With the permission catalogue, a permission declared grant-restricted
    /// is not covered by the Administrator shortcut: the user must hold it through a profile that lists it.
    /// </summary>
    public DefaultAuthorizationService(IEffectiveAccessResolver? resolver = null, IPermissionCatalog? catalog = null)
    {
        _resolver = resolver;
        _catalog = catalog;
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

        if (context.PermissionCeiling is { } ceiling
            && (tool.RequiredPermissions.Count == 0
                || !tool.RequiredPermissions.All(required => ceiling.Contains(required, StringComparer.OrdinalIgnoreCase))))
        {
            return ToolAuthorizationDecision.Denied("The access token this run was started with does not cover the tool.");
        }

        // Anyone near the device can sound like the person, so by voice no role opens a tool and no Administrator shortcut applies.
        var spoken = context.InputOrigin == InputOrigin.AlexaVoice;
        if (spoken && tool.RequiredRoles.Count > 0)
        {
            return ToolAuthorizationDecision.Denied("Tools reserved to a role cannot be used by voice.");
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

        var administratorPasses = access.IsAdministrator && !spoken;
        if (administratorPasses && _catalog is not null && !hasPermissions)
        {
            var snapshot = await _catalog.GetAsync(context.TenantId, cancellationToken);
            administratorPasses = !tool.RequiredPermissions.Any(snapshot.IsRestrictedGrant);
        }

        return administratorPasses || (hasRequiredRole && hasPermissions)
            ? ToolAuthorizationDecision.Allowed()
            : ToolAuthorizationDecision.Denied(
                $"Execution requires role ({string.Join(", ", tool.RequiredRoles)}) "
                + $"and permissions ({string.Join(", ", tool.RequiredPermissions)}).");
    }
}
