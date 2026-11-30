using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>Creating a run checks the permission before it validates the body: a caller without <c>lari.runs.execute</c> gets 403, never a 400 or 413.</summary>
public sealed class RunsControllerPermissionOrderTests
{
    private static RunsController Create()
    {
        var controller = new RunsController(
            Mock.Of<IAgentRunOrchestrator>(), new InMemoryAgentRegistry([]), Mock.Of<ISystemSettingsStore>(), new InMemoryRunStore(),
            Mock.Of<IRunEventBus>(), Mock.Of<IAgentRunEventStore>(), new InMemoryChatStore(), Mock.Of<IRunCancellationStore>(),
            Mock.Of<Lari.AI.Runtime.Agents.Files.IAgentFileStore>(), Mock.Of<IAgentRuntime>(), NullLogger<RunsController>.Instance);
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "u1"), new Claim(LariClaimTypes.TenantId, "t1")], "test"));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } };
        return controller;
    }

    [Fact]
    public async Task AnEmptyRequestWithoutThePermission_Answers403Not400()
        => Assert.IsType<ForbidResult>(await Create().Create(new CreateRunRequest(null, null, "", null, null)));

    [Fact]
    public async Task AnOversizedRequestWithoutThePermission_Answers403Not413()
        => Assert.IsType<ForbidResult>(await Create().Create(new CreateRunRequest(null, null, new string('x', 5_000_000), null, null)));
}
