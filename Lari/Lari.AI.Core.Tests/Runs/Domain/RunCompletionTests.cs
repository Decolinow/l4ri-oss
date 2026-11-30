using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Runs.Domain;

public class RunCompletionTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 23, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(AgentRunState.Created)]
    [InlineData(AgentRunState.Queued)]
    [InlineData(AgentRunState.Running)]
    [InlineData(AgentRunState.WaitingForApproval)]
    public void Constructor_RejectsNonTerminalFinalState(AgentRunState state)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new RunCompletion(AgentRunId.Create(), state, Now));
    }

    [Theory]
    [InlineData(AgentRunState.Completed)]
    [InlineData(AgentRunState.Failed)]
    [InlineData(AgentRunState.Cancelled)]
    [InlineData(AgentRunState.TimedOut)]
    public void Constructor_AcceptsTerminalFinalState(AgentRunState state)
    {
        var completion = new RunCompletion(AgentRunId.Create(), state, Now, "reason");

        Assert.Equal(state, completion.FinalState);
    }
}
