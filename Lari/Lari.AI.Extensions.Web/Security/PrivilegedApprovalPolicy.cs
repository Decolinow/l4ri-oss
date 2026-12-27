using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Runs.Application;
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
    public static ValueTask<bool> IsPrivilegedCallAsync(
        IToolRegistry? toolRegistry,
        AgentRun run,
        string toolCallId,
        CancellationToken cancellationToken)
        => ToolDecisionService.IsPrivilegedCallAsync(toolRegistry, run, toolCallId, cancellationToken);

    /// <summary>True for a holder of <see cref="LariPermissions.ToolsPrivileged"/> (the built-in Administrator and Operator profiles hold it).</summary>
    public static bool MayApprovePrivileged(ClaimsPrincipal? user)
        => user is not null
            && user.HasClaim(LariClaimTypes.Permission, LariPermissions.ToolsPrivileged);
}
