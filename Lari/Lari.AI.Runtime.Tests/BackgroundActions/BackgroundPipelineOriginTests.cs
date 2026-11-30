using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Tools.Pipeline;
using Xunit;

namespace Lari.AI.Runtime.Tests.BackgroundActions;

/// <summary>
/// A background tool is recorded by the model loop and run by the executor; every other origin waits for a result inside its own flow,
/// so the pipeline refuses to run it there, before anything executes.
/// </summary>
public class BackgroundPipelineOriginTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<ToolCallOrigin> RefusedOrigins => new(
        ToolCallOrigin.Hook, ToolCallOrigin.Placeholder, ToolCallOrigin.DeterministicPlan, ToolCallOrigin.CliBridge);

    public static TheoryData<ToolCallOrigin> AllowedOrigins => new(ToolCallOrigin.ModelLoop, ToolCallOrigin.BackgroundExecutor);

    private static (BackgroundHarness H, ToolCallRequest Request) Setup(ToolCallOrigin origin, bool requiresApproval)
    {
        var h = new BackgroundHarness();
        h.AddTool("send_email", requiresApproval: requiresApproval);
        var invocation = new ToolInvocationContext("c1", "send_email", """{"to":"a"}""", AgentRunId.Create(), BackgroundHarness.Tenant)
        {
            UserId = BackgroundHarness.User
        };
        return (h, new ToolCallRequest(invocation, origin));
    }

    [Theory]
    [MemberData(nameof(RefusedOrigins))]
    public async Task ANoApprovalBackgroundTool_IsRefusedFromOriginsThatWaitForTheResult_AndNeverRuns(ToolCallOrigin origin)
    {
        var (h, request) = Setup(origin, requiresApproval: false);

        var prepared = await h.Pipeline.PrepareAsync(request, Ct);
        var outcome = await h.Pipeline.InvokeAsync(prepared, Ct);

        Assert.Equal(ToolCallStatus.NotVisible, prepared.Status);
        Assert.Equal("background_tool_origin", prepared.Reason);
        Assert.Contains("runs in the background", prepared.Message);
        Assert.True(outcome.Result.IsError);
        Assert.Equal(0, h.Invoker.CountFor("send_email"));
    }

    [Theory]
    [MemberData(nameof(RefusedOrigins))]
    public async Task AnApprovalBackgroundTool_IsRefusedFromThoseOriginsToo_EvenWithAnApprovalInHand(ToolCallOrigin origin)
    {
        var (h, request) = Setup(origin, requiresApproval: true);

        var prepared = await h.Pipeline.PrepareAsync(request with { Approval = new ToolCallApproval(true, null, "someone") }, Ct);

        Assert.Equal(ToolCallStatus.NotVisible, prepared.Status);
        Assert.Equal(0, h.Invoker.CountFor("send_email"));
    }

    [Theory]
    [MemberData(nameof(AllowedOrigins))]
    public async Task TheModelLoopAndTheExecutor_PrepareABackgroundToolAsAnyOther(ToolCallOrigin origin)
    {
        var (h, request) = Setup(origin, requiresApproval: false);

        var prepared = await h.Pipeline.PrepareAsync(request, Ct);

        Assert.Equal(ToolCallStatus.Ready, prepared.Status);
    }

    [Theory]
    [MemberData(nameof(RefusedOrigins))]
    public async Task AnInlineToolIsUnaffected_FromEveryOrigin(ToolCallOrigin origin)
    {
        var h = new BackgroundHarness();
        h.AddTool("plain", ToolRisk.ReadOnly, requiresApproval: false, mode: ToolExecutionMode.Inline);
        var invocation = new ToolInvocationContext("c1", "plain", "{}", AgentRunId.Create(), BackgroundHarness.Tenant) { UserId = BackgroundHarness.User };

        var prepared = await h.Pipeline.PrepareAsync(new ToolCallRequest(invocation, origin), Ct);
        var outcome = await h.Pipeline.InvokeAsync(prepared, Ct);

        Assert.Equal(ToolCallStatus.Completed, outcome.Status);
        Assert.Equal(1, h.Invoker.CountFor("plain"));
    }
}
