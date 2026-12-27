using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Authorization;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.Pipeline;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Pipeline;

/// <summary>
/// The pre-approval validation hook: a registered <see cref="IToolPreflight"/> refuses a call that cannot succeed before the
/// approval pause, with a stable code, and changes nothing when none is registered.
/// </summary>
public sealed class ToolPreflightTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ToolDescriptor Generate = new(
        "generate_image",
        "Generates an image.",
        [new ToolParameterDescriptor("campaignId", "The campaign.", "String", false)])
    {
        RequiresApproval = true,
        IsPaid = true
    };

    private sealed class CampaignPreflight(Func<string?, bool> exists) : IToolPreflight
    {
        public int Checks { get; private set; }

        public bool AppliesTo(ToolDescriptor tool) => tool.Name == "generate_image";

        public ValueTask<ToolPreflightResult> CheckAsync(ToolDescriptor tool, ToolInvocationContext context, CancellationToken cancellationToken = default)
        {
            Checks++;
            var id = System.Text.Json.JsonDocument.Parse(context.Arguments).RootElement.TryGetProperty("campaignId", out var value)
                ? value.GetString()
                : null;
            return ValueTask.FromResult(id is null || exists(id)
                ? ToolPreflightResult.Valid
                : ToolPreflightResult.Reject("campaign_not_found", $"Campaign '{id}' does not exist. Read the campaigns and use one of their ids."));
        }
    }

    private sealed class Invoker : IToolInvoker
    {
        public int Calls { get; private set; }

        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            return ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "created: true"));
        }
    }

    private static (DefaultToolCallPipeline Pipeline, Invoker Invoker, Mock<ILariAuthorizationService> Authorization) Create(
        ToolDescriptor descriptor,
        params IToolPreflight[] preflights)
    {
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
            preflights: preflights);
        return (pipeline, invoker, authorization);
    }

    private static ToolCallRequest Request(string arguments = """{"campaignId":"unknown"}""")
        => new(new ToolInvocationContext("call-1", "generate_image", arguments, AgentRunId.Create(), "tenant-a"), ToolCallOrigin.ModelLoop);

    [Fact]
    public async Task Prepare_WithoutAPreflight_StillAsksForApproval()
    {
        var (pipeline, _, _) = Create(Generate);

        var prepared = await pipeline.PrepareAsync(Request(), Ct);

        Assert.Equal(ToolCallStatus.ApprovalRequired, prepared.Status);
        Assert.Null(prepared.ErrorCode);
    }

    [Fact]
    public async Task Prepare_WhenThePreflightRefuses_ReturnsAStableRefusalInsteadOfApprovalRequired()
    {
        var (pipeline, invoker, _) = Create(Generate, new CampaignPreflight(_ => false));

        var prepared = await pipeline.PrepareAsync(Request(), Ct);

        Assert.Equal(ToolCallStatus.InvalidArguments, prepared.Status);
        Assert.Equal("campaign_not_found", prepared.ErrorCode);
        Assert.Equal("campaign_not_found", prepared.Reason);
        Assert.Equal("Campaign 'unknown' does not exist. Read the campaigns and use one of their ids.", prepared.Message);
        Assert.Equal(0, invoker.Calls);

        // The refusal reaches the model with the same code, and nothing runs.
        var result = await pipeline.InvokeAsync(prepared, Ct);
        Assert.Equal(ToolCallStatus.InvalidArguments, result.Status);
        Assert.True(result.Result.IsError);
        Assert.Equal("campaign_not_found", result.Result.ErrorCode);
        Assert.Equal(0, invoker.Calls);
    }

    [Fact]
    public async Task Prepare_WhenThePreflightAccepts_GoesOnToApproval()
    {
        var preflight = new CampaignPreflight(_ => true);
        var (pipeline, _, _) = Create(Generate, preflight);

        var prepared = await pipeline.PrepareAsync(Request(), Ct);

        Assert.Equal(ToolCallStatus.ApprovalRequired, prepared.Status);
        Assert.Equal(1, preflight.Checks);
    }

    [Fact]
    public async Task Prepare_ChecksAgainWhenTheApprovedCallResumes_AndRefusesWhatChangedInTheMeantime()
    {
        var exists = true;
        var preflight = new CampaignPreflight(_ => exists);
        var (pipeline, invoker, _) = Create(Generate, preflight);
        Assert.Equal(ToolCallStatus.ApprovalRequired, (await pipeline.PrepareAsync(Request(), Ct)).Status);

        exists = false;
        var resumed = await pipeline.PrepareAsync(
            Request() with { Approval = new ToolCallApproval(true, null, "reviewer") }, Ct);

        Assert.Equal(ToolCallStatus.InvalidArguments, resumed.Status);
        Assert.Equal("campaign_not_found", resumed.ErrorCode);
        Assert.Equal(0, invoker.Calls);
    }

    [Fact]
    public async Task Prepare_AnApprovedCallThatStillChecksOut_IsReady()
    {
        var (pipeline, _, _) = Create(Generate, new CampaignPreflight(_ => true));

        var prepared = await pipeline.PrepareAsync(
            Request() with { Approval = new ToolCallApproval(true, null, "reviewer") }, Ct);

        Assert.Equal(ToolCallStatus.Ready, prepared.Status);
    }

    [Fact]
    public async Task Prepare_ARejectedDecision_DoesNotRunThePreflight()
    {
        var preflight = new CampaignPreflight(_ => false);
        var (pipeline, _, _) = Create(Generate, preflight);

        var prepared = await pipeline.PrepareAsync(
            Request() with { Approval = new ToolCallApproval(false, "no", "reviewer") }, Ct);

        Assert.Equal(ToolCallStatus.ApprovalRejected, prepared.Status);
        Assert.Equal(0, preflight.Checks);
    }

    [Fact]
    public async Task Prepare_APreflightThatDoesNotApplyToTheTool_IsNotCalled()
    {
        var preflight = new CampaignPreflight(_ => false);
        var other = Generate with { Name = "other_tool" };
        var (pipeline, _, _) = Create(other, preflight);
        var request = Request();
        request = request with { Invocation = request.Invocation with { ToolName = "other_tool" } };

        var prepared = await pipeline.PrepareAsync(request, Ct);

        Assert.Equal(ToolCallStatus.ApprovalRequired, prepared.Status);
        Assert.Equal(0, preflight.Checks);
    }

    [Fact]
    public async Task Prepare_WhenTheSchemaIsInvalid_ThePreflightIsNotCalled()
    {
        var preflight = new CampaignPreflight(_ => false);
        var (pipeline, _, _) = Create(Generate, preflight);

        var prepared = await pipeline.PrepareAsync(Request("""{"campaignId":42}"""), Ct);

        Assert.Equal(ToolCallStatus.InvalidArguments, prepared.Status);
        Assert.Null(prepared.ErrorCode);
        Assert.Equal(0, preflight.Checks);
    }

    [Fact]
    public async Task Prepare_WhenAuthorizationDenies_ThePreflightIsNotCalled_SoDataIsNotProbed()
    {
        var preflight = new CampaignPreflight(_ => false);
        var (pipeline, _, authorization) = Create(Generate, preflight);
        authorization
            .Setup(a => a.AuthorizeToolAsync(It.IsAny<ToolDescriptor>(), It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ToolAuthorizationDecision.Denied("no"));

        var prepared = await pipeline.PrepareAsync(Request(), Ct);

        Assert.Equal(ToolCallStatus.Denied, prepared.Status);
        Assert.Equal(0, preflight.Checks);
    }

    [Fact]
    public async Task Prepare_APreflightThatThrows_FailsClosedWithoutLeakingTheException()
    {
        var failing = new Mock<IToolPreflight>();
        failing.Setup(p => p.AppliesTo(It.IsAny<ToolDescriptor>())).Returns(true);
        failing
            .Setup(p => p.CheckAsync(It.IsAny<ToolDescriptor>(), It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("connection string secret"));
        var (pipeline, invoker, _) = Create(Generate, failing.Object);

        var prepared = await pipeline.PrepareAsync(Request(), Ct);

        Assert.Equal(ToolCallStatus.InvalidArguments, prepared.Status);
        Assert.Equal("preflight_failed", prepared.ErrorCode);
        Assert.DoesNotContain("secret", prepared.Message, StringComparison.Ordinal);
        Assert.Equal(0, invoker.Calls);
    }

    [Fact]
    public async Task Prepare_ACancelledPreflight_PropagatesTheCancellation()
    {
        var cancelling = new Mock<IToolPreflight>();
        cancelling.Setup(p => p.AppliesTo(It.IsAny<ToolDescriptor>())).Returns(true);
        cancelling
            .Setup(p => p.CheckAsync(It.IsAny<ToolDescriptor>(), It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        var (pipeline, _, _) = Create(Generate, cancelling.Object);

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await pipeline.PrepareAsync(Request(), Ct));
    }

    [Fact]
    public async Task Prepare_SeveralPreflights_TheFirstRefusalWins()
    {
        var second = new CampaignPreflight(_ => false);
        var (pipeline, _, _) = Create(
            Generate,
            new FixedPreflight(ToolPreflightResult.Reject("brand_mismatch", "Wrong brand.")),
            second);

        var prepared = await pipeline.PrepareAsync(Request(), Ct);

        Assert.Equal("brand_mismatch", prepared.ErrorCode);
        Assert.Equal(0, second.Checks);
    }

    [Fact]
    public void Reject_WithABlankCode_UsesInvalidArguments()
    {
        var verdict = ToolPreflightResult.Reject(" ", "Bad.");

        Assert.False(verdict.IsValid);
        Assert.Equal(ToolErrorCodes.InvalidArguments, verdict.ErrorCode);
        Assert.True(ToolPreflightResult.Valid.IsValid);
        Assert.Throws<ArgumentException>(() => ToolPreflightResult.Reject("x", " "));
    }

    [Fact]
    public async Task TheRegisteredPipeline_UsesThePreflightsRegisteredInDependencyInjection()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IToolInvoker>(new Invoker());
        services.AddSingleton<IToolPreflight>(new FixedPreflight(ToolPreflightResult.Reject("campaign_not_found", "No such campaign.")));
        using var provider = services.BuildServiceProvider();
        var pipeline = ToolCallPipelineFactory.Create(provider);
        var agent = AgentDefinitions.CreateDefault("A", "d", tools: [Generate]);

        var prepared = await pipeline.PrepareAsync(Request() with { Agent = agent }, Ct);

        Assert.Equal(ToolCallStatus.InvalidArguments, prepared.Status);
        Assert.Equal("campaign_not_found", prepared.ErrorCode);
    }

    private sealed class FixedPreflight(ToolPreflightResult verdict) : IToolPreflight
    {
        public bool AppliesTo(ToolDescriptor tool) => true;

        public ValueTask<ToolPreflightResult> CheckAsync(ToolDescriptor tool, ToolInvocationContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(verdict);
    }

    [Fact]
    public async Task RunAsync_ARefusedCallNeverPausesTheRun_AndTheModelReadsTheRefusal()
    {
        var registry = new InMemoryAgentRegistry();
        var runStore = new InMemoryRunStore();
        var chatStore = new InMemoryChatStore();
        var agent = AgentDefinitions.CreateDefault("Artist", "Desc", "Prompt") with { Tools = [Generate] };
        registry.Register(agent);

        string? modelSaw = null;
        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions? _, CancellationToken _) =>
            {
                var result = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().FirstOrDefault();
                if (result is not null)
                {
                    modelSaw = result.Result?.ToString();
                    return Stream(new ChatResponseUpdate { Contents = { new TextContent("The campaign does not exist.") } });
                }

                return Stream(new ChatResponseUpdate
                {
                    Contents = { new FunctionCallContent("call-1", "generate_image", new Dictionary<string, object?> { ["campaignId"] = "unknown" }) }
                });
            });
        var invoker = new Invoker();
        var pipeline = new DefaultToolCallPipeline(
            invoker,
            null,
            new DefaultAuthorizationService(),
            new InMemoryRunStepIdempotencyStore(),
            new DefaultToolOutputMaterializer(),
            RuntimeLimits.Default,
            preflights: [new CampaignPreflight(_ => false)]);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            toolInvoker: invoker,
            toolCallPipeline: pipeline,
            runStore: runStore,
            sessionStore: chatStore,
            messageStore: chatStore);

        var events = await runtime.RunAsync(
            new AgentRunRequest(agent.Id, "Make an image.") { TenantId = string.Empty, SessionId = Guid.NewGuid().ToString() }, Ct)
            .ToListAsync(Ct);

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.ApprovalRequested);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        var refusal = Assert.Single(events, e => e.Type == AgentRunEventType.ToolCallCompleted);
        var data = System.Text.Json.JsonSerializer.Serialize(refusal.Data);
        Assert.Contains("campaign_not_found", data, StringComparison.Ordinal);
        Assert.Contains("\"isError\":true", data, StringComparison.Ordinal);
        Assert.Equal("Campaign 'unknown' does not exist. Read the campaigns and use one of their ids.", modelSaw);
        Assert.Equal(0, invoker.Calls);
        Assert.Equal(AgentRunState.Completed, (await runStore.GetAsync(events[0].RunId, string.Empty, Ct))!.State);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(ChatResponseUpdate update)
    {
        yield return update;
        await Task.Yield();
    }
}
