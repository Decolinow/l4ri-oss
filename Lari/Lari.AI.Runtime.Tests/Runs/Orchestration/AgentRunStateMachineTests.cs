using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Runs.Orchestration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Orchestration;

public class AgentRunStateMachineTests
{
    [Fact]
    public void CanTransition_AllowsExpectedLifecycle()
    {
        Assert.True(AgentRunStateMachine.CanTransition(AgentRunState.Created, AgentRunState.Queued));
        Assert.True(AgentRunStateMachine.CanTransition(AgentRunState.Queued, AgentRunState.Running));
        Assert.True(AgentRunStateMachine.CanTransition(AgentRunState.Running, AgentRunState.Completed));
    }

    [Fact]
    public void CanTransition_AcceptsFailureBeforeQueueing()
    {
        Assert.True(AgentRunStateMachine.CanTransition(AgentRunState.Created, AgentRunState.Failed));
    }

    [Fact]
    public void CanTransition_AllowsEndingARunThatNeverStarted()
    {
        Assert.True(AgentRunStateMachine.CanTransition(AgentRunState.Queued, AgentRunState.Failed));
        Assert.True(AgentRunStateMachine.CanTransition(AgentRunState.Queued, AgentRunState.Cancelled));
        Assert.True(AgentRunStateMachine.CanTransition(AgentRunState.Created, AgentRunState.Cancelled));
    }

    [Fact]
    public void CanTransition_StillRejectsCompletingARunThatNeverRan()
    {
        Assert.False(AgentRunStateMachine.CanTransition(AgentRunState.Queued, AgentRunState.Completed));
        Assert.False(AgentRunStateMachine.CanTransition(AgentRunState.Created, AgentRunState.Completed));
    }

    [Fact]
    public void CanTransition_RejectsReturningFromTerminalState()
    {
        Assert.False(AgentRunStateMachine.CanTransition(AgentRunState.Completed, AgentRunState.Running));
        Assert.False(AgentRunStateMachine.CanTransition(AgentRunState.Cancelled, AgentRunState.Running));
    }
}
