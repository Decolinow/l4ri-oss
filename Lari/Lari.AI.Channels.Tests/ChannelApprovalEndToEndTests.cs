using System.Runtime.CompilerServices;
using System.Text.Json;
using Lari.AI.Channels.Application;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.ChannelApprovals;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Channels.Tests;

/// <summary>A paused run of the in-memory runtime, decided over a fake channel.</summary>
public sealed class ChannelApprovalEndToEndTests
{
    private const string Sender = "5511999990000";
    private const string Tool = "SaveNote";

    [Fact]
    public async Task Yes_RunsTheToolOnce_EvenWhenTheMessageArrivesTwice()
    {
        var harness = new Harness();
        await harness.OfferAsync();

        var prompt = Assert.Single(harness.Channel.Sent);
        Assert.Contains("Responda sim ou não.", prompt.Text);
        Assert.Equal(ChannelApprovalOutcome.Approved, await harness.ReplyAsync("sim", "in-1"));
        Assert.Equal(ChannelApprovalOutcome.Duplicate, await harness.ReplyAsync("sim", "in-1"));
        // A second yes after the decision is an ordinary message.
        Assert.Equal(ChannelApprovalOutcome.NotHandled, await harness.ReplyAsync("sim", "in-2"));
        await harness.ResumesAsync();

        Assert.Equal(1, harness.Invoker.Calls);
        var entry = Assert.Single(await harness.AuditAsync(SecurityAuditAction.ToolApprovalGranted));
        Assert.Contains("Via: channel:fake prompt:", entry.Detail);
        Assert.DoesNotContain("Responda", entry.Detail);
    }

    [Fact]
    public async Task No_RunsNothing()
    {
        var harness = new Harness();
        await harness.OfferAsync();

        Assert.Equal(ChannelApprovalOutcome.Rejected, await harness.ReplyAsync("não", "in-1"));
        await harness.ResumesAsync();

        Assert.Equal(0, harness.Invoker.Calls);
        Assert.Single(await harness.AuditAsync(SecurityAuditAction.ToolApprovalRejected));
    }

    [Theory]
    [InlineData("sim")]
    [InlineData("Sim.")]
    public async Task ASpokenYes_IsRefused_AndATypedOneStillWorks(string said)
    {
        var harness = new Harness();
        await harness.OfferAsync();

        Assert.Equal(ChannelApprovalOutcome.Refused, await harness.ReplyAsync(said, "in-1", origin: InputOrigin.ChannelVoiceNote));

        await harness.AssertStillWaitingAsync();
        Assert.Equal("Aprovação por áudio não vale. Toque no botão ou digite SIM.", harness.Channel.Sent[^1].Text);
        Assert.Single(await harness.AuditAsync(SecurityAuditAction.ChannelApprovalRefused));
        Assert.Equal(ChannelApprovalOutcome.Approved, await harness.ReplyAsync("sim", "in-2"));
        await harness.ResumesAsync();
        Assert.Equal(1, harness.Invoker.Calls);
    }

    [Fact]
    public async Task ADecisionFromVoice_NeverApproves()
    {
        var harness = new Harness();
        await harness.OfferAsync();

        var result = await harness.Decisions.DecideAsync(
            new ToolDecision(await harness.RunAsync(), "call-1", string.Empty, "admin-1", Approve: true)
            {
                MayApprovePrivileged = true,
                InputOrigin = InputOrigin.VoiceTranscript
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(ToolDecisionStatus.Forbidden, result.Status);
        await harness.AssertStillWaitingAsync();
    }

    [Fact]
    public async Task AfterTheWindow_NothingRuns()
    {
        var harness = new Harness();
        await harness.OfferAsync();
        harness.Clock.Now += TimeSpan.FromMinutes(61);

        Assert.Equal(ChannelApprovalOutcome.Expired, await harness.ReplyAsync("sim", "in-1"));

        await harness.AssertStillWaitingAsync();
    }

    [Fact]
    public async Task ADecisionInTheConsole_ClosesThePrompt()
    {
        var harness = new Harness();
        await harness.OfferAsync();

        var run = await harness.RunAsync();
        var result = await harness.Decisions.DecideAsync(
            new ToolDecision(run, "call-1", string.Empty, "admin-1", Approve: false), TestContext.Current.CancellationToken);

        Assert.Equal(ToolDecisionStatus.Ok, result.Status);
        Assert.Equal(ChannelApprovalOutcome.AlreadyDecided, await harness.ReplyAsync("sim", "in-1"));
        await harness.ResumesAsync();
        Assert.Equal(0, harness.Invoker.Calls);
    }

    [Theory]
    [InlineData("5511888880000", "sim")]
    [InlineData(Sender, "talvez")]
    public async Task AnotherSenderOrAnUnclearReply_DecidesNothing(string sender, string text)
    {
        var harness = new Harness();
        await harness.OfferAsync();

        Assert.NotEqual(ChannelApprovalOutcome.Approved, await harness.ReplyAsync(text, "in-1", sender));

        await harness.AssertStillWaitingAsync();
    }

    [Fact]
    public async Task AQuoteOfAnotherMessage_OrAnOlderMessage_DecidesNothing()
    {
        var harness = new Harness();
        await harness.OfferAsync();

        Assert.Equal(ChannelApprovalOutcome.Refused, await harness.ReplyAsync("sim", "in-1", quoted: "something-else"));
        Assert.Equal(ChannelApprovalOutcome.Refused,
            await harness.ReplyAsync("sim", "in-2", occurredAt: harness.Clock.Now.AddMinutes(-5)));

        await harness.AssertStillWaitingAsync();
        Assert.Equal(2, (await harness.AuditAsync(SecurityAuditAction.ChannelApprovalRefused)).Count);
    }

    [Fact]
    public async Task ARevokedLink_DecidesNothing()
    {
        var harness = new Harness();
        await harness.OfferAsync();
        var link = Assert.Single(await harness.Links.ListAsync(string.Empty, TestContext.Current.CancellationToken));
        await harness.Links.RevokeAsync(string.Empty, link.Id, "admin-1", harness.Clock.Now, TestContext.Current.CancellationToken);

        Assert.Equal(ChannelApprovalOutcome.Refused, await harness.ReplyAsync("sim", "in-1"));

        await harness.AssertStillWaitingAsync();
    }

    [Fact]
    public async Task WhereASecondPersonIsRequired_TheRequesterCanOnlyReject()
    {
        var harness = new Harness(secondPerson: true);
        await harness.OfferAsync();

        Assert.Equal(ChannelApprovalOutcome.Refused, await harness.ReplyAsync("sim", "in-1"));
        await harness.AssertStillWaitingAsync();
        Assert.Equal(ChannelApprovalOutcome.Rejected, await harness.ReplyAsync("não", "in-2"));
    }

    [Theory]
    [InlineData(false, ToolRisk.Write, true)]
    [InlineData(true, ToolRisk.Destructive, true)]
    [InlineData(true, ToolRisk.Privileged, true)]
    [InlineData(true, ToolRisk.Write, false)]
    public async Task WithoutTheSwitchTheRiskOrTheToolList_NothingIsSent(bool enabled, ToolRisk risk, bool listed)
    {
        var harness = new Harness(enabled: enabled, risk: risk, listed: listed);

        Assert.False(await harness.TryOfferAsync());

        Assert.Empty(harness.Channel.Sent);
    }

    [Fact]
    public async Task AFailedSend_LeavesNothingToAnswer()
    {
        var harness = new Harness();
        harness.Channel.Fails = true;

        Assert.False(await harness.TryOfferAsync());
        harness.Channel.Fails = false;
        await harness.ReplyAsync("sim", "in-1");

        await harness.AssertStillWaitingAsync();
    }

    [Fact]
    public async Task AMediumTool_RunsOnlyAfterTheAuthenticatorCode()
    {
        var harness = new Harness(toolClass: ChannelApprovalRisk.Medium);
        await harness.EnrollAsync();
        await harness.OfferAsync();

        Assert.Equal(ChannelApprovalOutcome.AwaitingCode, await harness.ReplyAsync("sim", "in-1"));
        await harness.AssertStillWaitingAsync();
        var code = harness.Code();
        Assert.Equal(ChannelApprovalOutcome.Approved, await harness.ReplyAsync(code, "in-2"));
        Assert.Equal(ChannelApprovalOutcome.Duplicate, await harness.ReplyAsync(code, "in-2"));
        await harness.ResumesAsync();

        Assert.Equal(1, harness.Invoker.Calls);
    }

    // Medium without an authenticator goes to the console like high.
    [Theory]
    [InlineData(ChannelApprovalRisk.Medium)]
    [InlineData(ChannelApprovalRisk.High)]
    public async Task WhatAReplyCannotDecide_GetsOnlyTheConsoleLink(ChannelApprovalRisk toolClass)
    {
        var harness = new Harness(toolClass: toolClass, consoleUrl: "https://console.example.test/");

        Assert.True(await harness.TryOfferAsync());

        var notice = Assert.Single(harness.Channel.Sent);
        Assert.Contains("https://console.example.test/approvals", notice.Text);
        Assert.Null(notice.InteractiveButtons);
        await harness.ReplyAsync("sim", "in-1");
        await harness.AssertStillWaitingAsync();
    }

    private sealed class Harness
    {
        private readonly InMemoryUserAccessStore _users = new();
        private readonly string _secret = Totp.GenerateSecret();
        private readonly InMemoryRunStore _runStore = new();
        private readonly InMemoryAgentRuntime _runtime;
        private readonly AgentDefinition _agent;
        private readonly InMemorySecurityAuditStore _audit = new();
        private readonly Resumer _resumer;
        private readonly ChannelApprovalCoordinator _coordinator;
        private readonly ChannelApprovalReplyHandler _handler;
        private AgentRunId _runId = null!;

        public Harness(
            bool enabled = true, ToolRisk risk = ToolRisk.Write, bool listed = true, bool secondPerson = false,
            ChannelApprovalRisk toolClass = ChannelApprovalRisk.Low, string? consoleUrl = null)
        {
            var descriptor = new ToolDescriptor(Tool, "Saves a note", []) { Risk = risk, RequiresApproval = true };
            _agent = AgentDefinitions.CreateDefault("Notes", "Saves notes.", "System Prompt") with { Tools = [descriptor] };
            var agents = new InMemoryAgentRegistry();
            agents.Register(_agent);
            var chat = new InMemoryChatStore();
            var bus = new InMemoryRunEventBus();
            _runtime = new InMemoryAgentRuntime(
                agentRegistry: agents,
                chatClientProvider: new DefaultChatClientProvider(new ScriptedChatClient()),
                toolInvoker: Invoker,
                runStore: _runStore,
                runEventBus: bus,
                sessionStore: chat,
                messageStore: chat);
            _resumer = new Resumer(_runtime);

            var options = new ChannelApprovalOptions
            {
                Enabled = enabled, Tenants = ["*"], Tools = listed ? [Tool] : [], ConsoleUrl = consoleUrl
            };
            options.ToolRisks[Tool] = toolClass;
            var stepUp = new ChannelStepUpVerifier(_users, new PlainEncryption(), new InMemoryLoginAttemptStore(Clock), Clock);
            var prompts = new InMemoryChannelApprovalPromptStore();
            var approvals = new ToolApprovalOptions { SecondPersonTenants = secondPerson ? ["*"] : [] };
            _coordinator = new ChannelApprovalCoordinator(
                options, prompts, Links, _runStore, [new Renderer()], new Registry(descriptor), new Access(), Channel, approvals, Clock, stepUp);
            Decisions = new ToolDecisionService(
                _runtime, _runStore, _resumer, new Registry(descriptor), _audit,
                observers: [new ChannelApprovalDecisionObserver(prompts, Clock)]);
            _handler = new ChannelApprovalReplyHandler(options, _coordinator, prompts, Links, Decisions, _audit, Clock, stepUp);
        }

        public CountingInvoker Invoker { get; } = new();
        public FakeChannel Channel { get; } = new();
        public InMemoryChannelSenderLinkStore Links { get; } = new();
        public TestClock Clock { get; } = new();
        public ToolDecisionService Decisions { get; }

        public string Code() => Totp.ComputeCode(_secret, Clock.Now);

        public async Task EnrollAsync()
        {
            var profile = new UserAccessProfile("user-1", string.Empty, "u@example.test", "U", [], [], true, Clock.Now, Clock.Now);
            await _users.UpsertAsync(new UserAccessAccount(profile, "h", "s", 1)
            {
                MfaEnabled = true,
                MfaSecret = new EncryptedValue(_secret, "iv")
            }, TestContext.Current.CancellationToken);
        }

        public async Task<bool> TryOfferAsync()
        {
            var token = TestContext.Current.CancellationToken;
            var events = await _runtime.RunAsync(
                    new AgentRunRequest(_agent.Id, "save it") { TenantId = string.Empty, SessionId = Guid.NewGuid().ToString(), UserId = Sender },
                    cancellationToken: token)
                .ToListAsync(token);
            _runId = events[0].RunId;
            await Links.TryAddAsync(new ChannelSenderLink
            {
                Id = Guid.CreateVersion7(), TenantId = string.Empty, Channel = "fake", ChannelAccountId = "account",
                SenderId = Sender, UserId = "user-1", CreatedBy = "admin-1", CreatedAt = Clock.Now
            }, token);
            return await _coordinator.TryOfferAsync(
                new ChannelApprovalOffer(string.Empty, "fake", "account", "conversation", Sender, _runId), token);
        }

        public async Task OfferAsync() => Assert.True(await TryOfferAsync());

        public Task<ChannelApprovalOutcome> ReplyAsync(
            string text, string messageId, string sender = Sender, string? quoted = null, DateTimeOffset? occurredAt = null,
            InputOrigin origin = InputOrigin.Typed)
            => _handler.TryHandleAsync(
                new InboundChannelMessage(string.Empty, "fake", "account", "conversation", messageId, sender, null,
                    ChannelMessageType.Text, text, occurredAt ?? Clock.Now, quoted, [], JsonDocument.Parse("{}"))
                {
                    InputOrigin = origin
                },
                TestContext.Current.CancellationToken);

        public async Task<AgentRun> RunAsync()
            => (await _runStore.GetAsync(_runId, string.Empty, TestContext.Current.CancellationToken))!;

        public async Task AssertStillWaitingAsync()
        {
            Assert.Equal(AgentRunState.WaitingForApproval, (await RunAsync()).State);
            Assert.Equal(0, Invoker.Calls);
        }

        public Task ResumesAsync() => Task.WhenAll(_resumer.Tasks);

        public async Task<IReadOnlyList<SecurityAuditEntry>> AuditAsync(SecurityAuditAction action)
            => [.. (await _audit.ListAsync(string.Empty, null, 100, TestContext.Current.CancellationToken)).Where(entry => entry.Action == action)];
    }

    private sealed class PlainEncryption : ISecretEncryptionService
    {
        public (string EncryptedValue, string Iv) Encrypt(string plainText) => (plainText, "iv");

        public string Decrypt(string encryptedValue, string iv) => encryptedValue;
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeChannel : IChannelOutboundSender
    {
        public List<OutboundChannelMessage> Sent { get; } = [];
        public bool Fails { get; set; }

        public Task<OutboundSendResult> SendAsync(OutboundChannelMessage message, CancellationToken cancellationToken)
        {
            if (Fails) return Task.FromResult(OutboundSendResult.Failure("500", "down"));
            Sent.Add(message);
            return Task.FromResult(OutboundSendResult.Success($"out-{Sent.Count}"));
        }
    }

    private sealed class CountingInvoker : IToolInvoker
    {
        public int Calls;

        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "saved"));
        }
    }

    private sealed class Resumer(InMemoryAgentRuntime runtime) : IDecidedRunResumer
    {
        public List<Task> Tasks { get; } = [];

        public void Resume(AgentRunId runId, string tenantId)
            => Tasks.Add(runtime.ResumeAsync(runId, tenantId).ToListAsync().AsTask());
    }

    private sealed class Renderer : IApprovalPromptRenderer
    {
        public string ToolName => Tool;
        public string? Render(string argumentsJson, System.Globalization.CultureInfo culture) => $"Salvar a nota: {argumentsJson}";
    }

    private sealed class Registry(ToolDescriptor descriptor) : IToolRegistry
    {
        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(ToolQuery query, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<ToolDescriptor>>([descriptor]);

        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(ToolQuery query, string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<ToolDescriptor>>([descriptor]);

        public ValueTask<ToolDescriptor?> GetDescriptorAsync(string name, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<ToolDescriptor?>(name == descriptor.Name ? descriptor : null);

        public ValueTask<ToolDescriptor?> GetDescriptorAsync(string name, string tenantId, CancellationToken cancellationToken = default)
            => GetDescriptorAsync(name, cancellationToken);
    }

    private sealed class Access : IEffectiveAccessResolver
    {
        public ValueTask<EffectiveAccess?> ResolveAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<EffectiveAccess?>(new EffectiveAccess(userId, tenantId, "u@example.test", "U", "u", [], [], [], []));
    }

    /// <summary>Asks for the tool once, then answers.</summary>
    private sealed class ScriptedChatClient : IChatClient
    {
        private int _turn;

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var update = new ChatResponseUpdate();
            update.Contents.Add(_turn++ == 0 ? new FunctionCallContent("call-1", Tool) : new TextContent("done"));
            yield return update;
            await Task.Yield();
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
