using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Runtime.Tools.Application;

/// <summary>
/// The default <see cref="IToolExposurePolicy"/>: decides which tools an agent may see from the authorization service and the agent access policy.
/// </summary>
public sealed class DefaultToolExposurePolicy(
    ILariAuthorizationService authorization,
    IAgentAccessPolicy agentAccessPolicy) : IToolExposurePolicy
{
    /// <inheritdoc />
    public async ValueTask<bool> CanExecuteToolAsync(
        ToolDescriptor tool,
        ToolInvocationContext context,
        CancellationToken cancellationToken = default)
    {
        var decision = await authorization.AuthorizeToolAsync(
            tool,
            context,
            cancellationToken);
        return decision.IsAllowed;
    }

    /// <inheritdoc />
    public ValueTask<bool> CanRunAgentAsync(
        AgentDefinition agent,
        ToolInvocationContext context,
        CancellationToken cancellationToken = default)
        => agentAccessPolicy.CanRunAsync(
            agent,
            context.TenantId,
            context.UserId,
            cancellationToken);
}
