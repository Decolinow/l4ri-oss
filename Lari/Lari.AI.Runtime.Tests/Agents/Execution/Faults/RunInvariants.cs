using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Faults;

/// <summary>What "a run ended correctly" means, stated once for every fault row.</summary>
internal static class RunInvariants
{
    private static readonly AgentRunEventType[] TerminalEventTypes =
    [
        AgentRunEventType.RunCompleted,
        AgentRunEventType.RunFailed,
        AgentRunEventType.RunCancelled,
        AgentRunEventType.BudgetExceeded,
        AgentRunEventType.ContextLimitExceeded
    ];

    /// <summary>
    /// The run exists and is terminal or waiting for approval; a terminal run published exactly one terminal
    /// event and a waiting run none; the sequence numbers of its events strictly increase in publish order.
    /// </summary>
    public static void AssertHold(IReadOnlyList<AgentRunEvent> published, AgentRun? run)
    {
        Assert.NotNull(run);
        var terminal = AgentRunTransitions.IsTerminal(run.State);
        Assert.True(
            terminal || run.State == AgentRunState.WaitingForApproval,
            $"The run is neither terminal nor waiting for approval: {run.State}.");

        var ofRun = published.Where(runEvent => runEvent.RunId == run.Id).ToList();
        var terminalEvents = ofRun.Count(runEvent => TerminalEventTypes.Contains(runEvent.Type));
        if (terminal)
        {
            Assert.True(terminalEvents == 1, $"A {run.State} run must publish exactly one terminal event, found {terminalEvents}.");
        }
        else
        {
            Assert.True(terminalEvents == 0, $"A run waiting for approval must publish no terminal event, found {terminalEvents}.");
        }

        for (var i = 1; i < ofRun.Count; i++)
        {
            Assert.True(
                ofRun[i].Sequence > ofRun[i - 1].Sequence,
                $"Event sequence does not increase at position {i}: {ofRun[i - 1].Sequence} then {ofRun[i].Sequence}.");
        }
    }
}
