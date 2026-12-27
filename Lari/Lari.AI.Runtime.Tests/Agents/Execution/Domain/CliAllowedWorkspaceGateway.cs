using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Execution.Cli;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>A host gateway with no tools of its own whose user may use the workspace operations.</summary>
internal sealed class CliAllowedWorkspaceGateway : IAgentToolGateway, ICliWorkspaceAccess
{
    public ValueTask<bool> CanUseAsync(ToolDescriptor tool, CancellationToken cancellationToken) => ValueTask.FromResult(true);

    public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyList<ToolDescriptor>>([]);

    public ValueTask<AgentToolCallOutcome> CallAsync(string toolName, string argumentsJson, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Only workspace calls are expected here.");
}
