using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Agents.Execution.Domain;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Observability;

/// <summary>
/// The approval gate of a run counts <c>requested</c> when the call starts to wait and <c>approved</c> or <c>rejected</c> at the
/// decision, with the wait in <c>lari.approval.wait_duration</c>; the labels are only the outcome.
/// </summary>
[Collection(RuntimeTelemetryCollection.Name)]
public sealed class InlineApprovalMetricsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Instruments = ["lari.approval.requests", "lari.approval.wait_duration"];

    private static async IAsyncEnumerable<ChatResponseUpdate> ToolCall(string toolName, string callId)
    {
        yield return new ChatResponseUpdate { Contents = { new FunctionCallContent(callId, toolName) } };
        await Task.Yield();
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Text(string text)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent(text) } };
        await Task.Yield();
    }

    private static async Task<(InMemoryAgentRuntime Runtime, AgentRunId RunId)> PausedRunAsync()
    {
        var registry = new InMemoryAgentRegistry();
        var chatStore = new InMemoryChatStore();
        var agent = AgentDefinitions.CreateDefault("ApproverAgent", "Desc", "System Prompt") with
        {
            Tools = [new ToolDescriptor("SecretTool", "Does magic", []) { RequiresApproval = true }]
        };
        registry.Register(agent);
        var chat = new Mock<IChatClient>();
        chat.SetupSequence(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(ToolCall("SecretTool", "call-123"))
            .Returns(Text("Done."));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(chat.Object),
            runStore: new InMemoryRunStore(),
            sessionStore: chatStore,
            messageStore: chatStore);
        var request = new AgentRunRequest(agent.Id, "Use the secret tool.") { TenantId = string.Empty, SessionId = Guid.NewGuid().ToString() };
        var events = await runtime.RunAsync(request, cancellationToken: Ct).ToListAsync(Ct);
        Assert.Contains(events, e => e.Type == AgentRunEventType.ApprovalRequested);
        return (runtime, events[0].RunId);
    }

    [Fact]
    public async Task APausedRun_CountsRequested_AndAnApprovalCountsApprovedWithItsWait()
    {
        using var recorder = new MetricRecorder(Instruments);

        var (runtime, runId) = await PausedRunAsync();
        Assert.Equal(1, recorder.Count("lari.approval.requests", "outcome", "requested"));
        Assert.Empty(recorder.Of("lari.approval.wait_duration"));

        await runtime.ApproveToolAsync(runId, string.Empty, "call-123", decidedBy: "approver-1", cancellationToken: Ct);

        Assert.Equal(1, recorder.Count("lari.approval.requests", "outcome", "approved"));
        var wait = Assert.Single(recorder.Of("lari.approval.wait_duration"));
        Assert.Equal("approved", wait.Tags["outcome"]);
        Assert.InRange(wait.Value, 0, 60);
        recorder.AssertWithinVocabulary("lari.approval.requests", "outcome", "requested", "approved", "rejected", "expired");
        recorder.AssertWithinVocabulary("lari.approval.wait_duration", "outcome", "approved", "rejected", "expired");
    }

    [Fact]
    public async Task ARejection_CountsRejected_AndARepeatedDecisionIsNotCountedTwice()
    {
        using var recorder = new MetricRecorder(Instruments);
        var (runtime, runId) = await PausedRunAsync();

        await runtime.RejectToolAsync(runId, string.Empty, "call-123", "no", decidedBy: "approver-1", cancellationToken: Ct);
        await Assert.ThrowsAnyAsync<Exception>(() => runtime.RejectToolAsync(runId, string.Empty, "call-123", "no", decidedBy: "approver-1", cancellationToken: Ct));

        Assert.Equal(1, recorder.Count("lari.approval.requests", "outcome", "rejected"));
        Assert.Single(recorder.Of("lari.approval.wait_duration"));
    }
}
