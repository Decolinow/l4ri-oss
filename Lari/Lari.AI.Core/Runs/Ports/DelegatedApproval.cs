using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Runs.Ports;

/// <summary>
/// Finds the run that really waits for a decision when a person acts on the root run of a delegation tree. A specialist that
/// a root run delegated to may ask for a tool approval; the root then waits on that child (<see cref="ToolCallCheckpoint.WaitingForDelegation"/>),
/// and only the child holds the pending call. A person (or a screen) that knows only the root run decides through it, so the
/// routes that approve, reject and resume resolve the target first and act on the run this returns. A question a specialist asks the
/// user (<see cref="AgentRunState.WaitingForInput"/>) is found the same way.
/// </summary>
public static class DelegatedApproval
{
    private const int MaxDepth = 16;

    /// <summary>
    /// Follows the delegation waits from <paramref name="runId"/> down to the run whose checkpoint waits for <paramref name="toolCallId"/>
    /// (or, when <paramref name="toolCallId"/> is <c>null</c>, to the deepest run that no longer waits on a child). Returns
    /// <paramref name="runId"/> itself when it holds the call already, when it is not waiting, or when no run of the chain waits for that call.
    /// </summary>
    /// <param name="runStore">The run store.</param>
    /// <param name="runId">The run a person acts on, usually the root run.</param>
    /// <param name="tenantId">The tenant of the runs.</param>
    /// <param name="toolCallId">The pending tool call, or <c>null</c> to find the run to resume.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The run to decide on or to resume.</returns>
    public static async ValueTask<AgentRunId> ResolveAsync(
        IRunStore runStore,
        AgentRunId runId,
        string tenantId,
        string? toolCallId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runStore);
        var current = runId;
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            var run = await runStore.GetAsync(current, tenantId, cancellationToken);
            if (run is not { ToolCallCheckpoint: { } checkpoint } || !AgentRunTransitions.IsPaused(run.State))
            {
                return runId;
            }

            if (checkpoint.WaitingForDelegation is { } wait)
            {
                // A round that ran several delegations together can wait on more than one child: the one that holds the call is
                // looked for among all of them; without a call to look for, the first child (the one the run's state follows) is it.
                var next = wait.ChildRunId;
                if (toolCallId is not null && checkpoint.SiblingDelegations is { Count: > 0 })
                {
                    foreach (var candidate in checkpoint.AllDelegationWaits())
                    {
                        var resolved = await ResolveAsync(runStore, candidate.ChildRunId, tenantId, toolCallId, cancellationToken);
                        var holder = await runStore.GetAsync(resolved, tenantId, cancellationToken);
                        if (holder?.ToolCallCheckpoint is { } held
                            && AgentRunTransitions.IsPaused(holder.State)
                            && held.WaitingForDelegation is null
                            && string.Equals(
                                holder.State == AgentRunState.WaitingForInput ? held.UserQuestion?.CallId : held.WaitingForApprovalCallId,
                                toolCallId,
                                StringComparison.Ordinal))
                        {
                            return resolved;
                        }
                    }
                }

                current = next;
                continue;
            }

            var pendingCallId = run.State == AgentRunState.WaitingForInput
                ? checkpoint.UserQuestion?.CallId
                : checkpoint.WaitingForApprovalCallId;
            return toolCallId is null || string.Equals(pendingCallId, toolCallId, StringComparison.Ordinal)
                ? current
                : runId;
        }

        return runId;
    }
}
