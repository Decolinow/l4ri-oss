using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Application;

public sealed class ToolDecisionServiceTests
{
    [Fact]
    public async Task APrivilegedCall_NeedsThePermissionToApprove_AndNotToReject()
    {
        var store = new InMemoryRunStore();
        var run = await CreateAsync(store, new ToolCallCheckpoint([new("call-1", "Unknown", "{}")], [], "call-1"));
        var (service, runtime, resumer) = Create(store);

        var approval = await service.DecideAsync(new ToolDecision(run, "call-1", "t1", "u1", Approve: true), TestContext.Current.CancellationToken);
        var rejection = await service.DecideAsync(new ToolDecision(run, "call-1", "t1", "u1", Approve: false), TestContext.Current.CancellationToken);

        Assert.Equal(ToolDecisionStatus.Forbidden, approval.Status);
        Assert.Equal(ToolDecisionStatus.Ok, rejection.Status);
        runtime.Verify(r => r.RejectToolAsync(run.Id, "t1", "call-1", null, "u1", It.IsAny<CancellationToken>()), Times.Once);
        resumer.Verify(r => r.Resume(run.Id, "t1"), Times.Once);
    }

    [Fact]
    public async Task ARefusalOfTheRuntime_IsAConflict_AndNothingResumes()
    {
        var store = new InMemoryRunStore();
        var run = await CreateAsync(store, new ToolCallCheckpoint([new("call-1", "Tool", "{}")], [], "call-1"));
        var (service, runtime, resumer) = Create(store);
        runtime.Setup(r => r.ApproveToolAsync(run.Id, "t1", "call-1", "u1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("This tenant requires a second person."));

        var result = await service.DecideAsync(
            new ToolDecision(run, "call-1", "t1", "u1", Approve: true) { MayApprovePrivileged = true }, TestContext.Current.CancellationToken);

        Assert.Equal(ToolDecisionStatus.Conflict, result.Status);
        Assert.IsType<InvalidOperationException>(result.Error);
        resumer.Verify(r => r.Resume(It.IsAny<AgentRunId>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ADelegatedCall_IsDecidedOnTheChildThatHoldsIt()
    {
        var store = new InMemoryRunStore();
        var child = await CreateAsync(store, new ToolCallCheckpoint([new("call-1", "Tool", "{}")], [], "call-1"));
        var root = await CreateAsync(store, new ToolCallCheckpoint(
            [new("delegate-1", "Specialist", "{}")], [], WaitingForDelegation: new ToolCallDelegationWait("delegate-1", child.Id)));
        var (service, runtime, resumer) = Create(store);

        await service.DecideAsync(
            new ToolDecision(root, "call-1", "t1", "u1", Approve: true) { MayApprovePrivileged = true }, TestContext.Current.CancellationToken);

        runtime.Verify(r => r.ApproveToolAsync(child.Id, "t1", "call-1", "u1", It.IsAny<CancellationToken>()), Times.Once);
        resumer.Verify(r => r.Resume(child.Id, "t1"), Times.Once);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ARefusedOrFailingAccessCheck_StopsTheApproval_EvenOfTheRequester_AndNotTheRejection(bool fails, bool delegated)
    {
        var store = new InMemoryRunStore();
        var run = await CreateAsync(store, new ToolCallCheckpoint([new("call-1", "Tool", "{}")], [], "call-1"));
        if (delegated)
        {
            run = await CreateAsync(store, new ToolCallCheckpoint(
                [new("delegate-1", "Specialist", "{}")], [], WaitingForDelegation: new ToolCallDelegationWait("delegate-1", run.Id)));
        }

        var check = new Mock<IApprovalAccessCheck>();
        if (fails)
        {
            check.Setup(c => c.MayApproveAsync(It.IsAny<ApprovalPreviewRequest>(), It.IsAny<CancellationToken>()))
                .Throws(new InvalidOperationException("store down"));
        }

        var runtime = new Mock<IAgentRuntime>();
        var resumer = new Mock<IDecidedRunResumer>();
        var service = new ToolDecisionService(runtime.Object, store, resumer.Object, accessChecks: [check.Object]);

        var approval = await service.DecideAsync(
            new ToolDecision(run, "call-1", "t1", "u1", Approve: true) { MayApprovePrivileged = true }, TestContext.Current.CancellationToken);

        Assert.Equal(ToolDecisionStatus.Forbidden, approval.Status);
        Assert.Equal(ApprovalAccess.Refused, approval.Message);
        runtime.VerifyNoOtherCalls();
        resumer.VerifyNoOtherCalls();

        var rejection = await service.DecideAsync(
            new ToolDecision(run, "call-1", "t1", "u1", Approve: false), TestContext.Current.CancellationToken);
        Assert.Equal(ToolDecisionStatus.Ok, rejection.Status);
    }

    private static (ToolDecisionService Service, Mock<IAgentRuntime> Runtime, Mock<IDecidedRunResumer> Resumer) Create(IRunStore store)
    {
        var runtime = new Mock<IAgentRuntime>();
        var resumer = new Mock<IDecidedRunResumer>();
        return (new ToolDecisionService(runtime.Object, store, resumer.Object), runtime, resumer);
    }

    private static async Task<AgentRun> CreateAsync(InMemoryRunStore store, ToolCallCheckpoint checkpoint)
    {
        var run = new AgentRun(
            new AgentRunId(Guid.NewGuid()), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()),
            AgentRunState.WaitingForApproval, "input", "t1", DateTimeOffset.UtcNow)
        {
            UserId = "u1",
            ToolCallCheckpoint = checkpoint
        };
        await store.CreateAsync(run, cancellationToken: TestContext.Current.CancellationToken);
        return run;
    }
}
