using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Agents.Execution.Faults;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// A run that reaches a limit (iterations, tool calls, a tree-wide count or the cost ceiling) makes one closing model call
/// without tools and ends with that summary, never with an empty reply. The model in these tests never stops asking for tools.
/// </summary>
public sealed class RunLimitsClosingSummaryTests
{
    private const string ClosingNotice = "System notice: ";

    private sealed class Rig
    {
        public Rig(
            IEnumerable<ScriptedTurn> turns,
            RuntimeLimits? limits = null,
            Func<AgentDefinition, AgentDefinition>? shapeAgent = null,
            ToolInvocationResult? toolResult = null,
            IRuntimeNoticeLocalizer? noticeLocalizer = null,
            decimal? visionCostPerCall = null,
            Lari.AI.Core.Identity.Ports.IUserPreferencesStore? userPreferences = null)
        {
            var agent = AgentDefinitions.CreateDefault("Worker", "Does work.", "You work.") with
            {
                Tools =
                [
                    new ToolDescriptor("create_record", "Creates a record.", []) { Risk = ToolRisk.Write },
                    new ToolDescriptor("read_record", "Reads a record.", []),
                    new ToolDescriptor("job_status", "Status of a job.", []) { IsPolling = true },
                    new ToolDescriptor("generate_image", "Paid image.", []) { IsPaid = true }
                ]
            };
            Agent = shapeAgent?.Invoke(agent) ?? agent;
            Client = new ScriptedChatClient(turns);
            Invoker = new RecordingInvoker(toolResult, visionCostPerCall);
            ChatStore = new InMemoryChatStore();
            RunStore = new InMemoryRunStore();
            Runtime = new InMemoryAgentRuntime(
                agentRegistry: new InMemoryAgentRegistry([Agent]),
                chatClientProvider: new DefaultChatClientProvider(Client),
                toolInvoker: Invoker,
                runStore: RunStore,
                sessionStore: ChatStore,
                messageStore: ChatStore,
                runtimeLimits: limits,
                noticeLocalizer: noticeLocalizer,
                userPreferences: userPreferences);
        }

        public AgentDefinition Agent { get; }

        public ScriptedChatClient Client { get; }

        public RecordingInvoker Invoker { get; }

        public InMemoryChatStore ChatStore { get; }

        public InMemoryRunStore RunStore { get; }

        public InMemoryAgentRuntime Runtime { get; }

        public Guid SessionId { get; } = Guid.NewGuid();

        public async Task<List<AgentRunEvent>> RunAsync(string? brandId = null, string? channelId = null)
            => await Runtime.RunAsync(
                new AgentRunRequest(Agent.Id, "Do the work.")
                {
                    TenantId = string.Empty,
                    SessionId = SessionId.ToString(),
                    BrandId = brandId,
                    ChannelId = channelId
                },
                TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
    }

    private sealed class RecordingInvoker(ToolInvocationResult? fixedResult = null, decimal? visionCostPerCall = null) : IToolInvoker
    {
        public List<ToolInvocationContext> Calls { get; } = [];

        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
        {
            Calls.Add(context);
            if (visionCostPerCall is { } visionCost)
            {
                // What the image analysis service does inside a tool: report the provider call, not return it in the result.
                ToolModelSpend.Report(new ToolModelCall("vision", "gemini", "flash-lite", new TokenUsage(900, 40), visionCost, 800));
            }

            var result = fixedResult is null
                ? new ToolInvocationResult(context.ToolUseId, $"done {context.ToolName}")
                : fixedResult with { ToolUseId = context.ToolUseId };
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>The model keeps asking for a tool, turn after turn.</summary>
    private static IEnumerable<ScriptedTurn> EndlessTools(string tool = "create_record", int turns = 40)
        => Enumerable.Range(0, turns).Select(i => ScriptedTurn.Calls((tool, $"call-{i}", new Dictionary<string, object?> { ["n"] = i })));

    /// <summary>Tool rounds of the endless model, then the closing turn.</summary>
    private static IEnumerable<ScriptedTurn> ToolRoundsThen(int rounds, ScriptedTurn closing, string tool = "create_record")
        => EndlessTools(tool, rounds).Append(closing).Concat(EndlessTools(tool, 10));

    private static string FinalFailure(IEnumerable<AgentRunEvent> events)
    {
        var failed = Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        return failed.Message;
    }

    private static string? Reason(AgentRunEvent failed)
        => System.Text.Json.JsonSerializer.SerializeToElement(failed.Data).GetProperty("reason").GetString();

    private static string OutputOf(IEnumerable<AgentRunEvent> events)
        => string.Concat(events.Where(e => e.Type == AgentRunEventType.OutputDeltaProduced).Select(e => e.Message));

    [Fact]
    public async Task AToolAtItsOwnLimit_IsRefusedAndTheRunGoesOn()
    {
        var rig = new Rig(
            ToolRoundsThen(3, ScriptedTurn.Text("Two records were created.")),
            shapeAgent: agent => agent with { ToolLimits = [new() { ToolName = "create_record", MaxCalls = 2 }] });

        var events = await rig.RunAsync();

        Assert.Equal(2, rig.Invoker.Calls.Count);
        Assert.Single(events, e => e.Type == AgentRunEventType.RunCompleted);
    }

    [Theory]
    [InlineData(10, AgentRunState.Completed)]
    [InlineData(AgentDefinition.MinTaskBudgetTokens, AgentRunState.Capped)]
    public async Task TaskBudget_IsSentToTheModelAndARunThatUsedItUpEndsCapped(int outputTokens, AgentRunState expected)
    {
        var rig = new Rig(
            [ScriptedTurn.Text("Partial result; stopped before the third record.").WithUsage(100, outputTokens)],
            shapeAgent: agent => agent with { TaskBudgetTokens = AgentDefinition.MinTaskBudgetTokens });

        var events = await rig.RunAsync();

        var completed = Assert.Single(events, e => e.Type == AgentRunEventType.RunCompleted);
        var run = await rig.RunStore.GetAsync(completed.RunId, string.Empty, TestContext.Current.CancellationToken);
        Assert.Equal(expected, run!.State);
        var properties = rig.Client.Options[0]!.AdditionalProperties!;
        Assert.Equal(AgentDefinition.MinTaskBudgetTokens, properties[Lari.AI.Core.Providers.Domain.ChatRequestOptions.TaskBudgetTokens]);
        // Nothing was compacted, so the provider counts the spend itself.
        Assert.False(properties.ContainsKey(Lari.AI.Core.Providers.Domain.ChatRequestOptions.TaskBudgetRemaining));
    }

    [Fact]
    public void TaskBudget_BelowTheProviderMinimum_IsRejected()
        => Assert.Throws<ArgumentOutOfRangeException>(() => AgentDefinitions.CreateDefault("Worker", "Does work.", "You work.") with { TaskBudgetTokens = 1_000 });

    [Fact]
    public async Task IterationLimit_WithANoticeLocalizer_TheFailureMessageIsTheHostTextAndTheReasonCodeIsUnchanged()
    {
        var localizer = new CodeLocalizer();
        var rig = new Rig(
            ToolRoundsThen(2, ScriptedTurn.Text("Feito.")),
            new RuntimeLimits(MaxIterations: 2),
            noticeLocalizer: localizer);

        var events = await rig.RunAsync();

        var failed = Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Equal("Execucao parada: limite de iteracoes (2).", failed.Message);
        Assert.Equal("iteration_limit", Reason(failed));
        Assert.StartsWith(ClosingNotice + "Execucao parada: limite de iteracoes (2).", rig.Client.Requests[2][^1].Text);
        Assert.Equal(RuntimeNoticeCodes.IterationLimit, Assert.Single(localizer.Codes));
    }

    private sealed class LanguagePreferences(string? language) : Lari.AI.Core.Identity.Ports.IUserPreferencesStore
    {
        public ValueTask<Lari.AI.Core.Identity.Domain.UserPreferences?> GetAsync(
            string tenantId, string userId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(language is null
                ? null
                : new Lari.AI.Core.Identity.Domain.UserPreferences(
                    tenantId, userId, new Dictionary<string, string> { ["language"] = language }, DateTimeOffset.UnixEpoch));

        public ValueTask<Lari.AI.Core.Identity.Domain.UserPreferences> UpsertAsync(
            Lari.AI.Core.Identity.Domain.UserPreferences preferences, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(preferences);
    }

    [Theory]
    [InlineData(null, "Execução interrompida: o limite de iterações (2) foi atingido.")]
    [InlineData("pt-BR", "Execução interrompida: o limite de iterações (2) foi atingido.")]
    [InlineData("en-US", "Run stopped: iteration limit (2) reached.")]
    public async Task IterationLimit_WithoutALocalizer_IsWrittenInTheLanguageOfTheUser(string? language, string expected)
    {
        var rig = new Rig(
            ToolRoundsThen(2, ScriptedTurn.Text("Done.")),
            new RuntimeLimits(MaxIterations: 2),
            userPreferences: new LanguagePreferences(language));

        var events = await rig.RunAsync();

        Assert.Equal(expected, FinalFailure(events));
    }

    [Fact]
    public async Task ARepeatedToolCall_IsWarnedOnTheSecondTime_AndEndsTheRunOnTheThird()
    {
        var same = () => new Dictionary<string, object?> { ["id"] = "1" };
        var rig = new Rig(
            [
                ScriptedTurn.Calls(("read_record", "c0", same())),
                ScriptedTurn.Calls(("read_record", "c1", same())),
                ScriptedTurn.Calls(("read_record", "c2", same())),
                ScriptedTurn.Text("I could not make progress with read_record."),
            ]);

        var events = await rig.RunAsync();

        var failed = Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Equal("repeated_tool_call", Reason(failed));
        Assert.Equal(2, rig.Invoker.Calls.Count);
        var warned = Assert.Single(events, e => e.Type == AgentRunEventType.ToolCallCompleted && e.Message.Contains("c1"));
        Assert.Contains("try another approach", System.Text.Json.JsonSerializer.Serialize(warned.Data));
        Assert.Contains("I could not make progress", OutputOf(events));
    }

    [Fact]
    public async Task APollingTool_IsNotStoppedForIdenticalCallsInARow()
    {
        var same = () => new Dictionary<string, object?> { ["job"] = "j1" };
        var rig = new Rig(
            [
                ScriptedTurn.Calls(("job_status", "c0", same())),
                ScriptedTurn.Calls(("job_status", "c1", same())),
                ScriptedTurn.Calls(("job_status", "c2", same())),
                ScriptedTurn.Calls(("job_status", "c3", same())),
                ScriptedTurn.Calls(("job_status", "c4", same())),
                ScriptedTurn.Text("The job finished."),
            ]);

        var events = await rig.RunAsync();

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Equal(5, rig.Invoker.Calls.Count);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.ToolCallCompleted && e.Message.Contains("c1")
            && System.Text.Json.JsonSerializer.Serialize(e.Data).Contains("try another approach"));
    }

    [Fact]
    public async Task APollingCallBetweenIdenticalCalls_StartsTheCountOver_ButTheIterationLimitStillApplies()
    {
        var same = () => new Dictionary<string, object?> { ["id"] = "1" };
        var rig = new Rig(
            [
                ScriptedTurn.Calls(("read_record", "c0", same())),
                ScriptedTurn.Calls(("read_record", "c1", same())),
                ScriptedTurn.Calls(("job_status", "c2", same())),
                ScriptedTurn.Calls(("read_record", "c3", same())),
                ScriptedTurn.Text("Done."),
            ]);

        var events = await rig.RunAsync();

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Equal(4, rig.Invoker.Calls.Count);

        var endless = new Rig(EndlessPolling(), new RuntimeLimits(MaxIterations: 3));
        var limited = Assert.Single(await endless.RunAsync(), e => e.Type == AgentRunEventType.RunFailed);
        Assert.Equal("iteration_limit", Reason(limited));
    }

    private static IEnumerable<ScriptedTurn> EndlessPolling()
        => Enumerable.Range(0, 20).Select(i => ScriptedTurn.Calls(("job_status", $"p-{i}", new Dictionary<string, object?> { ["job"] = "j1" })));

    [Fact]
    public async Task IdenticalCallsSeparatedByADifferentCall_AreNotARepetition()
    {
        var args = () => new Dictionary<string, object?> { ["id"] = "1" };
        var rig = new Rig(
            [
                ScriptedTurn.Calls(("read_record", "c0", args())),
                ScriptedTurn.Calls(("create_record", "c1", args())),
                ScriptedTurn.Calls(("read_record", "c2", args())),
                ScriptedTurn.Calls(("create_record", "c3", args())),
                ScriptedTurn.Calls(("read_record", "c4", args())),
                ScriptedTurn.Text("Done."),
            ]);

        var events = await rig.RunAsync();

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Equal(5, rig.Invoker.Calls.Count);
    }

    private sealed class CodeLocalizer : IRuntimeNoticeLocalizer
    {
        public List<string> Codes { get; } = [];

        public string? Localize(RuntimeNotice notice)
        {
            Codes.Add(notice.Code);
            return notice.Code == RuntimeNoticeCodes.IterationLimit
                ? $"Execucao parada: limite de iteracoes ({notice.Arguments["limit"]})."
                : null;
        }
    }

    private sealed class EveryNoticeLocalizer : IRuntimeNoticeLocalizer
    {
        public string? Localize(RuntimeNotice notice)
            => $"[{notice.Code}|{string.Join(';', notice.Arguments.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}={a.Value}"))}]";
    }

    [Theory]
    [InlineData("create_record", RuntimeNoticeCodes.LimitUnfinishedAfterChanges, "calls=create_record (call-0), create_record (call-1);reason=[iteration_limit|limit=2]")]
    [InlineData("read_record", RuntimeNoticeCodes.LimitUnfinishedAfterReads, "reason=[iteration_limit|limit=2];tools=read_record x2")]
    public async Task AClosingCallWithoutText_WithANoticeLocalizer_WritesTheHostsClosingText(string tool, string code, string detail)
    {
        var rig = new Rig(
            ToolRoundsThen(2, ScriptedTurn.Text(string.Empty), tool),
            new RuntimeLimits(MaxIterations: 2),
            noticeLocalizer: new EveryNoticeLocalizer());

        var events = await rig.RunAsync();

        Assert.Equal($"[{code}|{detail}]", OutputOf(events));
    }

    [Fact]
    public async Task DurationLimit_EndsTheRunTimedOutAndNamesTheLimit()
    {
        var rig = new Rig([ScriptedTurn.Hang()], new RuntimeLimits(MaxExecutionDuration: TimeSpan.FromMilliseconds(200)));

        var events = await rig.RunAsync();

        var failed = Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Equal("timed_out", Reason(failed));
        Assert.Equal("duration", System.Text.Json.JsonSerializer.SerializeToElement(failed.Data).GetProperty("cappedBy").GetString());
        var run = await rig.RunStore.GetAsync(failed.RunId, string.Empty, TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.TimedOut, run!.State);
    }

    [Fact]
    public async Task ARunThatFinishesOnItsLastAllowedRound_IsNotCapped()
    {
        var rig = new Rig(ToolRoundsThen(1, ScriptedTurn.Text("Done.")), new RuntimeLimits(MaxIterations: 2));

        var events = await rig.RunAsync();

        var completed = Assert.Single(events, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunFailed);
        var run = await rig.RunStore.GetAsync(completed.RunId, string.Empty, TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.Completed, run!.State);
        var data = System.Text.Json.JsonSerializer.SerializeToElement(completed.Data);
        Assert.False(data.TryGetProperty("cappedBy", out var cappedBy) && cappedBy.ValueKind != System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public async Task IterationLimit_MakesOneClosingCallWithoutToolsAndKeepsItsTextAsTheReply()
    {
        var rig = new Rig(
            ToolRoundsThen(2, ScriptedTurn.Text("I created two records, rec-1 and rec-2. The third is missing.")),
            new RuntimeLimits(MaxIterations: 2));

        var events = await rig.RunAsync();

        // Two tool rounds, then exactly one more model call: the closing one.
        Assert.Equal(3, rig.Client.Requests.Count);
        var closingRequest = rig.Client.Requests[2];
        Assert.Equal(ChatRole.User, closingRequest[^1].Role);
        Assert.StartsWith(ClosingNotice + "Run stopped: iteration limit (2) reached.", closingRequest[^1].Text);
        Assert.Contains("create_record (call-0)", closingRequest[^1].Text);
        Assert.Equal(ChatToolMode.None, rig.Client.Options[2]!.ToolMode);
        Assert.Equal(2, rig.Invoker.Calls.Count);

        var failed = Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Equal("Run stopped: iteration limit (2) reached.", failed.Message);
        Assert.Equal("iteration_limit", Reason(failed));
        Assert.Equal("I created two records, rec-1 and rec-2. The third is missing.", OutputOf(events));
        var run = await rig.RunStore.GetAsync(failed.RunId, string.Empty, TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.Capped, run!.State);
        var data = System.Text.Json.JsonSerializer.SerializeToElement(failed.Data);
        Assert.Equal("iterations", data.GetProperty("cappedBy").GetString());
        Assert.Equal(2, data.GetProperty("iterations").GetInt32());
        Assert.Equal(2, data.GetProperty("toolCalls").GetInt32());

        // The reply is persisted: the history ends with the closing text and has no empty assistant message.
        var history = await rig.ChatStore.GetHistoryAsync(rig.SessionId, string.Empty, 50, TestContext.Current.CancellationToken);
        Assert.Equal(ChatRole.Assistant, history[^1].Role);
        Assert.Equal("I created two records, rec-1 and rec-2. The third is missing.", history[^1].Content);
        Assert.DoesNotContain(history, record => record.Role == ChatRole.User && (record.Content ?? string.Empty).StartsWith(ClosingNotice, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClosingCallThatStillAsksForATool_GetsNoToolRunAndTheRuntimeWritesTheSummary()
    {
        // The closing turn answers with a tool call again: it is dropped, never run.
        var rig = new Rig(
            ToolRoundsThen(2, ScriptedTurn.Calls(("create_record", "call-late", null))),
            new RuntimeLimits(MaxIterations: 2));

        var events = await rig.RunAsync();

        Assert.Equal(3, rig.Client.Requests.Count);
        Assert.Equal(["call-0", "call-1"], rig.Invoker.Calls.Select(call => call.ToolUseId).ToArray());
        var output = OutputOf(events);
        Assert.NotEmpty(output);
        Assert.Contains("Run stopped: iteration limit (2) reached.", output, StringComparison.Ordinal);
        Assert.Contains("create_record (call-0)", output, StringComparison.Ordinal);
        Assert.Contains("create_record (call-1)", output, StringComparison.Ordinal);

        var history = await rig.ChatStore.GetHistoryAsync(rig.SessionId, string.Empty, 50, TestContext.Current.CancellationToken);
        Assert.Equal(ChatRole.Assistant, history[^1].Role);
        Assert.False(string.IsNullOrWhiteSpace(history[^1].Content));
        Assert.DoesNotContain(history, record => record.Role == ChatRole.Assistant && string.IsNullOrWhiteSpace(record.Content) && record.AIContents.OfType<FunctionCallContent>().Count() == 0);
    }

    [Fact]
    public async Task ClosingCallThatFails_StillEndsWithTheRuntimeSummary()
    {
        var rig = new Rig(
            ToolRoundsThen(1, ScriptedTurn.ThrowAfter(0, new InvalidOperationException("provider down"))),
            new RuntimeLimits(MaxIterations: 1));

        var events = await rig.RunAsync();

        var failed = Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Equal("iteration_limit", Reason(failed));
        Assert.Contains("create_record (call-0)", OutputOf(events), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ToolCallLimit_SkipsTheCallsOverTheLimit_GivesEachAResult_AndClosesWithASummary()
    {
        var rig = new Rig(
            [
                ScriptedTurn.Calls(("create_record", "call-1", null), ("create_record", "call-2", null)),
                ScriptedTurn.Text("One record was created (call-1); the second was not.")
            ],
            new RuntimeLimits(MaxToolCalls: 1));

        var events = await rig.RunAsync();

        Assert.Equal(["call-1"], rig.Invoker.Calls.Select(call => call.ToolUseId).ToArray());
        Assert.Equal(2, rig.Client.Requests.Count);
        var closingHistory = rig.Client.Requests[1];
        var skipped = closingHistory.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Single(result => result.CallId == "call-2");
        Assert.StartsWith("Not run: Run stopped: tool call limit (1) reached.", skipped.Result?.ToString());
        var failed = Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Equal("Run stopped: tool call limit (1) reached.", failed.Message);
        Assert.Equal("tool_call_limit", Reason(failed));
        Assert.Equal("One record was created (call-1); the second was not.", OutputOf(events));
    }

    [Fact]
    public async Task AgentLimits_OverrideTheRuntimeLimits_AndTheFailureNamesTheLimitThatWasConfigured()
    {
        // The runtime allows 2 iterations, the agent 4: the agent's own value is the one that counts and the one reported.
        var rig = new Rig(
            ToolRoundsThen(4, ScriptedTurn.Text("done")),
            new RuntimeLimits(MaxIterations: 2, MaxToolCalls: 2),
            agent => agent with { MaxIterations = 4, MaxToolCalls = 10 });

        var events = await rig.RunAsync();

        Assert.Equal(4, rig.Invoker.Calls.Count);
        Assert.Equal("Run stopped: iteration limit (4) reached.", FinalFailure(events));
    }

    [Fact]
    public async Task AgentToolCallLimit_IsReportedInTheMessage_NotTheGlobalOne()
    {
        var rig = new Rig(
            ToolRoundsThen(5, ScriptedTurn.Text("done")),
            new RuntimeLimits(MaxToolCalls: 16),
            agent => agent with { MaxToolCalls = 3 });

        var events = await rig.RunAsync();

        Assert.Equal(3, rig.Invoker.Calls.Count);
        Assert.Equal("Run stopped: tool call limit (3) reached.", FinalFailure(events));
    }

    [Fact]
    public async Task RootToolCallLimit_StopsTheRunWhenTheWholeRunHasMadeThatManyCalls()
    {
        var rig = new Rig(
            ToolRoundsThen(3, ScriptedTurn.Text("done")),
            new RuntimeLimits(MaxToolCalls: 16, MaxRootToolCalls: 2));

        var events = await rig.RunAsync();

        Assert.Equal(2, rig.Invoker.Calls.Count);
        var failed = Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Equal("Run stopped: tool call limit of the whole run (2) reached.", failed.Message);
        Assert.Equal("root_tool_call_limit", Reason(failed));
        Assert.Equal("done", OutputOf(events));
    }

    [Fact]
    public async Task CostCeiling_StopsTheRunCleanlyOnceTheToolsAndTheModelHaveCostThatMuch()
    {
        var rig = new Rig(
            ToolRoundsThen(2, ScriptedTurn.Text("Stopped at the cost ceiling after two images.")),
            new RuntimeLimits(MaxRunCostUsd: 0.5m),
            toolResult: new ToolInvocationResult("x", "image ready") { CostUsd = 0.3m });

        var events = await rig.RunAsync();

        // 0.3 after the first call is under the ceiling, 0.6 after the second is over it.
        Assert.Equal(2, rig.Invoker.Calls.Count);
        var failed = Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Equal("Run stopped: cost limit (0.5 USD) reached.", failed.Message);
        Assert.Equal("cost_limit", Reason(failed));
        Assert.Equal("Stopped at the cost ceiling after two images.", OutputOf(events));
    }

    [Fact]
    public async Task VisionCallsMadeByATool_TripTheCostCeiling()
    {
        var rig = new Rig(
            ToolRoundsThen(3, ScriptedTurn.Text("Stopped at the cost ceiling after two looks.")),
            new RuntimeLimits(MaxRunCostUsd: 0.5m),
            visionCostPerCall: 0.3m);

        var events = await rig.RunAsync();

        // 0.3 after the first call is under the ceiling, 0.6 after the second is over it; the tool reported no cost of its own.
        Assert.Equal(2, rig.Invoker.Calls.Count);
        Assert.Equal("Run stopped: cost limit (0.5 USD) reached.", FinalFailure(events));
    }

    [Fact]
    public async Task VisionCallMadeByATool_IsCountedOnce_AndShownAsAUsageEventOfTheRun()
    {
        // Counted twice it would be 0.6 and stop the run; once, 0.3 is under the ceiling and the run finishes normally.
        var rig = new Rig(
            [ScriptedTurn.Calls(("read_record", "r-1", null)), ScriptedTurn.Text("The picture shows a jacket.")],
            new RuntimeLimits(MaxRunCostUsd: 0.5m),
            visionCostPerCall: 0.3m);

        var events = await rig.RunAsync();

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        var usage = Assert.Single(events, e => e.Type == AgentRunEventType.UsageRecorded && e.Message.Contains("read_record", StringComparison.Ordinal));
        var data = Assert.IsType<LariUsageRecorded>(usage.Data);
        Assert.Equal(0.3m, data.EstimatedCost);
        Assert.Equal(new TokenUsage(900, 40), data.Tokens);
        Assert.Contains("gemini/flash-lite", usage.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VisionCostIsAddedToTheCostTheToolReportedItself_NotInsteadOfIt()
    {
        var rig = new Rig(
            ToolRoundsThen(2, ScriptedTurn.Text("Stopped.")),
            new RuntimeLimits(MaxRunCostUsd: 0.5m),
            toolResult: new ToolInvocationResult("x", "image ready") { CostUsd = 0.2m },
            visionCostPerCall: 0.1m);

        var events = await rig.RunAsync();

        // 0.3 per call: 0.3 after the first, 0.6 after the second.
        Assert.Equal(2, rig.Invoker.Calls.Count);
        Assert.Equal("Run stopped: cost limit (0.5 USD) reached.", FinalFailure(events));
    }

    [Fact]
    public async Task PaidToolCallLimit_RefusesTheCallOverTheCapWithAnErrorTheModelReads_AndTheRunCarriesOn()
    {
        var rig = new Rig(
            [
                ScriptedTurn.Calls(("generate_image", "img-1", null), ("generate_image", "img-2", null)),
                ScriptedTurn.Text("One image was generated; a second needs a new request.")
            ],
            new RuntimeLimits(MaxPaidToolCallsPerRun: 1));

        var events = await rig.RunAsync();

        Assert.Equal(["img-1"], rig.Invoker.Calls.Select(call => call.ToolUseId).ToArray());
        var refusal = Assert.Single(events, e => e.Type == AgentRunEventType.ToolCallCompleted && e.Message.Contains("img-2", StringComparison.Ordinal));
        Assert.Contains("paid tool call limit (1) reached", refusal.Message, StringComparison.Ordinal);
        var seen = rig.Client.Requests[1].SelectMany(message => message.Contents).OfType<FunctionResultContent>().Single(result => result.CallId == "img-2");
        Assert.StartsWith("Not run: this request already made 1 paid tool call(s)", seen.Result?.ToString());
        // The model answered normally: this limit is an error result, not the end of the run.
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.Equal("One image was generated; a second needs a new request.", OutputOf(events));
    }

    [Fact]
    public async Task BrandAndChannelOfTheRequest_ReachEveryToolCall()
    {
        var rig = new Rig([ScriptedTurn.Calls(("read_record", "r-1", null)), ScriptedTurn.Text("ok")]);

        await rig.RunAsync(brandId: "brand-a", channelId: "ch-1");

        var call = Assert.Single(rig.Invoker.Calls);
        Assert.Equal("brand-a", call.BrandId);
        Assert.Equal("ch-1", call.ChannelId);
    }

    [Fact]
    public async Task TheToolCallRequestedEvent_NamesTheToolsAndCarriesTheBrand()
    {
        var rig = new Rig([ScriptedTurn.Calls(("read_record", "r-1", null)), ScriptedTurn.Text("ok")]);

        var events = await rig.RunAsync(brandId: "brand-a", channelId: "ch-1");

        var requested = Assert.Single(events, e => e.Type == AgentRunEventType.ToolCallRequested);
        Assert.Contains("read_record", requested.Message, StringComparison.Ordinal);
        var data = System.Text.Json.JsonSerializer.SerializeToElement(requested.Data);
        Assert.Equal("read_record", data.GetProperty("tools")[0].GetProperty("name").GetString());
        Assert.Equal("r-1", data.GetProperty("tools")[0].GetProperty("callId").GetString());
        Assert.Equal("brand-a", data.GetProperty("brandId").GetString());
        Assert.Equal("ch-1", data.GetProperty("channelId").GetString());
    }

    [Fact]
    public async Task TheBrandOfTheRequest_IsKeptOnTheRunRecord_AlsoWhenTheHostCreatedItFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        var rig = new Rig([ScriptedTurn.Text("ok")]);
        var shell = new AgentRun(
            AgentRunId.Create(), rig.Agent.Id, rig.Agent.VersionId, AgentRunState.Created, "Do the work.", string.Empty, DateTimeOffset.UtcNow);
        await rig.RunStore.CreateAsync(shell, ct);

        await rig.Runtime.RunAsync(
            new AgentRunRequest(rig.Agent.Id, "Do the work.") { RunId = shell.Id.Value, TenantId = string.Empty, BrandId = "brand-a" }, ct).ToListAsync(ct);

        Assert.Equal("brand-a", (await rig.RunStore.GetAsync(shell.Id, string.Empty, ct))!.BrandId);
    }

    [Fact]
    public async Task ARunWithoutABrand_PassesNoBrandToItsTools()
    {
        var rig = new Rig([ScriptedTurn.Calls(("read_record", "r-1", null)), ScriptedTurn.Text("ok")]);

        await rig.RunAsync();

        var call = Assert.Single(rig.Invoker.Calls);
        Assert.Null(call.BrandId);
        Assert.Null(call.ChannelId);
    }
}
