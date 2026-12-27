using System.Runtime.CompilerServices;
using Lari.AI.Channels.Application;
using Lari.AI.Channels.DependencyInjection;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Domain;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.ChannelSettings;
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
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.WhatsApp.Simulator.Tests;

/// <summary>
/// The whole channel against the simulator, for a team number: link, conversation, approvals by risk, and what must be
/// ignored or held. The host is composed like a real one; only the model, the tool and the clock are fakes.
/// </summary>
public sealed class WhatsAppEndToEndTests
{
    private const string Tool = "SaveNote";
    private const string Tenant = "default";
    private const string User = "user-1";
    private const string ConsoleUrl = "https://console.example.test";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ANumberSpeaksOnlyAfterItsCode_AndStopsAfterParar()
    {
        await using var host = await Host.StartAsync();
        var code = await host.AuthorizeAsync();

        await host.SayAsync("oi");
        Assert.Empty(host.Received);
        Assert.Equal(0, host.Model.Turns);

        await host.SayAsync(code.Message);
        Assert.Equal(new ChannelLinkOptions().ConfirmedMessage, Assert.Single(host.Received).Text);
        Assert.Equal(0, host.Model.Turns);

        await host.SayAsync("PARAR");
        Assert.Equal(new ChannelLinkOptions().LeftMessage, host.Received[^1].Text);

        await host.SayAsync("oi");
        Assert.Equal(2, host.Received.Count);
        Assert.Equal(0, host.Model.Turns);
    }

    [Fact]
    public async Task ALinkedNumber_GetsTheAnswer_DeliveredAndRead()
    {
        await using var host = await Host.StartAsync();
        await host.LinkAsync();

        await host.SayAsync("oi");

        Assert.Equal(1, host.Model.Turns);
        Assert.Equal("done", host.Received[^1].Text);
        Assert.Equal("read", host.Received[^1].Status);
        Assert.All(host.Outbox, entry => Assert.Equal(OutboxEntryStatus.Read, entry.Status));
    }

    [Fact]
    public async Task ALowRiskCall_RunsOnTheButton_AndTheAnswerComesBack()
    {
        await using var host = await Host.StartAsync(ChannelApprovalRisk.Low);
        await host.LinkAsync();

        var prompt = await host.AskForTheToolAsync();
        Assert.Equal(["Aprovar", "Recusar", "Ver detalhes"], prompt.Buttons.Select(b => b.Title));
        Assert.Equal(0, host.Invoker.Calls);

        await host.TapAsync(prompt, 0);

        Assert.Equal(1, host.Invoker.Calls);
        Assert.Contains(host.Received, m => m.Text == new ChannelApprovalOptions().ApprovedMessage);
        Assert.Contains(host.Received, m => m.Text == "done");
    }

    [Fact]
    public async Task AMediumRiskCall_NeedsTheAuthenticatorCode()
    {
        await using var host = await Host.StartAsync(ChannelApprovalRisk.Medium);
        await host.LinkAsync();
        var prompt = await host.AskForTheToolAsync();

        await host.TapAsync(prompt, 0);
        Assert.Equal(new ChannelApprovalOptions().AskCodeMessage, host.Received[^1].Text);

        await host.SayAsync(host.Code() == "000000" ? "111111" : "000000");
        Assert.Equal(new ChannelApprovalOptions().WrongCodeMessage, host.Received[^1].Text);
        Assert.Equal(0, host.Invoker.Calls);

        await host.SayAsync(host.Code());
        Assert.Equal(1, host.Invoker.Calls);
    }

    [Fact]
    public async Task AHighRiskCall_IsNeverDecidedOnWhatsApp()
    {
        await using var host = await Host.StartAsync(ChannelApprovalRisk.High);
        await host.LinkAsync();

        var notice = await host.AskForTheToolAsync();
        Assert.Empty(notice.Buttons);
        Assert.Contains(ConsoleUrl + "/approvals", notice.Text, StringComparison.Ordinal);

        await host.SayAsync("sim");

        Assert.Equal(0, host.Invoker.Calls);
        Assert.Single(await host.Services.GetRequiredService<IRunStore>()
            .ListByStateAsync(Tenant, AgentRunState.WaitingForApproval, User, 10, 0, Ct));
    }

    [Fact]
    public async Task AnUnknownNumber_IsIgnoredAndCounted()
    {
        await using var host = await Host.StartAsync();
        await host.LinkAsync();

        Assert.Equal(200, await host.Engine.SendFromUnknownAsync("oi", Ct));
        await host.SettleAsync();

        Assert.Equal(0, host.Model.Turns);
        Assert.Single(host.Outbox);
        var unknown = await host.Services.GetRequiredService<IChannelUnknownSenderCounter>().GetAsync(Tenant, "whatsapp", Ct);
        Assert.Equal(1L, unknown.Messages);
    }

    [Fact]
    public async Task AForgedOldOrRepeatedWebhook_DecidesNothingMore()
    {
        await using var host = await Host.StartAsync(ChannelApprovalRisk.Low);
        await host.LinkAsync();
        var prompt = await host.AskForTheToolAsync();

        Assert.Equal(401, await host.Engine.SendBadSignatureAsync(host.Phone.Id, "sim", Ct));
        Assert.Equal(200, await host.Engine.SendStaleAsync(host.Phone.Id, "sim", Ct));
        await host.SettleAsync();
        Assert.Equal(0, host.Invoker.Calls);
        Assert.Contains(host.Received, m => m.Text.Contains("chegou tarde", StringComparison.Ordinal));

        await host.TapAsync(prompt, 0);
        var sent = host.Received.Count;
        Assert.Equal(200, await host.Engine.RepeatLastAsync(Ct));
        await host.SettleAsync();

        Assert.Equal(1, host.Invoker.Calls);
        Assert.Equal(sent, host.Received.Count);
    }

    [Fact]
    public async Task WithTheWindowClosed_TheAnswerWaitsForThePersonToWrite_AndNoTemplateGoes()
    {
        await using var host = await Host.StartAsync();
        await host.LinkAsync();

        await host.Engine.SendAsync(new SimulatedInbound(host.Phone.Id, "text", "oi"), Ct);
        await host.RunInboxAsync();
        host.Engine.AdvanceClock(TimeSpan.FromHours(25));
        await host.DeliverAsync();

        Assert.Single(host.Received);
        Assert.Contains(host.Outbox, entry => entry.HoldReason == WhatsAppSpendGuard.WindowReason);

        await host.SayAsync("voltei");

        Assert.Equal(3, host.Received.Count);
        Assert.DoesNotContain(host.Received, m => m.Type == "template");
    }

    [Fact]
    public async Task AtTheMonthlyCeiling_TheNextPaidReplyIsHeld()
    {
        await using var host = await Host.StartAsync();
        await host.LinkAsync();
        await host.Services.GetRequiredService<IWhatsAppRulesStore>().SaveAsync(
            new WhatsAppRules { TenantId = Tenant, MonthlyCap = 1.5m, FreeServiceMessages = 0, ServicePrice = 1m }, Ct);

        await host.SayAsync("oi");
        Assert.Equal(2, host.Received.Count);

        await host.SayAsync("de novo");

        Assert.Equal(2, host.Received.Count);
        Assert.Contains(host.Outbox, entry => entry.HoldReason == WhatsAppSpendGuard.CapReason);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class Host(
        WebApplication app, ManualClock clock, CountingInvoker invoker, ScriptedChatClient model, string secret) : IAsyncDisposable
    {
        public IServiceProvider Services => app.Services;

        public CountingInvoker Invoker => invoker;

        public ScriptedChatClient Model => model;

        public WhatsAppSimulatorEngine Engine => Services.GetRequiredService<WhatsAppSimulatorEngine>();

        public SimulatedPhone Phone { get; private set; } = null!;

        /// <summary>What the phone received, oldest first.</summary>
        public IReadOnlyList<SimulatedMessage> Received => Engine.Conversation(Phone.Id)!.Where(m => !m.Inbound).ToList();

        public IReadOnlyCollection<ChannelOutboxEntry> Outbox
            => ((InMemoryChannelOutboxStore)Services.GetRequiredService<IChannelOutboxStore>()).All;

        public string Code() => Totp.ComputeCode(secret, clock.GetUtcNow());

        public static async Task<Host> StartAsync(ChannelApprovalRisk risk = ChannelApprovalRisk.Low)
        {
            var clock = new ManualClock();
            var invoker = new CountingInvoker();
            var model = new ScriptedChatClient();
            var secret = Totp.GenerateSecret();
            var users = new InMemoryUserAccessStore();
            var profile = new UserAccessProfile(
                User, Tenant, "u@example.test", "U", [], [], true, clock.GetUtcNow(), clock.GetUtcNow());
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
                chatClientProvider: new DefaultChatClientProvider(model),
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
                ["Modules:whatsapp:RouterAgentId"] = agent.Id.Value.ToString(),
            });
            builder.Services.AddSingleton<IModuleRegistry>(new InMemoryModuleRegistry([]));
            builder.Services.AddSingleton<IModuleEnablementStore, InMemoryModuleEnablementStore>();
            builder.Services.AddLariStorageLocal(builder.Configuration);
            builder.Services.AddAuthorization();
            builder.Services.AddWhatsApp(builder.Configuration);
            builder.Services.AddWhatsAppSimulator();
            builder.Services.AddSingleton<TimeProvider>(clock);

            builder.Services.AddSingleton<IAgentRuntime>(runtime);
            builder.Services.AddSingleton<IRunStore>(runs);
            builder.Services.AddSingleton<IRunEventBus>(bus);
            builder.Services.AddSingleton<IToolRegistry>(new Registry(descriptor));
            builder.Services.AddSingleton<IEffectiveAccessResolver>(new Access());
            builder.Services.AddSingleton<IApprovalPromptRenderer>(new Renderer());
            builder.Services.AddSingleton<IChannelSenderLinkStore>(new InMemoryChannelSenderLinkStore());
            builder.Services.AddSingleton<IChannelApprovalPromptStore>(new InMemoryChannelApprovalPromptStore());
            builder.Services.AddSingleton<IUserAccessStore>(users);
            builder.Services.AddSingleton<ISecretEncryptionService>(new PlainEncryption());
            builder.Services.AddSingleton<ILoginAttemptStore>(new InMemoryLoginAttemptStore(clock));
            builder.Services.AddSingleton<ISecurityAuditStore>(new InMemorySecurityAuditStore());
            // Link verification comes with it, so only confirmed numbers are answered.
            builder.Services.AddLariChannelApprovals(options =>
            {
                options.Enabled = true;
                options.Tenants = ["*"];
                options.Tools = [Tool];
                options.ToolRisks[Tool] = risk;
                options.ConsoleUrl = ConsoleUrl;
            });
            builder.Services.AddSingleton<IToolDecisionService>(provider => new ToolDecisionService(
                runtime, runs, new Resumer(runtime), provider.GetRequiredService<IToolRegistry>(),
                provider.GetRequiredService<ISecurityAuditStore>(),
                observers: provider.GetServices<IToolDecisionObserver>()));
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
            return new Host(app, clock, invoker, model, secret);
        }

        /// <summary>The administrator authorizes the phone and the person takes the code from the console.</summary>
        public async Task<ChannelLinkCode> AuthorizeAsync()
        {
            Phone = Engine.AddPhone("Ana");
            var verification = Services.GetRequiredService<IChannelLinkVerification>();
            var account = Services.GetRequiredService<IOptions<WhatsAppOptions>>().Value.PhoneNumberId!;
            var link = await verification.AuthorizeAsync(Tenant, "whatsapp", account, Phone.Number, User, "admin-1", Ct);
            Assert.NotNull(link);
            // A registered number works at once; the code flow below is for links still awaiting confirmation.
            var links = Services.GetRequiredService<IChannelSenderLinkStore>();
            Assert.True(await links.TryUpdateAsync(link with { State = ChannelSenderLinkState.AwaitingConfirmation }, Ct));
            var code = await verification.CreateCodeAsync(Tenant, link.Id, User, Ct);
            Assert.NotNull(code);
            return code;
        }

        public async Task LinkAsync() => await SayAsync((await AuthorizeAsync()).Message);

        public async Task SayAsync(string text)
        {
            Assert.Equal(200, await Engine.SendAsync(new SimulatedInbound(Phone.Id, "text", text), Ct));
            await SettleAsync();
        }

        /// <summary>Asks for something that pauses on the tool and returns what the phone got about it.</summary>
        public async Task<SimulatedMessage> AskForTheToolAsync()
        {
            model.CallToolNext = true;
            await SayAsync("salve a nota");
            return Received[^1];
        }

        public async Task TapAsync(SimulatedMessage prompt, int index)
        {
            var button = prompt.Buttons[index];
            await Engine.SendAsync(new SimulatedInbound(Phone.Id, "button_reply", button.Title, prompt.Id, button.Id), Ct);
            await SettleAsync();
        }

        public async Task RunInboxAsync()
        {
            clock.Advance(TimeSpan.FromSeconds(3));
            await Services.GetRequiredService<WhatsAppInboxWorker>().ProcessInboxAsync(100, Ct);
        }

        /// <summary>Sends what is due and brings the delivery statuses back.</summary>
        public async Task DeliverAsync()
        {
            await Services.GetRequiredService<WhatsAppOutboxDispatcher>().DispatchDueAsync(100, Ct);
            clock.Advance(TimeSpan.FromSeconds(5));
            await Engine.PumpStatusesAsync(Ct);
            await Services.GetRequiredService<WhatsAppInboxWorker>().ProcessInboxAsync(100, Ct);
        }

        public async Task SettleAsync()
        {
            await RunInboxAsync();
            await DeliverAsync();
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

    /// <summary>Answers <c>done</c>; asks for the tool once when told to.</summary>
    private sealed class ScriptedChatClient : IChatClient
    {
        public bool CallToolNext { get; set; }

        /// <summary>How many times the model was asked.</summary>
        public int Turns { get; private set; }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Turns++;
            var update = new ChatResponseUpdate();
            update.Contents.Add(CallToolNext ? new FunctionCallContent("call-1", Tool) : new TextContent("done"));
            CallToolNext = false;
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
