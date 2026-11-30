using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Agents.Domain;

public class DelegationOutcomeTests
{
    [Fact]
    public void IsError_WhenStatusIsCompleted_IsFalse()
    {
        var outcome = new DelegationOutcome(AgentId.Create(), AgentRunId.Create(), AgentRunState.Completed, "answer");

        Assert.False(outcome.IsError);
    }

    [Theory]
    [InlineData(AgentRunState.Failed)]
    [InlineData(AgentRunState.Cancelled)]
    [InlineData(AgentRunState.Created)]
    [InlineData(AgentRunState.Running)]
    [InlineData(AgentRunState.WaitingForApproval)]
    public void IsError_WhenStatusIsNotCompleted_IsTrue(AgentRunState status)
    {
        var outcome = new DelegationOutcome(AgentId.Create(), AgentRunId.Create(), status, "reason");

        Assert.True(outcome.IsError);
    }

    [Theory]
    [InlineData(AgentRunState.WaitingForApproval, true)]
    [InlineData(AgentRunState.Completed, false)]
    [InlineData(AgentRunState.Failed, false)]
    [InlineData(AgentRunState.Cancelled, false)]
    public void IsPending_IsTrueOnlyWhileChildWaitsForApproval(AgentRunState status, bool expected)
    {
        var outcome = new DelegationOutcome(AgentId.Create(), AgentRunId.Create(), status, "answer");

        Assert.Equal(expected, outcome.IsPending);
    }
}
