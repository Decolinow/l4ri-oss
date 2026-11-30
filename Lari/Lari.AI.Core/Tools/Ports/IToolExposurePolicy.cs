using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Tools.Ports;

/// <summary>
/// Centralizes permission checks used when deciding whether a tool or
/// delegated agent may be exposed to a model.
/// </summary>
public interface IToolExposurePolicy
{
    /// <summary>Whether the caller may execute the tool.</summary>
    ValueTask<bool> CanExecuteToolAsync(
        ToolDescriptor tool,
        ToolInvocationContext context,
        CancellationToken cancellationToken = default);

    /// <summary>Whether the caller may run the agent.</summary>
    ValueTask<bool> CanRunAgentAsync(
        AgentDefinition agent,
        ToolInvocationContext context,
        CancellationToken cancellationToken = default);
}
