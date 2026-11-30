using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Authorization;
using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Identity.Ports;

/// <summary>Decides whether the current caller may run an agent or call a tool.</summary>
public interface ILariAuthorizationService
{
    /// <summary>Whether the caller may perform <paramref name="action"/> on <paramref name="agent"/>.</summary>
    ValueTask<bool> IsAuthorizedAsync(
        string action,
        AgentDefinition agent,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Decides whether the caller may call <paramref name="tool"/> in the given invocation context.
    /// </summary>
    ValueTask<ToolAuthorizationDecision> AuthorizeToolAsync(
        ToolDescriptor tool,
        ToolInvocationContext context,
        CancellationToken cancellationToken = default);
}
