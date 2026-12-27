using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// Long scripted tool loop used to (a) pin the exact messages sent to the
/// model across turns, so context-budget optimizations cannot change what the
/// model receives, and (b) measure the token-estimation work of the model loop.
/// </summary>
public sealed class ModelLoopTokenBudgetTests
{
    private const int ScriptedToolTurns = 200;

    // Golden digests of every request the scripted model receives (messages and
    // the runtime events, in order). Recaptured when ToolCallRequested began naming
    // its tools in the trace; they must not change from per-message token caching.
    // The compacted digest was recaptured three times: when the newest tool round stopped being dropped whole under a
    // budget, when compaction summaries stopped piling up (the loop it pins used to send the model one summary per pass
    // and no recent round at all), and when the summary became a user message and a pass began to compact to a lower
    // target than its trigger, and when the extractive summary began to say how many messages it replaced and to keep more excerpts.
    // Both were recaptured when a single requested tool began to be traced as "1 tool call", and again when a model call whose
    // provider reports no usage (this scripted model) began to produce a usage event with an estimate of its tokens.
    private const string WithinBudgetDigest = "BFACB26C536145E70FA787546B41F15514C69515E00236A94814E6631C596014";
    private const string CompactedDigest = "A3454E5FBF3971EB0C02506E1299D9850D801E24DE1737F099DFAC26E81C7B99";

    [Fact]
    public async Task ModelLoop_LongToolLoopWithinBudget_SendsIdenticalMessagesToModel()
    {
        var run = await RunScriptedLoopAsync(new RuntimeContextOptions { MaxInputTokens = 200_000 });

        Assert.Equal(ScriptedToolTurns + 1, run.ModelCalls);
        Assert.Equal(0, run.CompactionEvents);
        Assert.Equal(WithinBudgetDigest, run.Digest);
    }

    [Fact]
    public async Task ModelLoop_LongToolLoopThatExceedsBudget_SendsIdenticalMessagesToModel()
    {
        var run = await RunScriptedLoopAsync(new RuntimeContextOptions
        {
            MaxInputTokens = 3_000,
            ReservedOutputTokens = 500
        });

        Assert.Equal(ScriptedToolTurns + 1, run.ModelCalls);
        Assert.True(run.CompactionEvents > 0, "The scenario must exercise context compaction.");
        Assert.Equal(CompactedDigest, run.Digest);
    }

    [Fact]
    public async Task ModelLoop_CompactionReceivesTheRunsTenant()
    {
        // Summaries call a tenant's own model client, so the compactor must be told which tenant the run belongs to.
        var run = await RunScriptedLoopAsync(
            new RuntimeContextOptions { MaxInputTokens = 3_000, ReservedOutputTokens = 500 },
            recordTranscript: false,
            tenantId: "tenant-compaction");

        Assert.True(run.CompactCalls > 0, "The scenario must exercise context compaction.");
        Assert.Equal("tenant-compaction", run.CompactionTenantId);
    }

    [Fact]
    public async Task ModelLoop_LongToolLoop_MeasuresTokenEstimationWork()
    {
        var withinBudget = await MeasureAsync(new RuntimeContextOptions { MaxInputTokens = 200_000 });
        var compacted = await MeasureAsync(new RuntimeContextOptions { MaxInputTokens = 3_000, ReservedOutputTokens = 500 });

        Console.WriteLine(
            $"[PF-06] within-budget: turns={withinBudget.ModelCalls} elapsedMs={withinBudget.Elapsed.TotalMilliseconds:F1} " +
            $"tokenCountCalls={withinBudget.TokenCountCalls} tokenCountedMessages={withinBudget.TokenCountedMessages} compactCalls={withinBudget.CompactCalls}");
        Console.WriteLine(
            $"[PF-06] compacted:    turns={compacted.ModelCalls} elapsedMs={compacted.Elapsed.TotalMilliseconds:F1} " +
            $"tokenCountCalls={compacted.TokenCountCalls} tokenCountedMessages={compacted.TokenCountedMessages} compactCalls={compacted.CompactCalls}");

        Assert.Equal(ScriptedToolTurns + 1, withinBudget.ModelCalls);
        Assert.Equal(ScriptedToolTurns + 1, compacted.ModelCalls);
    }

    private static async Task<LoopMeasurement> MeasureAsync(RuntimeContextOptions options)
    {
        // Warm up JIT and caches once so the timed run is not dominated by startup.
        await RunScriptedLoopAsync(options, recordTranscript: false);
        return await RunScriptedLoopAsync(options, recordTranscript: false);
    }

    private static async Task<LoopMeasurement> RunScriptedLoopAsync(
        RuntimeContextOptions options,
        bool recordTranscript = true,
        string? tenantId = null)
    {
        var transcript = new StringBuilder();
        var modelCalls = 0;

        var agent = AgentDefinitions.CreateDefault("Looper", "Runs a long lookup loop.", "You are a lookup agent.") with
        {
            Tools = [new ToolDescriptor("Lookup", "Looks a value up.", [])]
        };
        var registry = new InMemoryAgentRegistry();
        registry.Register(agent);

        var chatClient = new Mock<IChatClient>();
        chatClient
            .Setup(client => client.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions? _, CancellationToken _) =>
            {
                modelCalls++;
                if (recordTranscript)
                {
                    AppendMessages(transcript, messages);
                }

                return modelCalls <= ScriptedToolTurns
                    ? ToolCallStream($"lookup-{modelCalls}")
                    : TextStream("All lookups finished.");
            });

        var toolInvoker = new Mock<IToolInvoker>();
        toolInvoker
            .Setup(invoker => invoker.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .Returns((ToolInvocationContext context, CancellationToken _) =>
                ValueTask.FromResult(new ToolInvocationResult(
                    context.ToolUseId,
                    $"Lookup {context.ToolUseId}: {new string((char)('a' + (context.ToolUseId.Length % 26)), 300)}")));

        var compactor = new CountingCompactor();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(chatClient.Object),
            toolInvoker: toolInvoker.Object,
            runStore: new InMemoryRunStore(),
            runtimeLimits: RuntimeLimits.Default with { MaxIterations = ScriptedToolTurns + 10, MaxToolCalls = ScriptedToolTurns + 10 },
            contextOptions: options,
            contextCompactor: compactor);

        var stopwatch = Stopwatch.StartNew();
        var request = new AgentRunRequest(agent.Id, "Look up the next value until the list is exhausted.")
        {
            TenantId = tenantId ?? string.Empty
        };
        var events = await runtime.RunAsync(request, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        stopwatch.Stop();

        foreach (var evt in events)
        {
            transcript.Append(evt.Type).Append('|').Append(evt.Message).Append('\n');
        }

        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(transcript.ToString())));
        return new LoopMeasurement(
            modelCalls,
            events.Count(evt => evt.Type == AgentRunEventType.ContextCompacted),
            compactor.Calls,
            stopwatch.Elapsed,
            runtime.TokenCountCalls,
            runtime.TokenCountedMessages,
            digest,
            compactor.LastTenantId);
    }

    private static void AppendMessages(StringBuilder transcript, IEnumerable<ChatMessage> messages)
    {
        transcript.Append("request\n");
        foreach (var message in messages)
        {
            transcript.Append(message.Role.Value).Append('|');
            foreach (var content in message.Contents)
            {
                transcript.Append(content switch
                {
                    TextContent text => $"text:{text.Text}",
                    TextReasoningContent reasoning => $"reasoning:{reasoning.Text}",
                    FunctionCallContent call => $"call:{call.CallId}:{call.Name}:{JsonSerializer.Serialize(call.Arguments)}",
                    FunctionResultContent result => $"result:{result.CallId}:{result.Result}",
                    _ => content.GetType().Name
                });
                transcript.Append('\u001f');
            }

            transcript.Append('\n');
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToolCallStream(string callId)
    {
        yield return new ChatResponseUpdate
        {
            Contents = { new FunctionCallContent(callId, "Lookup", new Dictionary<string, object?> { ["key"] = callId }) }
        };
        await Task.Yield();
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> TextStream(string text)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent(text) } };
        await Task.Yield();
    }

    private sealed record LoopMeasurement(
        int ModelCalls,
        int CompactionEvents,
        int CompactCalls,
        TimeSpan Elapsed,
        long TokenCountCalls,
        long TokenCountedMessages,
        string Digest,
        string? CompactionTenantId);

    private sealed class CountingCompactor : IContextCompactor
    {
        private readonly IContextCompactor _inner = new ExtractiveContextCompactor();

        public int Calls { get; private set; }

        public string? LastTenantId { get; private set; }

        public async ValueTask<IReadOnlyList<ChatMessage>> CompactAsync(
            IReadOnlyList<ChatMessage> messages,
            int maxTokens,
            RuntimeContextBudget budget,
            ITokenCounter tokenCounter,
            string? tenantId,
            CancellationToken cancellationToken)
        {
            Calls++;
            LastTenantId = tenantId;
            return await _inner.CompactAsync(messages, maxTokens, budget, tokenCounter, tenantId, cancellationToken);
        }
    }
}
