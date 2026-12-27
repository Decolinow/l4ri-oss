using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Home.Ports;

/// <summary>A simple home command recognized without a model.</summary>
/// <param name="Context">Who asks and how, as for a home tool call.</param>
/// <param name="AgentId">The agent that would handle the request; its tool list and the tool policies apply.</param>
/// <param name="Action">The action, for example <c>turn_on</c>.</param>
/// <param name="Name">The name of the entity as it was said.</param>
public sealed record HomeShortcutRequest(ToolInvocationContext Context, AgentId AgentId, string Action, string Name);

/// <summary>Runs a low risk home action directly, under the same policy, limits and audit as the home tools.</summary>
public interface IHomeShortcut
{
    /// <summary>
    /// <c>null</c> when nothing was tried and the agent has to handle the request; otherwise whether the action was done. An action
    /// that was tried is never handed to the agent.
    /// </summary>
    ValueTask<bool?> TryRunAsync(HomeShortcutRequest request, CancellationToken cancellationToken = default);
}
