using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Authorization;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Agents.Execution.Faults;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

public sealed class MemoryOfAFailedRunTests
{
    /// <summary>A memory is written when the tool runs, without an approval, and it is not undone when the run fails afterwards.</summary>
    [Fact]
    public async Task AMemorySavedBeforeTheRunFailsIsKept()
    {
        var ct = TestContext.Current.CancellationToken;
        var memories = new CompositeMemoryService(
            [new InMemoryFullTextMemoryBackend()], auditStore: new InMemoryMemoryAuditStore());
        var runs = new InMemoryRunStore();
        var chat = new InMemoryChatStore();
        var tools = new InMemoryToolRegistry();
        await tools.RegisterAsync(new MemoryTools(memories, runs), cancellationToken: ct);
        var agent = AgentDefinitions.CreateDefault(
            "Agent", "d", systemPrompt: "Use tools.", tools: (await tools.ListAsync(new ToolQuery(), ct)).ToList());
        var agents = new InMemoryAgentRegistry();
        agents.Register(agent);
        var client = new ScriptedChatClient(
        [
            ScriptedTurn.Calls(("save_memory", "c1", new Dictionary<string, object?> { ["content"] = "likes tea", ["reason"] = "asked" })),
            ScriptedTurn.ThrowAfter(0, new InvalidOperationException("model down"))
        ]);
        var authorization = new Mock<ILariAuthorizationService>();
        authorization
            .Setup(a => a.AuthorizeToolAsync(It.IsAny<ToolDescriptor>(), It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ToolAuthorizationDecision.Allowed());
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agents,
            chatClientProvider: new DefaultChatClientProvider(client),
            toolRegistry: tools,
            runStore: runs,
            sessionStore: chat,
            messageStore: chat,
            authorizationService: authorization.Object);
        var request = new AgentRunRequest(agent.Id, "Remember that I like tea.")
        {
            TenantId = "t", UserId = "u", SessionId = Guid.NewGuid().ToString(), RunId = Guid.NewGuid()
        };

        var events = await runtime.RunAsync(request, ct).ToListAsync(ct);

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.ApprovalRequested);
        Assert.Equal("likes tea", Assert.Single(await memories.ListByUserAsync("t", "u", cancellationToken: ct)).Detail);
    }
}
