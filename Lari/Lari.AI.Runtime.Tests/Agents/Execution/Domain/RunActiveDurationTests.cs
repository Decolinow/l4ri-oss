using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>The duration limit of a run counts its active time across pauses; the time waiting for a person is not counted.</summary>
public sealed class RunActiveDurationTests
{
    [Fact]
    public async Task APausedRun_KeepsItsActiveTime_AndAddsTheNextLegToIt()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = new Scenario(legs: [TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(3)], pauses: 2);

        var runId = (await scenario.Runtime.RunAsync(scenario.Request, ct).ToListAsync(ct))[0].RunId;
        Assert.Equal(TimeSpan.FromMinutes(4), await scenario.ActiveDurationAsync(runId));

        scenario.Clock.Advance(TimeSpan.FromHours(2));
        await scenario.Runtime.ApproveToolAsync(runId, string.Empty, "call-1", decidedBy: "approver-1", cancellationToken: ct);
        await scenario.Runtime.ResumeAsync(runId, string.Empty, ct).ToListAsync(ct);

        Assert.Equal(TimeSpan.FromMinutes(7), await scenario.ActiveDurationAsync(runId));
    }

    [Fact]
    public async Task AResumedRun_WhoseActiveTimeReachedTheLimit_TimesOut()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = new Scenario(legs: [TimeSpan.FromMinutes(11)], pauses: 1);
        var runId = (await scenario.Runtime.RunAsync(scenario.Request, ct).ToListAsync(ct))[0].RunId;
        await scenario.Runtime.ApproveToolAsync(runId, string.Empty, "call-1", decidedBy: "approver-1", cancellationToken: ct);

        await scenario.Runtime.ResumeAsync(runId, string.Empty, ct).ToListAsync(ct);

        var run = await scenario.Store.GetAsync(runId, string.Empty, ct);
        Assert.Equal(AgentRunState.TimedOut, run!.State);
    }

    private sealed class Scenario
    {
        public Scenario(TimeSpan[] legs, int pauses)
        {
            var agent = AgentDefinitions.CreateDefault("Agent", "Desc", "System") with
            {
                Tools = [new ToolDescriptor("SecretTool", "Reads a secret.", []) { RequiresApproval = true }]
            };
            var calls = 0;
            var client = new Mock<IChatClient>();
            client.Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    var call = ++calls;
                    if (call <= legs.Length)
                    {
                        Clock.Advance(legs[call - 1]);
                    }

                    return AnswerAsync(call <= pauses ? new FunctionCallContent($"call-{call}", "SecretTool") : new TextContent("done"));
                });
            var invoker = new Mock<IToolInvoker>();
            invoker.Setup(i => i.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
                .Returns((ToolInvocationContext context, CancellationToken _) => ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "value")));
            var chatStore = new InMemoryChatStore();
            Runtime = new InMemoryAgentRuntime(
                agentRegistry: new InMemoryAgentRegistry([agent]),
                chatClientProvider: new DefaultChatClientProvider(client.Object),
                toolInvoker: invoker.Object,
                runStore: Store,
                sessionStore: chatStore,
                messageStore: chatStore,
                runtimeLimits: RuntimeLimits.Default with { MaxExecutionDuration = TimeSpan.FromMinutes(10) },
                timeProvider: Clock);
            Request = new AgentRunRequest(agent.Id, "go") { TenantId = string.Empty };
        }

        public SteppedClock Clock { get; } = new();
        public InMemoryRunStore Store { get; } = new();
        public InMemoryAgentRuntime Runtime { get; }
        public AgentRunRequest Request { get; }

        public async Task<TimeSpan?> ActiveDurationAsync(AgentRunId runId)
            => (await Store.GetAsync(runId, string.Empty, TestContext.Current.CancellationToken))!.ToolCallCheckpoint!.ActiveDuration;

        private static async IAsyncEnumerable<ChatResponseUpdate> AnswerAsync(AIContent content)
        {
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = { content } };
            await Task.Yield();
        }
    }

    private sealed class SteppedClock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UtcNow.Ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => new(Volatile.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }
}
