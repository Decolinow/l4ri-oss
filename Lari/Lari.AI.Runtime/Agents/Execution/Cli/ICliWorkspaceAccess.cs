using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>
/// Implemented by the host's own tool gateway to say whether the run's user may use the workspace operations, which the
/// workspace gateway offers itself instead of going through the host's tool pipeline. A workspace gateway whose inner
/// gateway does not implement it refuses them all, so a gateway that wraps the runtime's one has to forward it.
/// </summary>
public interface ICliWorkspaceAccess
{
    /// <summary>True when the user may use <paramref name="tool"/>, decided from its required permissions at the time of the call.</summary>
    ValueTask<bool> CanUseAsync(ToolDescriptor tool, CancellationToken cancellationToken);
}
