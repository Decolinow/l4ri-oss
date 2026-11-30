using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.BackgroundActions;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Pipeline;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.BackgroundActions;

/// <summary>
/// The whole model-facing journey of a background tool through the real runtime loop: the call returns an action id at once and the
/// run does not wait, the action is decided and run later, and in a second turn the model reads what became of it.
/// </summary>
public class BackgroundToolJourneyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class MailTools
    {
        public List<string> Sent { get; } = [];

        [LariTool("send_email", Annotation = "Sending email to ${to}", Risk = ToolRisk.Write, RequiresApproval = true,
            ExecutionMode = ToolExecutionMode.Background, RequiredPermissions = [LariPermissions.ToolsExecute])]
        [Description("Sends an email.")]
        public string SendEmail(ToolInvocationContext context, [Description("Recipient.")] string to)
        {
            lock (Sent)
            {
                Sent.Add(to);
            }

            return $"sent to {to}";
        }

        [LariTool("ping_host", Annotation = "Pinging ${host}", Risk = ToolRisk.ReadOnly,
            ExecutionMode = ToolExecutionMode.Background, RequiredPermissions = [LariPermissions.ToolsExecute])]
        [Description("Pings a host.")]
        public string Ping([Description("Host.")] string host) => $"{host} is up";

        [LariTool("inline_write", Annotation = "Writing ${what}", Risk = ToolRisk.Write, RequiresApproval = true,
            RequiredPermissions = [LariPermissions.ToolsExecute])]
        [Description("An ordinary approval tool.")]
        public string InlineWrite([Description("What.")] string what) => $"wrote {what}";

        [LariTool("plain_read", Annotation = "Reading ${what}", Risk = ToolRisk.ReadOnly,
            RequiredPermissions = [LariPermissions.ToolsExecute])]
        [Description("An ordinary tool.")]
        public string PlainRead([Description("What.")] string what) => $"read {what}";
    }

    private sealed class LazyClient(params Func<IReadOnlyList<ChatResponseUpdate>>[] script) : IChatClient
    {
        private int _next;

        public List<List<string>> ToolNamesPerRequest { get; } = [];

        public List<List<ChatMessage>> Requests { get; } = [];

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            ToolNamesPerRequest.Add(options?.Tools?.Select(t => t.Name).ToList() ?? []);
            var updates = script[Math.Min(_next++, script.Length - 1)]();
            foreach (var update in updates)
            {
                yield return update;
            }

            await Task.Yield();
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }

        public string LastToolResult()
            => Requests[^1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Last().Result?.ToString() ?? string.Empty;
    }

    private static Func<IReadOnlyList<ChatResponseUpdate>> Call(string callId, string tool, Dictionary<string, object?> args)
        => () => [new ChatResponseUpdate { Contents = { new FunctionCallContent(callId, tool, args) } }];

    private static Func<IReadOnlyList<ChatResponseUpdate>> Say(string text) => () => [new ChatResponseUpdate(ChatRole.Assistant, text)];

    private sealed class Journey
    {
        public BackgroundHarness H { get; } = new();
        public InMemoryToolRegistry Registry { get; } = new();
        public MailTools Mail { get; } = new();
        public InMemoryChatStore Chat { get; } = new();
        public AgentDefinition Agent { get; private set; } = null!;
        public BackgroundActionExecutor Executor { get; private set; } = null!;
        public IBackgroundActionService? Service { get; set; }

        public async Task<Journey> BuildAsync(params string[] agentTools)
        {
            await Registry.RegisterAsync(Mail, cancellationToken: Ct);
            await Registry.RegisterAsync(new BackgroundActionTools(H.Service, H.Runs), cancellationToken: Ct);
            var descriptors = new List<ToolDescriptor>();
            foreach (var name in agentTools)
            {
                descriptors.Add((await Registry.GetDescriptorAsync(name, Ct))!);
            }

            Agent = AgentDefinitions.CreateDefault("Mailer agent", "d", "Use tools.", tools: descriptors);
            H.Agents.Register(Agent);
            Service = H.Service;
            Executor = new BackgroundActionExecutor(
                H.Store,
                H.Notifier,
                H.Options,
                new DefaultToolCallPipeline(
                    new DefaultToolInvoker(Registry), Registry, new DefaultAuthorizationService(H.Access.Object),
                    new InMemoryRunStepIdempotencyStore(), new DefaultToolOutputMaterializer(), RuntimeLimits.Default, H.Clock),
                Registry,
                H.Agents,
                new DefaultAgentAccessPolicy(),
                H.Tenants.Object,
                H.Budgets.Object,
                H.Encryption,
                H.Clock);
            return this;
        }

        public InMemoryAgentRuntime Runtime(IChatClient client, Lari.AI.Core.Runs.Ports.IRunEventSequenceAllocator? sequenceAllocator = null)
            => new(
                agentRegistry: H.Agents,
                chatClientProvider: new DefaultChatClientProvider(client),
                runStore: H.Runs,
                runEventBus: H.Bus,
                toolRegistry: Registry,
                sessionStore: Chat,
                messageStore: Chat,
                authorizationService: new DefaultAuthorizationService(H.Access.Object),
                backgroundActions: Service,
                sequenceAllocator: sequenceAllocator);

        public AgentRunRequest Turn(string input, Guid? sessionId = null)
            => new(Agent.Id, input)
            {
                TenantId = BackgroundHarness.Tenant,
                UserId = BackgroundHarness.User,
                SessionId = (sessionId ?? Guid.NewGuid()).ToString()
            };
    }

    private static JsonElement Data(AgentRunEvent runEvent) => JsonDocument.Parse(JsonSerializer.Serialize(runEvent.Data)).RootElement.Clone();

    private static string ActionIdFrom(IEnumerable<AgentRunEvent> events)
        => Data(Assert.Single(events, e => e.Type == AgentRunEventType.BackgroundActionRequested)).GetProperty("actionId").GetString()!;

    // ---------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ABackgroundApprovalTool_ReturnsTheActionIdAtOnce_AndTheRunCompletesWithoutWaiting()
    {
        var j = await new Journey().BuildAsync("send_email");
        var client = new LazyClient(Call("c1", "send_email", new() { ["to"] = "ana@example.com" }), Say("I asked for approval."));

        var events = await j.Runtime(client).RunAsync(j.Turn("Mail Ana."), Ct).ToListAsync(Ct);

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.ApprovalRequested);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        var run = await j.H.Runs.GetAsync(events[0].RunId, BackgroundHarness.Tenant, Ct);
        Assert.Equal(AgentRunState.Completed, run!.State);
        Assert.Empty(j.Mail.Sent);

        var actionId = ActionIdFrom(events);
        var reply = JsonDocument.Parse(client.LastToolResult()).RootElement;
        Assert.Equal(actionId, reply.GetProperty("actionId").GetString());
        Assert.Equal("PendingApproval", reply.GetProperty("status").GetString());
        Assert.Equal(
            ["ToolCallRequested", "BackgroundActionRequested", "ToolCallCompleted"],
            events.Where(e => e.Type is AgentRunEventType.ToolCallRequested or AgentRunEventType.BackgroundActionRequested or AgentRunEventType.ToolCallCompleted)
                .Select(e => e.Type.ToString()).ToArray());
        var completed = Data(Assert.Single(events, e => e.Type == AgentRunEventType.ToolCallCompleted));
        Assert.False(completed.GetProperty("isError").GetBoolean());
        Assert.Equal(actionId, completed.GetProperty("backgroundActionId").GetString());
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.ToolCallStarted);

        var action = (await j.H.Store.GetAsync(BackgroundHarness.Tenant, actionId, Ct))!;
        Assert.Equal(BackgroundActionStatus.PendingApproval, action.Status);
        Assert.Equal("send_email", action.ToolName);
        Assert.Equal(BackgroundHarness.User, action.UserId);
        Assert.Equal(j.Agent.Id.Value, action.AgentId);
        Assert.Equal(events[0].RunId.Value, action.RunId);
        Assert.Equal("c1", action.ToolCallId);
        Assert.Equal("to=ana@example.com", action.ArgumentsSummary);
        Assert.NotNull(action.SessionId);
    }

    private sealed class CountingSharedAllocator : Lari.AI.Core.Runs.Ports.IRunEventSequenceAllocator
    {
        private readonly object _gate = new();
        private long _value;
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ValueTask<long> NextAsync(AgentRunId runId, long atLeast, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            lock (_gate)
            {
                _value = Math.Max(_value, atLeast) + 1;
                return ValueTask.FromResult(_value);
            }
        }
    }

    [Fact]
    public async Task SharedModeIsUsedOnlyForAgentsWithBackgroundTools()
    {
        var withBackground = await new Journey().BuildAsync("send_email");
        var withoutBackground = await new Journey().BuildAsync("plain_read");
        var sharedForBackground = new CountingSharedAllocator();
        var sharedForPlain = new CountingSharedAllocator();

        var backgroundEvents = await withBackground
            .Runtime(new LazyClient(Call("c1", "send_email", new() { ["to"] = "ana@example.com" }), Say("Requested.")), sharedForBackground)
            .RunAsync(withBackground.Turn("Mail Ana."), Ct).ToListAsync(Ct);
        var plainEvents = await withoutBackground
            .Runtime(new LazyClient(Call("c1", "plain_read", new() { ["what"] = "x" }), Say("Done.")), sharedForPlain)
            .RunAsync(withoutBackground.Turn("Read."), Ct).ToListAsync(Ct);

        // Every event of the agent with a background tool was numbered by the shared allocator, strictly increasing...
        Assert.True(sharedForBackground.Calls >= backgroundEvents.Count);
        var numbers = backgroundEvents.Select(e => e.Sequence).ToList();
        Assert.Equal(numbers.OrderBy(n => n), numbers);
        Assert.Equal(numbers.Count, numbers.Distinct().Count());
        // ...and the agent without one kept its local counter and never paid a round trip.
        Assert.Equal(0, sharedForPlain.Calls);
        Assert.Contains(plainEvents, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.Equal(Enumerable.Range(1, plainEvents.Count).Select(i => (long)i), plainEvents.Select(e => e.Sequence));
    }

    [Fact]
    public async Task TheRequestedEvent_CarriesASummaryAndNeverTheRawArguments()
    {
        var j = await new Journey().BuildAsync("send_email");
        var client = new LazyClient(Call("c1", "send_email", new() { ["to"] = "ana@example.com" }), Say("ok"));

        var events = await j.Runtime(client).RunAsync(j.Turn("Mail Ana."), Ct).ToListAsync(Ct);

        var data = Data(Assert.Single(events, e => e.Type == AgentRunEventType.BackgroundActionRequested));
        Assert.Equal("to=ana@example.com", data.GetProperty("argumentsSummary").GetString());
        Assert.False(data.TryGetProperty("arguments", out _));
        Assert.Equal("Write", data.GetProperty("risk").GetString());
        Assert.True(data.GetProperty("requiresApproval").GetBoolean());
        Assert.Equal("Sending email to ${to}", data.GetProperty("annotation").GetString());
    }

    [Fact]
    public async Task ApprovingLater_RunsTheToolExactlyOnce_WithoutResumingTheRun_AndPublishesOnTheRunsStream()
    {
        var j = await new Journey().BuildAsync("send_email");
        var client = new LazyClient(Call("c1", "send_email", new() { ["to"] = "ana@example.com" }), Say("Requested."));
        var turn = await j.Runtime(client).RunAsync(j.Turn("Mail Ana."), Ct).ToListAsync(Ct);
        var actionId = ActionIdFrom(turn);
        var requestsBefore = client.Requests.Count;

        var approved = await j.Service!.ApproveAsync(BackgroundHarness.Tenant, actionId, "approver-1", Ct);
        Assert.True(approved.IsOk);
        Assert.Empty(j.Mail.Sent);
        await j.Executor.ProcessAvailableAsync(Ct);
        await j.Executor.ProcessAvailableAsync(Ct);

        Assert.Equal(["ana@example.com"], j.Mail.Sent);
        var done = (await j.H.Store.GetAsync(BackgroundHarness.Tenant, actionId, Ct))!;
        Assert.Equal(BackgroundActionStatus.Succeeded, done.Status);
        Assert.Equal("sent to ana@example.com", done.Result);
        Assert.Equal("approver-1", done.DecidedBy);
        // No second model call: the agent run was not resumed and the result was not pushed to the model.
        Assert.Equal(requestsBefore, client.Requests.Count);
        var run = await j.H.Runs.GetAsync(turn[0].RunId, BackgroundHarness.Tenant, Ct);
        Assert.Equal(AgentRunState.Completed, run!.State);

        var stream = (await j.H.EventsOfAsync(turn[0].RunId.Value));
        var lifecycle = stream.Where(e => e.Type >= AgentRunEventType.BackgroundActionRequested).ToList();
        Assert.Equal(
            [AgentRunEventType.BackgroundActionApproved, AgentRunEventType.BackgroundActionStarted, AgentRunEventType.BackgroundActionSucceeded],
            lifecycle.Select(e => e.Type).ToArray());
        var busLast = await j.H.Bus.GetLastSequenceAsync(turn[0].RunId, Ct);
        Assert.Equal(busLast, lifecycle.Max(e => e.Sequence));
        Assert.True(lifecycle.Min(e => e.Sequence) > turn.Max(e => e.Sequence));
        Assert.Equal(lifecycle.Count, lifecycle.Select(e => e.Sequence).Distinct().Count());
    }

    [Fact]
    public async Task ASecondTurn_CanReadTheStatusAndResult_AndListTheAction()
    {
        var j = await new Journey().BuildAsync("send_email");
        var first = new LazyClient(Call("c1", "send_email", new() { ["to"] = "ana@example.com" }), Say("Requested."));
        var turn1 = await j.Runtime(first).RunAsync(j.Turn("Mail Ana."), Ct).ToListAsync(Ct);
        var actionId = ActionIdFrom(turn1);
        await j.Service!.ApproveAsync(BackgroundHarness.Tenant, actionId, "approver-1", Ct);
        await j.Executor.ProcessAvailableAsync(Ct);

        var second = new LazyClient(
            Call("g1", "get_background_action", new() { ["actionId"] = actionId }),
            Say("It was sent."));
        var turn2 = await j.Runtime(second).RunAsync(j.Turn("Did it go out?"), Ct).ToListAsync(Ct);

        // The query tools were offered because the agent has a background tool.
        Assert.Contains("get_background_action", second.ToolNamesPerRequest[0]);
        Assert.Contains("list_background_actions", second.ToolNamesPerRequest[0]);
        var got = JsonDocument.Parse(second.LastToolResult()).RootElement;
        Assert.Equal(actionId, got.GetProperty("actionId").GetString());
        Assert.Equal("Succeeded", got.GetProperty("status").GetString());
        Assert.Equal("sent to ana@example.com", got.GetProperty("result").GetString());
        Assert.Contains(turn2, e => e.Type == AgentRunEventType.RunCompleted);

        var third = new LazyClient(Call("l1", "list_background_actions", new() { ["status"] = "Succeeded" }), Say("Listed."));
        await j.Runtime(third).RunAsync(j.Turn("What did you send?"), Ct).ToListAsync(Ct);
        var list = JsonDocument.Parse(third.LastToolResult()).RootElement;
        var item = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal(actionId, item.GetProperty("actionId").GetString());
    }

    [Fact]
    public async Task TheSecondTurnSeesThePendingStatus_UntilSomeoneDecides()
    {
        var j = await new Journey().BuildAsync("send_email");
        var turn1 = await j.Runtime(new LazyClient(Call("c1", "send_email", new() { ["to"] = "ana@example.com" }), Say("ok")))
            .RunAsync(j.Turn("Mail Ana."), Ct).ToListAsync(Ct);
        var actionId = ActionIdFrom(turn1);

        var second = new LazyClient(Call("g1", "get_background_action", new() { ["actionId"] = actionId }), Say("Still waiting."));
        await j.Runtime(second).RunAsync(j.Turn("Status?"), Ct).ToListAsync(Ct);

        var got = JsonDocument.Parse(second.LastToolResult()).RootElement;
        Assert.Equal("PendingApproval", got.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, got.GetProperty("result").ValueKind);
    }

    [Fact]
    public async Task ADeniedAction_NeverRuns_AndTheQueryToolShowsRejectedWithTheReason()
    {
        var j = await new Journey().BuildAsync("send_email");
        var turn1 = await j.Runtime(new LazyClient(Call("c1", "send_email", new() { ["to"] = "ana@example.com" }), Say("ok")))
            .RunAsync(j.Turn("Mail Ana."), Ct).ToListAsync(Ct);
        var actionId = ActionIdFrom(turn1);

        var denied = await j.Service!.RejectAsync(BackgroundHarness.Tenant, actionId, "reviewer", "not this recipient", Ct);
        await j.Executor.ProcessAvailableAsync(Ct);
        var second = new LazyClient(Call("g1", "get_background_action", new() { ["actionId"] = actionId }), Say("Denied."));
        await j.Runtime(second).RunAsync(j.Turn("Status?"), Ct).ToListAsync(Ct);

        Assert.True(denied.IsOk);
        Assert.Empty(j.Mail.Sent);
        var got = JsonDocument.Parse(second.LastToolResult()).RootElement;
        Assert.Equal("Rejected", got.GetProperty("status").GetString());
        Assert.Equal("not this recipient", got.GetProperty("reason").GetString());
        var audit = await j.H.Audit.ListAsync(BackgroundHarness.Tenant, null, 50, Ct);
        Assert.Contains(audit, e => e.Action == SecurityAuditAction.BackgroundActionRejected && e.UserId == "reviewer");
        Assert.Contains(await j.H.EventsOfAsync(turn1[0].RunId.Value), e => e.Type == AgentRunEventType.BackgroundActionRejected);
    }

    [Fact]
    public async Task ACancelledAction_NeverRuns_AndTheQueryToolShowsCancelled()
    {
        var j = await new Journey().BuildAsync("send_email");
        var turn1 = await j.Runtime(new LazyClient(Call("c1", "send_email", new() { ["to"] = "ana@example.com" }), Say("ok")))
            .RunAsync(j.Turn("Mail Ana."), Ct).ToListAsync(Ct);
        var actionId = ActionIdFrom(turn1);
        await j.Service!.ApproveAsync(BackgroundHarness.Tenant, actionId, "approver-1", Ct);

        var cancelled = await j.Service.CancelAsync(BackgroundHarness.Tenant, actionId, "approver-1", "changed my mind", Ct);
        await j.Executor.ProcessAvailableAsync(Ct);
        var second = new LazyClient(Call("g1", "get_background_action", new() { ["actionId"] = actionId }), Say("Cancelled."));
        await j.Runtime(second).RunAsync(j.Turn("Status?"), Ct).ToListAsync(Ct);

        Assert.True(cancelled.IsOk);
        Assert.Empty(j.Mail.Sent);
        Assert.Equal("Cancelled", JsonDocument.Parse(second.LastToolResult()).RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task AnExpiredAction_NeverRuns_AndTheQueryToolShowsExpired()
    {
        var j = await new Journey().BuildAsync("send_email");
        var turn1 = await j.Runtime(new LazyClient(Call("c1", "send_email", new() { ["to"] = "ana@example.com" }), Say("ok")))
            .RunAsync(j.Turn("Mail Ana."), Ct).ToListAsync(Ct);
        var actionId = ActionIdFrom(turn1);

        j.H.Clock.Advance(TimeSpan.FromDays(8));
        await j.Executor.SweepAsync(Ct);
        await j.Executor.ProcessAvailableAsync(Ct);
        var second = new LazyClient(Call("g1", "get_background_action", new() { ["actionId"] = actionId }), Say("Expired."));
        await j.Runtime(second).RunAsync(j.Turn("Status?"), Ct).ToListAsync(Ct);

        Assert.Empty(j.Mail.Sent);
        Assert.Equal("Expired", JsonDocument.Parse(second.LastToolResult()).RootElement.GetProperty("status").GetString());
        Assert.Contains(await j.H.EventsOfAsync(turn1[0].RunId.Value), e => e.Type == AgentRunEventType.BackgroundActionExpired);
    }

    [Fact]
    public async Task ApprovingWhileTheChatIsClosed_StillRunsTheAction()
    {
        // Nothing in the approval or the execution touches the chat: no session, run or stream needs to be open.
        var j = await new Journey().BuildAsync("send_email");
        var turn1 = await j.Runtime(new LazyClient(Call("c1", "send_email", new() { ["to"] = "ana@example.com" }), Say("ok")))
            .RunAsync(j.Turn("Mail Ana."), Ct).ToListAsync(Ct);
        var actionId = ActionIdFrom(turn1);
        var run = await j.H.Runs.GetAsync(turn1[0].RunId, BackgroundHarness.Tenant, Ct);
        Assert.Equal(AgentRunState.Completed, run!.State);

        await j.Service!.ApproveAsync(BackgroundHarness.Tenant, actionId, "approver-1", Ct);
        await j.Executor.ProcessAvailableAsync(Ct);

        Assert.Equal(["ana@example.com"], j.Mail.Sent);
    }

    [Fact]
    public async Task ABackgroundToolThatNeedsNoApproval_IsQueuedAtOnce_AndRunByTheExecutor()
    {
        var j = await new Journey().BuildAsync("ping_host");
        var client = new LazyClient(Call("c1", "ping_host", new() { ["host"] = "example.com" }), Say("Queued."));

        var events = await j.Runtime(client).RunAsync(j.Turn("Ping."), Ct).ToListAsync(Ct);
        var actionId = ActionIdFrom(events);
        var reply = JsonDocument.Parse(client.LastToolResult()).RootElement;
        await j.Executor.ProcessAvailableAsync(Ct);

        Assert.Equal("Approved", reply.GetProperty("status").GetString());
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.ApprovalRequested);
        var done = (await j.H.Store.GetAsync(BackgroundHarness.Tenant, actionId, Ct))!;
        Assert.Equal(BackgroundActionStatus.Succeeded, done.Status);
        Assert.Equal("example.com is up", done.Result);
        Assert.False(done.RequiresApproval);
    }

    [Fact]
    public async Task EventsOfAnActionPublishedWhileTheRunIsStillEmitting_NeverShareASequenceWithTheRun()
    {
        var j = await new Journey().BuildAsync("ping_host");
        var executed = false;
        var client = new LazyClient(
            Call("c1", "ping_host", new() { ["host"] = "a.example" }),
            () =>
            {
                // The model's second round: the executor claims and runs the first action now, publishing its start and end on the
                // run's stream while the run goes on to emit the events of one more tool call and its answer.
                j.Executor.ProcessAvailableAsync(Ct).GetAwaiter().GetResult();
                executed = true;
                return Call("c2", "ping_host", new() { ["host"] = "b.example" })();
            },
            Say("done"));

        var events = await j.Runtime(client).RunAsync(j.Turn("Ping twice."), Ct).ToListAsync(Ct);

        Assert.True(executed);
        var runId = events[0].RunId;
        var onBus = new List<AgentRunEvent>();
        await foreach (var published in j.H.Bus.SubscribeAsync(runId, 0, Ct))
        {
            onBus.Add(published);
        }

        Assert.Contains(onBus, e => e.Type == AgentRunEventType.BackgroundActionStarted);
        Assert.Contains(onBus, e => e.Type == AgentRunEventType.BackgroundActionSucceeded);
        // Tool call events of the second call follow the background events, so a shared counter is what keeps them apart.
        var started = onBus.First(e => e.Type == AgentRunEventType.BackgroundActionStarted);
        Assert.Contains(onBus, e => e.Sequence > started.Sequence && e.Type == AgentRunEventType.ToolCallRequested);
        var sequences = onBus.Select(e => e.Sequence).ToList();
        Assert.Equal(sequences.Count, sequences.Distinct().Count());
        Assert.Equal(sequences.Order().ToList(), sequences.Order().Distinct().ToList());
    }

    [Fact]
    public async Task AnInlineApprovalTool_StillPausesTheRunExactlyAsBefore()
    {
        var j = await new Journey().BuildAsync("inline_write", "send_email");
        var client = new LazyClient(Call("c1", "inline_write", new() { ["what"] = "file" }), Say("done"));

        var events = await j.Runtime(client).RunAsync(j.Turn("Write."), Ct).ToListAsync(Ct);

        Assert.Contains(events, e => e.Type == AgentRunEventType.ApprovalRequested);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.BackgroundActionRequested);
        var run = await j.H.Runs.GetAsync(events[0].RunId, BackgroundHarness.Tenant, Ct);
        Assert.Equal(AgentRunState.WaitingForApproval, run!.State);
        Assert.Empty(await j.H.Store.ListAsync(new BackgroundActionQuery(BackgroundHarness.Tenant), Ct));
    }

    [Fact]
    public async Task TheQueryTools_AreOfferedOnlyToAnAgentThatHasABackgroundTool()
    {
        var plain = await new Journey().BuildAsync("plain_read", "inline_write");
        var plainClient = new LazyClient(Say("hi"));
        await plain.Runtime(plainClient).RunAsync(plain.Turn("Hi."), Ct).ToListAsync(Ct);

        var withBackground = await new Journey().BuildAsync("plain_read", "ping_host");
        var bgClient = new LazyClient(Say("hi"));
        await withBackground.Runtime(bgClient).RunAsync(withBackground.Turn("Hi."), Ct).ToListAsync(Ct);

        Assert.DoesNotContain("get_background_action", plainClient.ToolNamesPerRequest[0]);
        Assert.DoesNotContain("list_background_actions", plainClient.ToolNamesPerRequest[0]);
        Assert.Contains("get_background_action", bgClient.ToolNamesPerRequest[0]);
        Assert.Contains("list_background_actions", bgClient.ToolNamesPerRequest[0]);
    }

    [Fact]
    public async Task InvalidArguments_AreRefusedBeforeAnythingIsRecorded()
    {
        var j = await new Journey().BuildAsync("send_email");
        var client = new LazyClient(Call("c1", "send_email", new()), Say("oops"));

        var events = await j.Runtime(client).RunAsync(j.Turn("Mail."), Ct).ToListAsync(Ct);

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.BackgroundActionRequested);
        Assert.Contains("schema validation", events.First(e => e.Type == AgentRunEventType.ToolCallCompleted).Message);
        Assert.Empty(await j.H.Store.ListAsync(new BackgroundActionQuery(BackgroundHarness.Tenant), Ct));
    }

    [Fact]
    public async Task ACallTheUserMayNotMake_IsDeniedBeforeAnythingIsRecorded()
    {
        var j = await new Journey().BuildAsync("send_email");
        j.H.UserPermissions.Clear();
        j.H.UserPermissions.Add("something.else");
        var client = new LazyClient(Call("c1", "send_email", new() { ["to"] = "ana@example.com" }), Say("denied"));

        var events = await j.Runtime(client).RunAsync(j.Turn("Mail."), Ct).ToListAsync(Ct);

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.BackgroundActionRequested);
        Assert.Empty(await j.H.Store.ListAsync(new BackgroundActionQuery(BackgroundHarness.Tenant), Ct));
    }

    [Fact]
    public async Task WithoutABackgroundService_ABackgroundToolIsRefusedAndNeverRun()
    {
        var j = await new Journey().BuildAsync("send_email");
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: j.H.Agents,
            chatClientProvider: new DefaultChatClientProvider(new LazyClient(Call("c1", "send_email", new() { ["to"] = "ana@example.com" }), Say("no"))),
            runStore: j.H.Runs,
            runEventBus: j.H.Bus,
            toolRegistry: j.Registry,
            sessionStore: j.Chat,
            messageStore: j.Chat,
            authorizationService: new DefaultAuthorizationService(j.H.Access.Object));

        var events = await runtime.RunAsync(j.Turn("Mail."), Ct).ToListAsync(Ct);

        Assert.Empty(j.Mail.Sent);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.ApprovalRequested);
        Assert.True(Data(events.First(e => e.Type == AgentRunEventType.ToolCallCompleted)).GetProperty("isError").GetBoolean());
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
    }

    [Fact]
    public async Task ADeterministicPlanStep_CannotCallABackgroundTool_AndNothingIsRecordedOrRun()
    {
        var j = await new Journey().BuildAsync("send_email", "ping_host");
        var request = j.Turn("""tool-seq:ping_host|{"host":"example.com"}""") with { ExecutionMode = AgentRunExecutionMode.Deterministic };

        var events = await j.Runtime(new LazyClient(Say("unused"))).RunAsync(request, Ct).ToListAsync(Ct);

        var completed = Data(events.First(e => e.Type == AgentRunEventType.ToolCallCompleted));
        Assert.True(completed.GetProperty("isError").GetBoolean());
        var output = string.Concat(events.Where(e => e.Type == AgentRunEventType.OutputDeltaProduced).Select(e => e.Message));
        Assert.Contains("runs in the background", output);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.BackgroundActionRequested);
        Assert.Empty(await j.H.Store.ListAsync(new BackgroundActionQuery(BackgroundHarness.Tenant), Ct));
    }

    [Fact]
    public async Task ARepeatedToolCallId_ReturnsTheSameAction()
    {
        var j = await new Journey().BuildAsync("send_email");
        // The same call, replayed with the same run and call id (a resumed round), must not record a second action.
        var runId = Guid.NewGuid();
        var descriptor = (await j.Registry.GetDescriptorAsync("send_email", Ct))!;
        BackgroundActionRequest Request() => new(
            BackgroundHarness.Tenant, BackgroundHarness.User, j.Agent.Id.Value, j.Agent.Name, runId, null, null, "c1", "send_email", """{"to":"a"}""", descriptor, null);

        var first = await j.Service!.RequestAsync(Request(), Ct);
        var second = await j.Service.RequestAsync(Request(), Ct);

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Action.Id, second.Action.Id);
        Assert.Single(await j.H.Store.ListAsync(new BackgroundActionQuery(BackgroundHarness.Tenant), Ct));
    }

    [Fact]
    public async Task AStoreOutageWhileRecordingTheAction_GivesTheModelAToolError_AndTheRunContinues()
    {
        var j = await new Journey().BuildAsync("send_email");
        var failing = new Mock<IBackgroundActionService>();
        failing.Setup(s => s.RequestAsync(It.IsAny<BackgroundActionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The action store is down (password=hunter2)."));
        j.Service = failing.Object;
        var client = new LazyClient(Call("c1", "send_email", new() { ["to"] = "ana@example.com" }), Say("I could not queue it."));

        var events = await j.Runtime(client).RunAsync(j.Turn("Mail Ana."), Ct).ToListAsync(Ct);

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunFailed);
        var completed = Data(Assert.Single(events, e => e.Type == AgentRunEventType.ToolCallCompleted));
        Assert.True(completed.GetProperty("isError").GetBoolean());
        Assert.Contains("could not be queued", client.LastToolResult());
        Assert.DoesNotContain("hunter2", client.LastToolResult());
        Assert.Empty(j.Mail.Sent);
    }
}
