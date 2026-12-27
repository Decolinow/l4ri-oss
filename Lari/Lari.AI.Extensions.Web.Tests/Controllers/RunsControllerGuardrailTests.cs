using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Guardrails;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>An enforced input guardrail decides before the request writes anything.</summary>
public sealed class RunsControllerGuardrailTests
{
    [Fact]
    public async Task ABlockedMessage_IsRefusedAndLeavesNoSessionAndNoRun()
    {
        var (controller, chat, runs, agentId) = Create();

        var result = await controller.Create(new CreateRunRequest(agentId, null, "the forbidden plan", null, null));

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(await chat.ListAsync("t1", "u1", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await runs.ListByStateAsync("t1", Core.Runs.Domain.AgentRunState.Created, "u1", 10, 0, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ARedactedMessage_IsOnlyEverStoredRedacted()
    {
        var (controller, chat, runs, agentId) = Create();

        var ok = Assert.IsType<OkObjectResult>(await controller.Create(new CreateRunRequest(agentId, null, "mail ana@example.com", null, null)));

        var session = Assert.Single(await chat.ListAsync("t1", "u1", cancellationToken: TestContext.Current.CancellationToken));
        // By id, not by state: the dispatch that follows the answer moves the run on, in the background.
        var runId = (Guid)ok.Value!.GetType().GetProperty("RunId")!.GetValue(ok.Value)!;
        var run = (await runs.GetAsync(new Core.Runs.Domain.AgentRunId(runId), "t1", TestContext.Current.CancellationToken))!;
        Assert.Equal("mail [redacted:pii.email]", run.Input);
        Assert.Equal("mail [redacted:pii.email]", run.InputPreview);
        Assert.DoesNotContain("ana@", session.Title, StringComparison.Ordinal);
    }

    private static (RunsController, InMemoryChatStore, InMemoryRunStore, Guid) Create()
    {
        var agent = AgentDefinitions.CreateDefault("native", "d") with { TenantId = "t1" };
        var policies = new Mock<IGuardrailPolicyProvider>();
        policies.Setup(p => p.GetPolicyAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GuardrailPolicy { Mode = GuardrailMode.Enforce, DenyTerms = ["forbidden"] });
        var chat = new InMemoryChatStore();
        var runs = new InMemoryRunStore();
        var controller = new RunsController(
            Mock.Of<IAgentRunOrchestrator>(), new InMemoryAgentRegistry([agent]), Mock.Of<ISystemSettingsStore>(), runs,
            Mock.Of<IRunEventBus>(), Mock.Of<IAgentRunEventStore>(), chat, Mock.Of<IRunCancellationStore>(),
            Mock.Of<Lari.AI.Runtime.Agents.Files.IAgentFileStore>(), Mock.Of<IAgentRuntime>(), NullLogger<RunsController>.Instance,
            guardrails: new DefaultGuardrailEvaluator(policies.Object));
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [.. TestAccess.Administrator(), new Claim(ClaimTypes.NameIdentifier, "u1"), new Claim(LariClaimTypes.TenantId, "t1")], "test"));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } };
        return (controller, chat, runs, agent.Id.Value);
    }
}
