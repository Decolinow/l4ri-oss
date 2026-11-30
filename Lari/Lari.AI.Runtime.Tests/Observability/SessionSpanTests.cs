using System.Diagnostics;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Tests.Agents.Execution.Domain;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Observability;

/// <summary><c>lari.session.id</c> is on the run span and on the model-call span, from the session or else the workspace session; absent without one; never a metric label.</summary>
[Collection(RuntimeTelemetryCollection.Name)]
public sealed class SessionSpanTests
{
    private const string Tenant = "tenant-1";

    [Fact]
    public async Task ARunWithASession_TagsTheRunSpanAndTheModelCallSpan()
    {
        var session = Guid.CreateVersion7().ToString();

        var spans = await RunAsync(new AgentRunRequestShape(SessionId: session));

        Assert.Equal(session, Assert.Single(spans, s => s.OperationName == "AgentRun").GetTagItem("lari.session.id"));
        Assert.Equal(session, Assert.Single(spans, s => s.OperationName.StartsWith("chat ", StringComparison.Ordinal)).GetTagItem("lari.session.id"));
    }

    [Fact]
    public async Task ARunWithOnlyAWorkspaceSession_UsesIt()
    {
        var workspace = Guid.CreateVersion7().ToString();

        var spans = await RunAsync(new AgentRunRequestShape(WorkspaceSessionId: workspace));

        Assert.Equal(workspace, Assert.Single(spans, s => s.OperationName == "AgentRun").GetTagItem("lari.session.id"));
        Assert.Equal(workspace, Assert.Single(spans, s => s.OperationName.StartsWith("chat ", StringComparison.Ordinal)).GetTagItem("lari.session.id"));
    }

    [Fact]
    public async Task TheSessionWinsOverTheWorkspaceSession()
    {
        var session = Guid.CreateVersion7().ToString();

        var spans = await RunAsync(new AgentRunRequestShape(SessionId: session, WorkspaceSessionId: Guid.CreateVersion7().ToString()));

        Assert.Equal(session, Assert.Single(spans, s => s.OperationName == "AgentRun").GetTagItem("lari.session.id"));
    }

    [Fact]
    public async Task ARunWithoutASession_HasNoSessionTagOnEitherSpan()
    {
        var spans = await RunAsync(new AgentRunRequestShape());

        Assert.Null(Assert.Single(spans, s => s.OperationName == "AgentRun").GetTagItem("lari.session.id"));
        Assert.Null(Assert.Single(spans, s => s.OperationName.StartsWith("chat ", StringComparison.Ordinal)).GetTagItem("lari.session.id"));
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("", "", null)]
    [InlineData(" ", "w", "w")]
    [InlineData("s", "w", "s")]
    [InlineData(null, "w", "w")]
    public void ResolveSessionId_PrefersTheSessionAndIgnoresBlanks(string? session, string? workspace, string? expected)
        => Assert.Equal(expected, LariDiagnostics.ResolveSessionId(session, workspace));

    private sealed record AgentRunRequestShape(string? SessionId = null, string? WorkspaceSessionId = null);

    private static async Task<List<Activity>> RunAsync(AgentRunRequestShape shape)
    {
        var token = TestContext.Current.CancellationToken;
        var agentName = $"session-span-{Guid.NewGuid():N}";
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == LariDiagnostics.ServiceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                // Only the spans of this run: they carry the agent name.
                if (activity.GetTagItem("lari.agent.name")?.ToString() == agentName)
                {
                    lock (spans) spans.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        var agent = AgentDefinitions.CreateDefault(agentName, "Session spans") with { TenantId = Tenant };
        var chat = new Mock<IChatClient>();
        chat.Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => Stream(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new DefaultChatClientProvider(chat.Object));

        await foreach (var _ in runtime.RunAsync(
            new AgentRunRequest(agent.Id, "Start")
            {
                TenantId = Tenant,
                ExecutionMode = AgentRunExecutionMode.Model,
                SessionId = shape.SessionId,
                WorkspaceSessionId = shape.WorkspaceSessionId,
            },
            token))
        {
        }

        lock (spans) return [.. spans];
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(ChatResponse response)
    {
        var message = response.Messages.First();
        yield return new ChatResponseUpdate { Role = message.Role, Contents = message.Contents, FinishReason = response.FinishReason };
        await Task.Yield();
    }
}
