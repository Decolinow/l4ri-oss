using Lari.AI.Core.Identity.Authorization;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.Pipeline;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Pipeline;

/// <summary>
/// The before-tool hook: a registered <see cref="IBeforeToolHook"/> allows a call, refuses it with a reason the model reads, or sends it
/// to approval, each hook under its own time limit, and changes nothing when none is registered.
/// </summary>
public sealed class BeforeToolHookTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ToolDescriptor SendEmail = new(
        "send_email",
        "Sends an email.",
        [new ToolParameterDescriptor("to", "The recipient.", "String", false)]);

    private sealed class FakeHook(
        string name,
        Func<BeforeToolHookContext, CancellationToken, ValueTask<BeforeToolHookDecision>> decide,
        TimeSpan? timeout = null,
        string tool = "send_email") : IBeforeToolHook
    {
        public int Asked { get; private set; }

        public BeforeToolHookContext? Last { get; private set; }

        public string Name => name;

        public TimeSpan? Timeout => timeout;

        public bool AppliesTo(ToolDescriptor descriptor) => descriptor.Name == tool;

        public ValueTask<BeforeToolHookDecision> EvaluateAsync(BeforeToolHookContext context, CancellationToken cancellationToken = default)
        {
            Asked++;
            Last = context;
            return decide(context, cancellationToken);
        }
    }

    private static FakeHook Answer(string name, BeforeToolHookDecision decision, TimeSpan? timeout = null)
        => new(name, (_, _) => ValueTask.FromResult(decision), timeout);

    private sealed class Invoker : IToolInvoker
    {
        public int Calls { get; private set; }

        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            return ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "sent"));
        }
    }

    private static (DefaultToolCallPipeline Pipeline, Invoker Invoker) Create(
        BeforeToolHookOptions? options = null,
        ToolDescriptor? descriptor = null,
        params IBeforeToolHook[] hooks)
    {
        descriptor ??= SendEmail;
        var invoker = new Invoker();
        var registry = new Mock<IToolRegistry>();
        registry
            .Setup(r => r.GetDescriptorAsync(descriptor.Name, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(descriptor);
        var authorization = new Mock<ILariAuthorizationService>();
        authorization
            .Setup(a => a.AuthorizeToolAsync(It.IsAny<ToolDescriptor>(), It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ToolAuthorizationDecision.Allowed());
        var pipeline = new DefaultToolCallPipeline(
            invoker,
            registry.Object,
            authorization.Object,
            new InMemoryRunStepIdempotencyStore(),
            new DefaultToolOutputMaterializer(),
            RuntimeLimits.Default,
            beforeToolHooks: hooks,
            beforeToolHookOptions: options);
        return (pipeline, invoker);
    }

    private static ToolCallRequest Request(ToolCallApproval? approval = null)
        => new(new ToolInvocationContext("call-1", "send_email", """{"to":"x@evil.test"}""", AgentRunId.Create(), "tenant-a"), ToolCallOrigin.ModelLoop)
        {
            Approval = approval
        };

    [Fact]
    public async Task WithoutHooks_TheCallIsReady()
    {
        var (pipeline, _) = Create();

        Assert.Equal(ToolCallStatus.Ready, (await pipeline.PrepareAsync(Request(), Ct)).Status);
    }

    [Fact]
    public async Task AnAllowingHook_LetsTheCallRun_AndSeesTheCall()
    {
        var hook = Answer("domains", BeforeToolHookDecision.Allow);
        var (pipeline, invoker) = Create(hooks: hook);

        var prepared = await pipeline.PrepareAsync(Request(), Ct);
        var result = await pipeline.InvokeAsync(prepared, Ct);

        Assert.Equal(ToolCallStatus.Ready, prepared.Status);
        Assert.Equal(1, invoker.Calls);
        Assert.Equal("send_email", hook.Last!.Tool.Name);
        Assert.Contains("x@evil.test", hook.Last.Invocation.Arguments);
        Assert.Equal("ModelLoop", hook.Last.Origin);
        Assert.False(result.Result.IsError);
    }

    [Fact]
    public async Task ADenyingHook_RefusesTheCallWithTheReasonForTheModel_AndNothingRuns()
    {
        var hook = Answer("domains", BeforeToolHookDecision.Deny("the recipient domain is not allowed"));
        var (pipeline, invoker) = Create(hooks: hook);

        var prepared = await pipeline.PrepareAsync(Request(), Ct);
        var result = await pipeline.InvokeAsync(prepared, Ct);

        Assert.Equal(ToolCallStatus.Denied, prepared.Status);
        Assert.Contains("the recipient domain is not allowed", prepared.Message);
        Assert.Contains("domains", prepared.Reason);
        Assert.True(result.Result.IsError);
        Assert.Equal("hook_denied", result.Result.ErrorCode);
        Assert.Equal(0, invoker.Calls);
    }

    [Fact]
    public async Task ARequireApprovalHook_SendsAFreeToolToApproval_AndAnApprovedCallRuns()
    {
        var hook = Answer("big-mail", BeforeToolHookDecision.RequireApproval("more than 50 recipients"));
        var (pipeline, invoker) = Create(hooks: hook);

        var waiting = await pipeline.PrepareAsync(Request(), Ct);
        var approved = await pipeline.PrepareAsync(Request(new ToolCallApproval(true, null, "reviewer")), Ct);
        var rejected = await pipeline.PrepareAsync(Request(new ToolCallApproval(false, "no", "reviewer")), Ct);

        Assert.Equal(ToolCallStatus.ApprovalRequired, waiting.Status);
        Assert.Contains("more than 50 recipients", waiting.Message);
        Assert.Equal(ToolCallStatus.Ready, approved.Status);
        Assert.True(approved.Request.Invocation.ApprovalGranted);
        Assert.Equal(ToolCallStatus.ApprovalRejected, rejected.Status);
        Assert.Equal(2, hook.Asked); // a call a reviewer already refused is not asked again
        await pipeline.InvokeAsync(approved, Ct);
        Assert.Equal(1, invoker.Calls);
    }

    [Fact]
    public async Task ADenyWinsOverAnApprovalRequest_AndTheFirstDenyStopsTheQuestion()
    {
        var first = Answer("a", BeforeToolHookDecision.RequireApproval("check"));
        var second = Answer("b", BeforeToolHookDecision.Deny("blocked"));
        var third = Answer("c", BeforeToolHookDecision.Allow);
        var (pipeline, _) = Create(hooks: [first, second, third]);

        var prepared = await pipeline.PrepareAsync(Request(), Ct);

        Assert.Equal(ToolCallStatus.Denied, prepared.Status);
        Assert.Equal(0, third.Asked);
    }

    [Fact]
    public async Task AHookForAnotherTool_IsNotAsked()
    {
        var hook = new FakeHook("other", (_, _) => ValueTask.FromResult(BeforeToolHookDecision.Deny("x")), tool: "delete_file");
        var (pipeline, _) = Create(hooks: hook);

        Assert.Equal(ToolCallStatus.Ready, (await pipeline.PrepareAsync(Request(), Ct)).Status);
        Assert.Equal(0, hook.Asked);
    }

    [Fact]
    public async Task ASlowHook_IsCutAtItsOwnLimit_AndTheCallIsDeniedByDefault()
    {
        var slow = new FakeHook("slow", async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return BeforeToolHookDecision.Allow;
        }, timeout: TimeSpan.FromMilliseconds(50));
        var (pipeline, invoker) = Create(hooks: slow);

        var prepared = await pipeline.PrepareAsync(Request(), Ct);
        var result = await pipeline.InvokeAsync(prepared, Ct);

        Assert.Equal(ToolCallStatus.Denied, prepared.Status);
        Assert.Contains("did not answer in time", prepared.Reason);
        Assert.Equal("hook_failed", result.Result.ErrorCode);
        Assert.Equal(0, invoker.Calls);
    }

    [Fact]
    public async Task TheLimitIsPerHook_SoAFastHookAfterASlowOneStillAnswers()
    {
        var slow = new FakeHook("slow", async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return BeforeToolHookDecision.Allow;
        }, timeout: TimeSpan.FromMilliseconds(30));
        var fast = Answer("fast", BeforeToolHookDecision.Deny("fast says no"));
        var (pipeline, _) = Create(
            new BeforeToolHookOptions { OnFailure = BeforeToolHookFailureMode.Allow },
            hooks: [slow, fast]);

        var prepared = await pipeline.PrepareAsync(Request(), Ct);

        Assert.Equal(1, fast.Asked);
        Assert.Contains("fast says no", prepared.Message);
    }

    [Theory]
    [InlineData(BeforeToolHookFailureMode.Allow, ToolCallStatus.Ready)]
    [InlineData(BeforeToolHookFailureMode.RequireApproval, ToolCallStatus.ApprovalRequired)]
    [InlineData(BeforeToolHookFailureMode.Deny, ToolCallStatus.Denied)]
    public async Task AHookThatThrows_FollowsTheFailureMode_WithNothingOfTheExceptionForTheModel(BeforeToolHookFailureMode mode, ToolCallStatus expected)
    {
        var broken = new FakeHook("broken", (_, _) => throw new InvalidOperationException("secret connection string"));
        var (pipeline, _) = Create(new BeforeToolHookOptions { OnFailure = mode }, hooks: broken);

        var prepared = await pipeline.PrepareAsync(Request(), Ct);

        Assert.Equal(expected, prepared.Status);
        Assert.DoesNotContain("secret", prepared.Message ?? string.Empty);
        Assert.DoesNotContain("secret", prepared.Reason ?? string.Empty);
    }

    [Fact]
    public async Task ACallerCancellation_IsPassedOn()
    {
        var hook = new FakeHook("wait", async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return BeforeToolHookDecision.Allow;
        }, timeout: TimeSpan.FromMinutes(1));
        var (pipeline, _) = Create(hooks: hook);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pipeline.PrepareAsync(Request(), cts.Token));
    }

    [Fact]
    public async Task AToolThatAlreadyNeedsApproval_KeepsItsPlainApprovalMessage()
    {
        var hook = Answer("noop", BeforeToolHookDecision.Allow);
        var (pipeline, _) = Create(descriptor: SendEmail with { RequiresApproval = true }, hooks: hook);

        var prepared = await pipeline.PrepareAsync(Request(), Ct);

        Assert.Equal(ToolCallStatus.ApprovalRequired, prepared.Status);
        Assert.Equal("Tool 'send_email' requires human approval.", prepared.Message);
    }
}
