using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// a tool decision is accepted only through the durable checkpoint, and a privileged call
/// cannot be approved by the user who requested the run.
/// </summary>
public sealed class ToolDecisionAuthorityTests
{
    [Fact]
    public async Task ApproveToolAsync_ForPrivilegedCallByTheRequester_IsRefusedAndTheCallStaysPaused()
    {
        var ct = TestContext.Current.CancellationToken;
        var (runtime, runId, store) = await PauseOnPrivilegedToolAsync(ct);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => runtime.ApproveToolAsync(runId, string.Empty, "call-priv", decidedBy: "requester-1", cancellationToken: ct));

        Assert.Contains("requested the run", refused.Message, StringComparison.Ordinal);
        var run = await store.GetAsync(runId, string.Empty, ct);
        Assert.Equal(AgentRunState.WaitingForApproval, run!.State);
    }

    [Fact]
    public async Task ApproveToolAsync_ForARegistryPrivilegedToolByTheRequester_IsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var (runtime, runId, _) = await PauseOnRegistryPrivilegedToolAsync(ct);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => runtime.ApproveToolAsync(runId, string.Empty, "call-priv", decidedBy: "requester-1", cancellationToken: ct));

        Assert.Contains("requested the run", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApproveToolAsync_ForPrivilegedCallByAnotherUser_IsAccepted()
    {
        var ct = TestContext.Current.CancellationToken;
        var (runtime, runId, store) = await PauseOnPrivilegedToolAsync(ct);

        await runtime.ApproveToolAsync(runId, string.Empty, "call-priv", decidedBy: "approver-2", cancellationToken: ct);

        var run = await store.GetAsync(runId, string.Empty, ct);
        Assert.Equal("approver-2", run!.ToolCallCheckpoint!.ApprovalDecidedBy);
    }

    [Fact]
    public async Task ApproveToolAsync_WithoutAnApprover_IsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var (runtime, runId, store) = await PauseOnPrivilegedToolAsync(ct);

        await Assert.ThrowsAsync<ArgumentException>(
            () => runtime.ApproveToolAsync(runId, string.Empty, "call-priv", decidedBy: null, cancellationToken: ct));
    }

    [Fact]
    public async Task ApproveToolAsync_ForARunWithNoCheckpoint_IsRefusedAndNotKeptInProcess()
    {
        var ct = TestContext.Current.CancellationToken;
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("Plain", "Desc", "System Prompt");
        registry.Register(agent);
        var mock = new Mock<IChatClient>();
        mock.Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => TextAsync("done"));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mock.Object),
            runStore: new InMemoryRunStore());
        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "hello") { TenantId = string.Empty }, cancellationToken: ct)
            .ToListAsync(ct);
        var runId = events[0].RunId;

        // The run completed without pausing, so there is no call to decide. The decision must not be kept.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => runtime.ApproveToolAsync(runId, string.Empty, "call-x", decidedBy: "approver-2", cancellationToken: ct));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => runtime.RejectToolAsync(runId, "call-x", "no", decidedBy: "approver-2", cancellationToken: ct));
    }

    private static async Task<(InMemoryAgentRuntime Runtime, AgentRunId RunId, InMemoryRunStore Store)> PauseOnPrivilegedToolAsync(CancellationToken ct)
    {
        var store = new InMemoryRunStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("PrivilegedAgent", "Desc", "System Prompt") with
        {
            Tools = new List<ToolDescriptor>
            {
                new ToolDescriptor("CardBlock", "Blocks a card", []) { Risk = ToolRisk.Privileged }
            }
        };
        registry.Register(agent);

        var mock = new Mock<IChatClient>();
        mock.Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => CallAsync("CardBlock", "call-priv"));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mock.Object),
            runStore: store);

        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "block it") { TenantId = string.Empty, UserId = "requester-1" },
                cancellationToken: ct)
            .ToListAsync(ct);
        return (runtime, events[0].RunId, store);
    }

    /// <summary>
    /// The agent's saved descriptor carries no risk; the live registry says the same tool is privileged.
    /// </summary>
    private static async Task<(InMemoryAgentRuntime Runtime, AgentRunId RunId, InMemoryRunStore Store)> PauseOnRegistryPrivilegedToolAsync(CancellationToken ct)
    {
        var store = new InMemoryRunStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("PrivilegedAgent", "Desc", "System Prompt") with
        {
            Tools = new List<ToolDescriptor>
            {
                new ToolDescriptor("CardBlock", "Blocks a card", [])
            }
        };
        registry.Register(agent);

        var live = new ToolDescriptor("CardBlock", "Blocks a card", []) { Risk = ToolRisk.Privileged };
        var toolRegistry = new Mock<IToolRegistry>();
        toolRegistry
            .Setup(r => r.GetDescriptorAsync("CardBlock", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult<ToolDescriptor?>(live));
        toolRegistry
            .Setup(r => r.GetDescriptorAsync("CardBlock", It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult<ToolDescriptor?>(live));

        var mock = new Mock<IChatClient>();
        mock.Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => CallAsync("CardBlock", "call-priv"));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mock.Object),
            runStore: store,
            toolRegistry: toolRegistry.Object);

        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "block it") { TenantId = string.Empty, UserId = "requester-1" },
                cancellationToken: ct)
            .ToListAsync(ct);
        return (runtime, events[0].RunId, store);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> CallAsync(string name, string callId)
    {
        yield return new ChatResponseUpdate { Contents = { new FunctionCallContent(callId, name) } };
        await Task.Yield();
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> TextAsync(string text)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent(text) } };
        await Task.Yield();
    }
}
