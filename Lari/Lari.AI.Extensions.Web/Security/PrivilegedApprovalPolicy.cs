using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using System.Security.Claims;

namespace Lari.AI.Api.Security;

/// <summary>
/// Decides who may approve a privileged tool call. <c>ApprovalsController</c> and <c>AgentRunHub</c> share it so
/// the REST and SignalR transports apply the same rule. Rejecting a call never needs the permission.
/// </summary>
public static class PrivilegedApprovalPolicy
{
    /// <summary>
    /// True when the call the run is paused on is privileged. The live descriptor decides; a tool whose descriptor
    /// does not resolve counts as privileged, so an unknown tool cannot be approved by an ordinary member. A call
    /// id the run is not paused on is not privileged here: the runtime refuses that decision on its own.
    /// </summary>
    public static async ValueTask<bool> IsPrivilegedCallAsync(
        IToolRegistry? toolRegistry,
        AgentRun run,
        string toolCallId,
        CancellationToken cancellationToken)
    {
        var toolName = run.ToolCallCheckpoint?.Calls
            .FirstOrDefault(call => string.Equals(call.CallId, toolCallId, StringComparison.Ordinal))?.ToolName;
        if (toolName is null)
        {
            return false;
        }

        // A CLI approval (a typed workspace operation) has no registered tool descriptor. Its decision belongs to the run's owner
        // or an administrator, which the callers already check, so it is not a privileged call.
        if (run.ToolCallCheckpoint?.CliPauseCount is not null)
        {
            return false;
        }

        if (toolRegistry is null)
        {
            return true;
        }

        var descriptor = await toolRegistry.GetDescriptorAsync(toolName, run.TenantId, cancellationToken);
        return descriptor is null || descriptor.Risk == ToolRisk.Privileged;
    }

    /// <summary>True for a holder of <see cref="LariPermissions.ToolsPrivileged"/> (the built-in Administrator and Operator profiles hold it).</summary>
    public static bool MayApprovePrivileged(ClaimsPrincipal? user)
        => user is not null
            && user.HasClaim(LariClaimTypes.Permission, LariPermissions.ToolsPrivileged);
}
