using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Xunit;
using Xunit.Sdk;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Faults;

public sealed class RunInvariantsTests
{
    private static AgentRun RunIn(AgentRunState state)
        => new(AgentRunId.Create(), AgentId.Create(), new AgentVersionId(Guid.NewGuid()), state, "go", string.Empty, DateTimeOffset.UtcNow);

    private static AgentRunEvent Event(AgentRun run, AgentRunEventType type, long sequence)
        => new(type, type.ToString(), DateTimeOffset.UtcNow) { RunId = run.Id, Sequence = sequence };

    [Fact]
    public void AssertHold_AcceptsATerminalRunWithOneTerminalEvent()
    {
        var run = RunIn(AgentRunState.Completed);

        RunInvariants.AssertHold(
            [Event(run, AgentRunEventType.RunStarted, 1), Event(run, AgentRunEventType.RunCompleted, 2)],
            run);
    }

    [Fact]
    public void AssertHold_RejectsARunThatIsStillRunning()
    {
        var run = RunIn(AgentRunState.Running);

        Assert.ThrowsAny<XunitException>(() => RunInvariants.AssertHold([Event(run, AgentRunEventType.RunStarted, 1)], run));
    }

    [Fact]
    public void AssertHold_RejectsATerminalRunWithTwoTerminalEvents()
    {
        var run = RunIn(AgentRunState.Failed);

        Assert.ThrowsAny<XunitException>(() => RunInvariants.AssertHold(
            [Event(run, AgentRunEventType.RunFailed, 1), Event(run, AgentRunEventType.RunCancelled, 2)],
            run));
    }

    [Fact]
    public void AssertHold_RejectsAnEventSequenceThatDoesNotIncrease()
    {
        var run = RunIn(AgentRunState.Completed);

        Assert.ThrowsAny<XunitException>(() => RunInvariants.AssertHold(
            [Event(run, AgentRunEventType.RunStarted, 2), Event(run, AgentRunEventType.RunCompleted, 2)],
            run));
    }
}
