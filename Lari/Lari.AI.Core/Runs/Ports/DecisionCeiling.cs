using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Runs.Ports;

/// <summary>
/// Keeps a paused run within the permissions of whoever lets it go on. A run keeps the ceiling of the caller who started it, so a
/// narrowed personal access token that approves, rejects, answers or resumes a run with a wider limit (or none) would otherwise make
/// it act with more than the token holds. Call it before the decision is recorded: from then on the run may be resumed by anyone.
/// </summary>
public static class DecisionCeiling
{
    private const int MaxDepth = 16;

    /// <summary>What a caller is told when the run store cannot keep the limit.</summary>
    public const string Refused = "This access token is limited, and the run store cannot keep that limit on the run.";

    /// <summary>
    /// Narrows the ceiling of <paramref name="runId"/> and of the runs that delegated to it, which continue with its result. Does
    /// nothing and returns true when <paramref name="ceiling"/> is null. False when the store cannot keep the limit: the caller must
    /// then refuse the decision. The narrowing stays when the decision is refused afterwards.
    /// </summary>
    public static async ValueTask<bool> TryApplyAsync(
        IRunStore runStore,
        AgentRunId runId,
        string tenantId,
        IReadOnlyList<string>? ceiling,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runStore);
        if (ceiling is null)
        {
            return true;
        }

        AgentRunId? current = runId;
        for (var depth = 0; current is { } id && depth < MaxDepth; depth++)
        {
            if (!await runStore.TryNarrowPermissionCeilingAsync(id, tenantId, ceiling, cancellationToken))
            {
                return false;
            }

            current = (await runStore.GetAsync(id, tenantId, cancellationToken))?.ParentRunId;
        }

        return true;
    }
}
