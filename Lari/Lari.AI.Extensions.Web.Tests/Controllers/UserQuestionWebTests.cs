using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Api.Hubs;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>The routes and hub methods that answer a run's question, and the run start that allows or replaces one.</summary>
public sealed class UserQuestionWebTests
{
    private const string Tenant = "t1";
    private const string Owner = "u1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Answer_HandsTheAnswersToTheRuntime()
    {
        var runs = new InMemoryRunStore();
        var run = await WaitingRunAsync(runs);
        var runtime = new Mock<IAgentRuntime>();
        var request = JsonSerializer.Deserialize<UserQuestionAnswerRequest>(
            """{"answers":[{"selected":["A"]},{"other":"mine"}]}""", JsonSerializerOptions.Web)!;

        var result = await Controller(runtime.Object, runs).Answer(run.Value, "call-1", request);

        Assert.IsType<OkObjectResult>(result);
        runtime.Verify(r => r.AnswerUserQuestionAsync(
            run, Tenant, "call-1",
            It.Is<IReadOnlyList<UserQuestionAnswer>>(a => a.Count == 2 && a[0].Selected[0] == "A" && a[1].Selected.Count == 0 && a[1].Other == "mine"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Answer_MapsAnInvalidAnswerTo400_AndAQuestionThatIsNotPendingTo409()
    {
        var runs = new InMemoryRunStore();
        var run = await WaitingRunAsync(runs);
        var runtime = new Mock<IAgentRuntime>();
        runtime.Setup(r => r.AnswerUserQuestionAsync(run, Tenant, "call-1", It.IsAny<IReadOnlyList<UserQuestionAnswer>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UserQuestionAnswerException(["Question 'Format' needs an answer."]));
        runtime.Setup(r => r.DismissUserQuestionAsync(run, Tenant, "call-1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("not awaiting"));
        var controller = Controller(runtime.Object, runs);

        var invalid = await controller.Answer(run.Value, "call-1", new UserQuestionAnswerRequest(null));
        var late = await controller.Dismiss(run.Value, "call-1");

        var body = JsonSerializer.SerializeToElement(Assert.IsType<BadRequestObjectResult>(invalid).Value);
        Assert.Equal(1, body.GetProperty("errors").GetArrayLength());
        Assert.IsType<ConflictObjectResult>(late);
    }

    [Theory]
    [InlineData("u2", Tenant)]
    [InlineData(Owner, "t2")]
    public async Task OnlyTheOwnerOfTheRun_MayAnswerOrDismiss_EvenWithManageAll(string userId, string tenantId)
    {
        var runs = new InMemoryRunStore();
        var run = await WaitingRunAsync(runs);
        var runtime = new Mock<IAgentRuntime>(MockBehavior.Strict);
        var controller = Controller(runtime.Object, runs, userId, tenantId);
        var hub = Hub(runtime.Object, runs, userId, tenantId);

        Assert.IsType<NotFoundResult>(await controller.Answer(run.Value, "call-1", new UserQuestionAnswerRequest([])));
        Assert.IsType<NotFoundResult>(await controller.Dismiss(run.Value, "call-1"));
        await Assert.ThrowsAsync<HubException>(() => hub.DismissUserQuestion(run.Value.ToString("D"), "call-1"));
        await Assert.ThrowsAsync<HubException>(
            () => hub.AnswerUserQuestion(run.Value.ToString("D"), "call-1", [new UserQuestionAnswerInput(["A"], null)]));
    }

    [Fact]
    public async Task AnAnswerOnTheRootRunOrOnTheChildRun_ReachesTheDelegatedSpecialist()
    {
        var runs = new InMemoryRunStore();
        var child = await WaitingRunAsync(runs);
        var root = await WaitingRunAsync(runs, delegatedTo: child);
        var runtime = new Mock<IAgentRuntime>();

        await Controller(runtime.Object, runs).Dismiss(root.Value, "call-1");
        await Hub(runtime.Object, runs, Owner, Tenant).DismissUserQuestion(root.Value.ToString("D"), "call-1");
        await Controller(runtime.Object, runs).Dismiss(child.Value, "call-1");

        runtime.Verify(r => r.DismissUserQuestionAsync(child, Tenant, "call-1", It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewRun_AllowsQuestionsOnlyWhenTheClientSaysSo(bool allows)
    {
        var world = new World();

        var run = await world.CreateRunAsync(new CreateRunRequest(world.Agent.Id.Value, null, "hi", null, AllowsUserQuestions: allows));

        Assert.Equal(allows, run.AllowsUserQuestions);
    }

    [Fact]
    public async Task ANewMessageInTheSession_DismissesItsPendingQuestion()
    {
        var world = new World();
        var session = new ChatSession(Guid.CreateVersion7(), Tenant, DateTimeOffset.UtcNow, Owner);
        await world.Sessions.UpsertAsync(session, Ct);
        var pending = await WaitingRunAsync(world.Runs, session.Id.ToString());
        await WaitingRunAsync(world.Runs, Guid.NewGuid().ToString());

        await world.CreateRunAsync(new CreateRunRequest(world.Agent.Id.Value, null, "never mind", session.Id));

        world.Runtime.Verify(r => r.SupersedeUserQuestionAsync(pending, Tenant, It.IsAny<CancellationToken>()), Times.Once);
        world.Runtime.Verify(r => r.SupersedeUserQuestionAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static async Task<AgentRunId> WaitingRunAsync(InMemoryRunStore runs, string? sessionId = null, AgentRunId? delegatedTo = null)
    {
        var questions = new[] { new UserQuestion("Format", "Which?", false, [new("A", null), new("B", null)]) };
        var run = new AgentRun(
            AgentRunId.Create(), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()),
            AgentRunState.WaitingForInput, "input", Tenant, DateTimeOffset.UtcNow)
        {
            UserId = Owner,
            SessionId = sessionId,
            ToolCallCheckpoint = delegatedTo is null
                ? new ToolCallCheckpoint([new ToolCallCheckpointEntry("call-1", UserQuestionTool.Name, "{}")], [])
                {
                    UserQuestion = new PendingUserQuestion("call-1", questions, DateTimeOffset.UtcNow.AddHours(1))
                }
                : new ToolCallCheckpoint(
                    [new ToolCallCheckpointEntry("call-d", "delegate_to_x", "{}")], [],
                    WaitingForDelegation: new ToolCallDelegationWait("call-d", delegatedTo!))
        };
        await runs.CreateAsync(run, Ct);
        return run.Id;
    }

    private static ClaimsPrincipal Principal(string userId, string tenantId)
        => new(new ClaimsIdentity(
        [
            .. TestAccess.Administrator(),
            new Claim(ClaimTypes.NameIdentifier, userId),
            new Claim(LariClaimTypes.TenantId, tenantId)
        ], "test"));

    private static IAgentRunOrchestrator Orchestrator()
    {
        var orchestrator = new Mock<IAgentRunOrchestrator>();
        orchestrator.Setup(o => o.ProcessRunAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(AsyncEnumerable.Empty<AgentRunEvent>());
        return orchestrator.Object;
    }

    private static UserQuestionsController Controller(IAgentRuntime runtime, IRunStore runs, string userId = Owner, string tenantId = Tenant)
        => new(runtime, Orchestrator(), runs, Mock.Of<IRunEventBus>(), NullLogger<UserQuestionsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(userId, tenantId) } }
        };

    private static AgentRunHub Hub(IAgentRuntime runtime, IRunStore runs, string userId, string tenantId)
    {
        var context = new Mock<HubCallerContext>();
        context.Setup(c => c.User).Returns(Principal(userId, tenantId));
        context.Setup(c => c.ConnectionAborted).Returns(CancellationToken.None);
        return new AgentRunHub(
            runtime, Orchestrator(), Mock.Of<IRunEventBus>(), Mock.Of<IAgentRunEventStore>(), runs, NullLogger<AgentRunHub>.Instance)
        {
            Context = context.Object
        };
    }

    private sealed class World
    {
        public InMemoryRunStore Runs { get; } = new();
        public InMemoryChatStore Sessions { get; } = new();
        public Mock<IAgentRuntime> Runtime { get; } = new();
        public AgentDefinition Agent { get; } = AgentDefinitions.CreateDefault("native", "d") with { TenantId = Tenant };

        public async Task<AgentRun> CreateRunAsync(CreateRunRequest request)
        {
            var controller = new RunsController(
                Orchestrator(), new InMemoryAgentRegistry([Agent]), Mock.Of<ISystemSettingsStore>(), Runs, Mock.Of<IRunEventBus>(),
                Mock.Of<IAgentRunEventStore>(), Sessions, Mock.Of<IRunCancellationStore>(), Mock.Of<IAgentFileStore>(), Runtime.Object,
                NullLogger<RunsController>.Instance, new CliAttachmentPolicy(new CliAgentOptions()));
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(Owner, Tenant) } };

            var ok = Assert.IsType<OkObjectResult>(await controller.Create(request));
            var runId = (Guid)ok.Value!.GetType().GetProperty("RunId")!.GetValue(ok.Value)!;
            return (await Runs.GetAsync(new AgentRunId(runId), Tenant, Ct))!;
        }
    }
}
