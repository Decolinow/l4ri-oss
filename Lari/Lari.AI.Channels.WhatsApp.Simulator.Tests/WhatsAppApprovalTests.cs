using System.Runtime.CompilerServices;
using Lari.AI.Channels.Application;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Ports;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.ChannelApprovals;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Lari.AI.Channels.WhatsApp.Simulator.Tests;

/// <summary>A paused run of the in-memory runtime, approved through the simulator and the real webhook.</summary>
public sealed class WhatsAppApprovalTests
{
    private const string Tool = "SaveNote";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ARefusal_IsAnsweredWithOneMessage()
    {
        await using var host = await Host.StartAsync();
        var prompt = await host.AskAsync();

        await host.TapAsync(prompt, 1);

        var replies = host.Engine.Conversation(host.Phone.Id)!.Where(m => !m.Inbound).Skip(1).ToArray();
        Assert.Equal("Nada foi gravado.", Assert.Single(replies).Text);
        Assert.Equal(0, host.Invoker.Calls);
    }

    [Fact]
    public async Task ARefusal_WhoseRunThenFails_IsStillAnsweredWithOneMessage()
    {
        await using var host = await Host.StartAsync(failsAfterTheCall: true);
        var prompt = await host.AskAsync();

        await host.TapAsync(prompt, 1);

        var replies = host.Engine.Conversation(host.Phone.Id)!.Where(m => !m.Inbound).Skip(1).ToArray();
        Assert.Equal("Nada foi gravado.", Assert.Single(replies).Text);
    }

    [Fact]
    public async Task ARefusal_AfterWhichTheRunAsksAgain_SendsTheNewPrompt()
    {
        await using var host = await Host.StartAsync(asksAgain: true);
        var prompt = await host.AskAsync();

        await host.TapAsync(prompt, 1);

        var replies = host.Engine.Conversation(host.Phone.Id)!.Where(m => !m.Inbound).Skip(1).ToArray();
        Assert.Equal(2, replies.Length);
        Assert.Contains(replies, m => m.Text == "Nada foi gravado.");
        Assert.Equal(0, host.Invoker.Calls);
    }

    [Fact]
    public async Task APause_SendsThreeButtons_AndApprovingRunsOnce_AndTheAnswerComesBack()
    {
        await using var host = await Host.StartAsync();

        var prompt = await host.AskAsync();
        Assert.Equal(["Aprovar", "Recusar", "Ver detalhes"], prompt.Buttons.Select(b => b.Title));
        await host.TapAsync(prompt, 2);
        Assert.Equal(0, host.Invoker.Calls);

        await host.TapAsync(prompt, 0);
        await host.Engine.RepeatLastAsync(Ct);
        await host.SettleAsync();

        Assert.Equal(1, host.Invoker.Calls);
        var texts = host.Engine.Conversation(host.Phone.Id)!.Where(m => !m.Inbound).Select(m => m.Text).ToList();
        Assert.Contains("Gravado.", texts);
        Assert.Contains("done", texts);
    }

    [Fact]
    public async Task AnOldReply_DoesNotDecide_AndAConsoleDecisionIsTold()
    {
        await using var host = await Host.StartAsync();
        await host.AskAsync();
        host.Clock.Advance(TimeSpan.FromMinutes(20));

        await host.Engine.SendStaleAsync(host.Phone.Id, "sim", Ct);
        await host.SettleAsync();
        Assert.Equal(0, host.Invoker.Calls);

        var waiting = Assert.Single(await host.Runs.ListByStateAsync(
            "default", AgentRunState.WaitingForApproval, host.Phone.Number, 10, 0, Ct));
        await host.Services.GetRequiredService<IToolDecisionService>()
            .DecideAsync(new ToolDecision(waiting, "call-1", "default", "admin-1", Approve: false), Ct);

        Assert.Contains(host.Engine.Conversation(host.Phone.Id)!,
            m => m.Text == new ChannelApprovalOptions().DecidedElsewhereMessage);
        Assert.Equal(0, host.Invoker.Calls);
    }

    [Fact]
    public async Task AMediumTool_WaitsForTheCode_ThenRuns()
    {
        await using var host = await Host.StartAsync(ChannelApprovalRisk.Medium);
        var prompt = await host.AskAsync();

        await host.TapAsync(prompt, 0);
        Assert.Equal(0, host.Invoker.Calls);
        await host.Engine.SendAsync(new SimulatedInbound(host.Phone.Id, "text", host.Code()), Ct);
        await host.SettleAsync();

        Assert.Equal(1, host.Invoker.Calls);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class Host(WebApplication app, ManualClock clock, CountingInvoker invoker, string secret) : IAsyncDisposable
    {
        public IServiceProvider Services => app.Services;

        public ManualClock Clock => clock;

        public CountingInvoker Invoker => invoker;

        public WhatsAppSimulatorEngine Engine => Services.GetRequiredService<WhatsAppSimulatorEngine>();

        public IRunStore Runs => Services.GetRequiredService<IRunStore>();

        public SimulatedPhone Phone { get; private set; } = null!;

        public string Code() => Totp.ComputeCode(secret, clock.GetUtcNow());

        public static async Task<Host> StartAsync(ChannelApprovalRisk risk = ChannelApprovalRisk.Low, bool failsAfterTheCall = false, bool asksAgain = false)
        {
            var clock = new ManualClock();
            var invoker = new CountingInvoker();
            var secret = Totp.GenerateSecret();
            var users = new InMemoryUserAccessStore();
            var profile = new UserAccessProfile(
                "user-1", "default", "u@example.test", "U", [], [], true, clock.GetUtcNow(), clock.GetUtcNow());
            await users.UpsertAsync(new UserAccessAccount(profile, "h", "s", 1)
            {
                MfaEnabled = true,
                MfaSecret = new EncryptedValue(secret, "iv")
            }, Ct);

            var descriptor = new ToolDescriptor(Tool, "Saves a note", []) { Risk = ToolRisk.Write, RequiresApproval = true };
            var agent = AgentDefinitions.CreateDefault("Notes", "Saves notes.", "System Prompt") with { Tools = [descriptor] };
            var agents = new InMemoryAgentRegistry();
            agents.Register(agent);
            var chat = new InMemoryChatStore();
            var runs = new InMemoryRunStore();
            var bus = new InMemoryRunEventBus();
            var runtime = new InMemoryAgentRuntime(
                agentRegistry: agents,
                chatClientProvider: new DefaultChatClientProvider(new ScriptedChatClient(failsAfterTheCall, asksAgain)),
                toolInvoker: invoker,
                runStore: runs,
                runEventBus: bus,
                sessionStore: chat,
                messageStore: chat);

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:whatsapp:Mode"] = "simulator",
                ["Modules:whatsapp:AppSecret"] = "test-app-secret",
                ["Modules:whatsapp:RouterAgentId"] = agent.Id.Value.ToString(),
            });
            builder.Services.AddSingleton<IModuleRegistry>(new InMemoryModuleRegistry([]));
            builder.Services.AddSingleton<IModuleEnablementStore, InMemoryModuleEnablementStore>();
            builder.Services.AddLariStorageLocal(builder.Configuration);
            builder.Services.AddAuthorization();
            builder.Services.AddWhatsApp(builder.Configuration);
            builder.Services.AddWhatsAppSimulator();
            builder.Services.AddSingleton<TimeProvider>(clock);

            var options = new ChannelApprovalOptions
            {
                Enabled = true, Tenants = ["*"], Tools = [Tool], ConsoleUrl = "https://console.example.test/"
            };
            options.ToolRisks[Tool] = risk;
            builder.Services.AddSingleton(options);
            builder.Services.AddSingleton<IAgentRuntime>(runtime);
            builder.Services.AddSingleton<IRunStore>(runs);
            builder.Services.AddSingleton<IRunEventBus>(bus);
            builder.Services.AddSingleton<IToolRegistry>(new Registry(descriptor));
            builder.Services.AddSingleton<IEffectiveAccessResolver>(new Access());
            builder.Services.AddSingleton<IApprovalPromptRenderer>(new Renderer());
            builder.Services.AddSingleton<IChannelSenderLinkStore>(new InMemoryChannelSenderLinkStore());
            builder.Services.AddSingleton<IChannelApprovalPromptStore>(new InMemoryChannelApprovalPromptStore());
            builder.Services.AddSingleton(new ChannelStepUpVerifier(
                users, new PlainEncryption(), new InMemoryLoginAttemptStore(clock), clock));
            builder.Services.AddSingleton<ChannelApprovalCoordinator>();
            builder.Services.AddSingleton<ChannelApprovalReplyHandler>();
            builder.Services.AddSingleton<IToolDecisionService>(provider => new ToolDecisionService(
                runtime, runs, new Resumer(runtime), provider.GetRequiredService<IToolRegistry>(),
                new InMemorySecurityAuditStore(),
                observers: [new ChannelApprovalDecisionObserver(
                    provider.GetRequiredService<IChannelApprovalPromptStore>(), clock,
                    provider.GetRequiredService<Lari.AI.Channels.Ports.IChannelOutboundSender>(), options)]));
            // The test takes the worker steps itself.
            foreach (var hosted in builder.Services.Where(d => d.ServiceType == typeof(IHostedService)
                         && d.ImplementationType?.Namespace?.StartsWith("Lari.", StringComparison.Ordinal) == true).ToArray())
            {
                builder.Services.Remove(hosted);
            }

            var app = builder.Build();
            app.MapWhatsAppWebhooks();
            app.MapWhatsAppSimulator();
            await app.StartAsync(Ct);
            return new Host(app, clock, invoker, secret);
        }

        public async Task<SimulatedMessage> AskAsync()
        {
            Phone = Engine.AddPhone("Ana");
            await Services.GetRequiredService<IChannelSenderLinkStore>().TryAddAsync(new ChannelSenderLink
            {
                Id = Guid.CreateVersion7(), TenantId = "default", Channel = "whatsapp",
                ChannelAccountId = Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Configuration.WhatsAppOptions>>()
                    .Value.PhoneNumberId!,
                SenderId = ChannelSenderLink.NormalizeSender(Phone.Number), UserId = "user-1", CreatedBy = "admin-1",
                CreatedAt = clock.GetUtcNow()
            }, Ct);
            await Engine.SendAsync(new SimulatedInbound(Phone.Id, "text", "salve"), Ct);
            await SettleAsync();
            return Assert.Single(Engine.Conversation(Phone.Id)!, m => !m.Inbound);
        }

        public async Task TapAsync(SimulatedMessage prompt, int index)
        {
            var button = prompt.Buttons[index];
            await Engine.SendAsync(new SimulatedInbound(Phone.Id, "button_reply", button.Title, prompt.Id, button.Id), Ct);
            await SettleAsync();
        }

        public async Task SettleAsync()
        {
            clock.Advance(TimeSpan.FromSeconds(3));
            await Services.GetRequiredService<WhatsAppInboxWorker>().ProcessInboxAsync(100, Ct);
            await Services.GetRequiredService<WhatsAppOutboxDispatcher>().DispatchDueAsync(100, Ct);
        }

        public async ValueTask DisposeAsync() => await app.DisposeAsync();
    }

    private sealed class PlainEncryption : ISecretEncryptionService
    {
        public (string EncryptedValue, string Iv) Encrypt(string plainText) => (plainText, "iv");

        public string Decrypt(string encryptedValue, string iv) => encryptedValue;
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
        public void Resume(AgentRunId runId, string tenantId) => _ = runtime.ResumeAsync(runId, tenantId).ToListAsync().AsTask();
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
    private sealed class ScriptedChatClient(bool failsAfterTheCall, bool asksAgain) : IChatClient
    {
        private int _turn;

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (_turn > 0 && failsAfterTheCall)
            {
                throw new InvalidOperationException("The model is unavailable.");
            }

            var update = new ChatResponseUpdate();
            var turn = _turn++;
            update.Contents.Add(turn == 0 || (turn == 1 && asksAgain) ? new FunctionCallContent($"call-{turn + 1}", Tool) : new TextContent("done"));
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
