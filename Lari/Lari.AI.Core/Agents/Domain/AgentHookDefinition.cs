using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Agents.Domain;

/// <summary>What a hook does when it fires.</summary>
public enum HookActionType
{
    /// <summary>Calls a registered tool.</summary>
    ExecuteTool,
    /// <summary>Runs a shell command.</summary>
    BashCommand,
    /// <summary>Runs a script.</summary>
    Script
}

/// <summary>
/// The action a hook performs.
/// </summary>
/// <param name="Type">Kind of action.</param>
/// <param name="Target">Tool name, command or script, depending on the type.</param>
/// <param name="Arguments">Named arguments for the action; <c>null</c> for none.</param>
public sealed record HookAction(
    HookActionType Type,
    string Target,
    IReadOnlyDictionary<string, object>? Arguments = null);

/// <summary>
/// A hook an agent registers: an action that runs when a run event of a given type occurs.
/// </summary>
/// <param name="Name">Name of the hook, used in hook run events.</param>
/// <param name="EventType">Run event that triggers the hook.</param>
/// <param name="Action">What to run.</param>
/// <param name="IsEnabled">Whether the hook is active. Defaults to <c>true</c>.</param>
/// <param name="Condition">Optional condition that must hold for the hook to run; <c>null</c> runs it on every matching event.</param>
public sealed record AgentHookDefinition(
    string Name,
    AgentRunEventType EventType,
    HookAction Action,
    bool IsEnabled = true,
    string? Condition = null);
