using Lari.AI.Core.Runs.Domain;

namespace Lari.Samples.ResilientRuns;

/// <summary>
/// What "a run ended correctly" means, stated once for every scenario (the three invariants of the fault matrix in
/// <c>docs/runtime/execution-loop.md</c>): the run is terminal or waiting for approval; a terminal run published exactly one
/// terminal event and a waiting run none; the sequence numbers of its events strictly increase in publish order.
/// </summary>
public static class RunInvariants
{
    private static readonly AgentRunEventType[] Terminal =
    [
        AgentRunEventType.RunCompleted,
        AgentRunEventType.RunFailed,
        AgentRunEventType.RunCancelled,
        AgentRunEventType.BudgetExceeded,
        AgentRunEventType.ContextLimitExceeded,
    ];

    /// <summary>The result of checking one run.</summary>
    /// <param name="TerminalOrWaiting">Invariant 1.</param>
    /// <param name="TerminalEvents">How many terminal events were published (invariant 2 wants exactly one for a terminal run).</param>
    /// <param name="ExactlyOneTerminalEvent">Invariant 2.</param>
    /// <param name="SequencesIncrease">Invariant 3.</param>
    public sealed record Result(bool TerminalOrWaiting, int TerminalEvents, bool ExactlyOneTerminalEvent, bool SequencesIncrease)
    {
        /// <summary>True when all three invariants hold.</summary>
        public bool Holds => TerminalOrWaiting && ExactlyOneTerminalEvent && SequencesIncrease;
    }

    /// <summary>Checks the invariants for a run and the events published for it, in publish order.</summary>
    public static Result Check(AgentRun? run, IReadOnlyList<AgentRunEvent> published)
    {
        var terminalEvents = published.Count(e => Terminal.Contains(e.Type));
        var terminal = run is not null && AgentRunTransitions.IsTerminal(run.State);
        var waiting = run?.State == AgentRunState.WaitingForApproval;
        var oneTerminal = terminal ? terminalEvents == 1 : terminalEvents == 0;
        var increasing = true;
        for (var i = 1; i < published.Count; i++)
        {
            if (published[i].Sequence <= published[i - 1].Sequence)
            {
                increasing = false;
            }
        }

        return new Result(terminal || waiting, terminalEvents, oneTerminal, increasing);
    }
}
