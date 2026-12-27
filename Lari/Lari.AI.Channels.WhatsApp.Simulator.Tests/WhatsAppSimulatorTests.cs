using System.Net;
using System.Runtime.CompilerServices;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Lari.AI.Runtime.Voice;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.ChannelSettings;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Domain;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Channels.WhatsApp.Tests.Application.Fakes;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.WhatsApp.Simulator.Tests;

public sealed class WhatsAppSimulatorTests
{
    private const string Prefix = "/api/admin/channels/whatsapp/simulator";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AMessageTakesTheRealPath_AndTheAnswerIsDeliveredAndRead()
    {
        await using var host = await Host.StartAsync();
        var phone = host.Engine.AddPhone("Ana");

        Assert.Equal(200, await host.Engine.SendAsync(new SimulatedInbound(phone.Id, "text", "oi"), Ct));
        await host.SettleAsync();

        var answer = Assert.Single(host.Engine.Conversation(phone.Id)!, m => !m.Inbound);
        Assert.Equal("resposta", answer.Text);
        Assert.Equal("read", answer.Status);
        Assert.Equal(OutboxEntryStatus.Read, Assert.Single(host.Outbox).Status);
        Assert.Equal(1, host.Engine.Spend.Delivered["service"]);
        Assert.Equal(1, host.Engine.Spend.FreeServiceUsed);
        Assert.Empty(host.Network.Requests);
        Assert.DoesNotContain(host.Engine.Timeline, step => step.Payload.Contains(phone.Number, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AVoiceNoteStartsARun_AndOnlyTextComesBackByDefault()
    {
        await using var host = await Host.StartAsync();
        var phone = host.Engine.AddPhone("Ana");

        await host.Engine.SendAsync(Voice(phone.Id, "que horas são"), Ct);
        await host.SettleAsync();

        Assert.Equal("que horas são", host.Agent.LastRequest!.Input);
        Assert.Equal(InputOrigin.ChannelVoiceNote, host.Agent.LastRequest.InputOrigin);
        var answer = Assert.Single(host.Engine.Conversation(phone.Id)!, m => !m.Inbound);
        Assert.Equal("text", answer.Type);
        Assert.Equal(1, host.Engine.Spend.Delivered["service"]);
    }

    [Fact]
    public async Task WithAudioTurnedOn_TheReplyAlsoGoesAsAudio_MeteredOnce()
    {
        await using var host = await Host.StartAsync();
        var phone = host.Engine.AddPhone("Ana");
        await host.Services.GetRequiredService<IVoiceSettingsStore>().SavePreferencesAsync(
            host.Tenant, phone.Number, new VoicePreferences { ReplyWithAudioOnChannels = true }, Ct);

        await host.Engine.SendAsync(Voice(phone.Id, "oi"), Ct);
        await host.SettleAsync();

        var replies = host.Engine.Conversation(phone.Id)!.Where(m => !m.Inbound).Select(m => m.Type).ToArray();
        Assert.Equal(["text", "audio"], replies);
        Assert.Equal(2, host.Engine.Spend.Delivered["service"]);
        var spend = await host.Services.GetRequiredService<WhatsAppSpendGuard>().GetSpendAsync(host.Tenant, Ct);
        Assert.Equal(2, spend.FreeServiceUsed);
    }

    [Fact]
    public async Task ARefusedVoiceNoteIsAnsweredWithTheLimit_AndStartsNoRun()
    {
        await using var host = await Host.StartAsync();
        var phone = host.Engine.AddPhone("Ana");

        await host.Engine.SendAsync(Voice(phone.Id, FakeVoice.TooLong), Ct);
        await host.SettleAsync();

        Assert.Null(host.Agent.LastRequest);
        var answer = Assert.Single(host.Engine.Conversation(phone.Id)!, m => !m.Inbound);
        Assert.Contains("300 segundos", answer.Text, StringComparison.Ordinal);
    }

    private static SimulatedInbound Voice(string phoneId, string said)
        => new(phoneId, "audio", null, Media: Encoding.UTF8.GetBytes(said));

    /// <summary>The audio is its own transcript; a reply is a few bytes of ogg.</summary>
    private sealed class FakeVoice : IVoiceInputService, IVoiceReplyService
    {
        public const string TooLong = "too long";

        public Task<VoiceTranscript> TranscribeAsync(VoiceInputRequest request, CancellationToken cancellationToken = default)
        {
            var said = Encoding.UTF8.GetString(request.Audio);
            return said == TooLong
                ? throw new VoiceRefusedException(VoiceRefusalReason.AudioTooLong, "Too long.") { Limit = 300 }
                : Task.FromResult(new VoiceTranscript(said, request.Kind.ToInputOrigin(), 2, "local", true));
        }

        public async IAsyncEnumerable<VoiceReplySegment> SynthesizeAsync(
            VoiceReplyRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return new VoiceReplySegment(0, request.Text, new byte[] { 1, 2, 3 }, "audio/ogg", "local", true)
            {
                IsLast = true
            };
        }
    }

    [Fact]
    public async Task Attacks_HaveTheExpectedResult()
    {
        await using var host = await Host.StartAsync();
        var phone = host.Engine.AddPhone("Ana");
        await host.Engine.SendAsync(new SimulatedInbound(phone.Id, "text", "oi"), Ct);
        await host.SettleAsync();

        Assert.Equal(200, await host.Engine.RepeatLastAsync(Ct));
        await host.SettleAsync();
        Assert.Single(host.Outbox);

        Assert.Equal(401, await host.Engine.SendBadSignatureAsync(phone.Id, "oi", Ct));
        Assert.Equal(200, await host.Engine.SendStaleAsync(phone.Id, "velha", Ct));
        Assert.Equal(200, await host.Engine.SendFromUnknownAsync("oi", Ct));
        Assert.Equal(200, await host.Engine.SendQuotingOtherAsync(phone.Id, "sim", Ct));
        Assert.All(await host.Engine.SendBurstAsync(phone.Id, 50, Ct), status => Assert.Equal(200, status));
        Assert.Empty(host.Network.Requests);
    }

    [Fact]
    public async Task AClosedWindowHoldsTheAnswer_AndATemplateStillGoes()
    {
        await using var host = await Host.StartAsync();
        var phone = host.Engine.AddPhone("Ana");
        host.Engine.SetTemplate(new SimulatedTemplate("lari_aviso", "APPROVED", "utility"));
        await host.Engine.SendAsync(new SimulatedInbound(phone.Id, "text", "oi"), Ct);
        host.Engine.AdvanceClock(TimeSpan.FromHours(25));
        await host.SettleAsync();

        Assert.DoesNotContain(host.Engine.Conversation(phone.Id)!, m => !m.Inbound);
        var client = host.Services.GetRequiredService<WhatsAppCloudApiClient>();
        var refused = await Assert.ThrowsAsync<WhatsAppCloudApiException>(
            () => client.SendTextAsync(phone.Number, "fora da janela", null, Ct));
        Assert.Contains("131047", refused.ResponseBody, StringComparison.Ordinal);
        await client.SendTemplateAsync(phone.Number, "lari_aviso", null, null, null, null, Ct);
        Assert.Contains(host.Engine.Conversation(phone.Id)!, m => m.Type == "template");
    }

    [Theory]
    [InlineData(4, 5, 10)]
    [InlineData(1, 21, 10)]
    [InlineData(1, 5, 1025)]
    public async Task ALimitOfMetaIsRefused(int buttons, int titleLength, int bodyLength)
    {
        await using var host = await Host.StartAsync();
        var phone = host.Engine.AddPhone("Ana");
        await host.Engine.SendAsync(new SimulatedInbound(phone.Id, "text", "oi"), Ct);
        var payload = JsonSerializer.Serialize(new
        {
            to = phone.Number,
            type = "interactive",
            interactive = new
            {
                type = "button",
                body = new { text = new string('a', bodyLength) },
                action = new
                {
                    buttons = Enumerable.Range(0, buttons)
                        .Select(i => new { type = "reply", reply = new { id = $"b{i}", title = new string('b', titleLength) } })
                }
            }
        });
        using var http = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(WhatsAppCloudApiClient));
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var response = await http.PostAsync("https://graph.whatsapp-simulator.invalid/v23.0/1/messages", content, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("131009", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task InMetaMode_TheRoutesDoNotExist_AndTheSecretsAreKept()
    {
        await using var host = await Host.StartAsync("meta");

        using var response = await host.Http.GetAsync(Prefix + "/state", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("test-app-secret", host.Services.GetRequiredService<IOptions<WhatsAppOptions>>().Value.AppSecret);
    }

    [Fact]
    public async Task SavingTheMetaModeTurnsTheSimulatorOff()
    {
        await using var host = await Host.StartAsync();
        var store = host.Services.GetRequiredService<IWhatsAppSettingsStore>();
        var tenant = host.Services.GetRequiredService<IOptions<WhatsAppOptions>>().Value.TenantId;

        await store.TrySaveAsync(new WhatsAppTenantSettings { TenantId = tenant, Mode = WhatsAppMode.Meta }, Ct);

        var gate = host.Services.GetRequiredService<IWhatsAppSimulatorGate>();
        Assert.False(await gate.RefreshAsync(Ct));
        Assert.False(gate.IsEnabled);

        await store.TrySaveAsync(new WhatsAppTenantSettings { TenantId = tenant, Mode = WhatsAppMode.Simulator }, Ct);
        Assert.True(await gate.RefreshAsync(Ct));
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>Stands where the network would be: any request that gets here left the simulator.</summary>
    private sealed class NoNetwork : HttpMessageHandler
    {
        public List<Uri?> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }

    private sealed class Host(WebApplication app, ManualClock clock, NoNetwork network) : IAsyncDisposable
    {
        public IServiceProvider Services => app.Services;

        public NoNetwork Network => network;

        public FakeAgentRuntime Agent => (FakeAgentRuntime)Services.GetRequiredService<IAgentRuntime>();

        public string Tenant => Services.GetRequiredService<IOptions<WhatsAppOptions>>().Value.TenantId;

        public HttpClient Http { get; } = app.GetTestClient();

        public WhatsAppSimulatorEngine Engine => Services.GetRequiredService<WhatsAppSimulatorEngine>();

        public IReadOnlyCollection<ChannelOutboxEntry> Outbox
            => ((InMemoryChannelOutboxStore)Services.GetRequiredService<IChannelOutboxStore>()).All;

        public static async Task<Host> StartAsync(string mode = "simulator")
        {
            var clock = new ManualClock();
            var network = new NoNetwork();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:whatsapp:Mode"] = mode,
                ["Modules:whatsapp:AppSecret"] = "test-app-secret",
                ["Modules:whatsapp:RouterAgentId"] = Guid.NewGuid().ToString(),
            });
            builder.Services.AddSingleton<IModuleRegistry>(new InMemoryModuleRegistry([]));
            builder.Services.AddSingleton<IModuleEnablementStore, InMemoryModuleEnablementStore>();
            builder.Services.AddLariStorageLocal(builder.Configuration);
            builder.Services.AddAuthorization();
            builder.Services.AddWhatsApp(builder.Configuration);
            var voice = new FakeVoice();
            builder.Services.AddSingleton<IVoiceInputService>(voice);
            builder.Services.AddSingleton<IVoiceReplyService>(voice);
            builder.Services.AddSingleton<IVoiceSettingsStore, InMemoryVoiceSettingsStore>();
            builder.Services.AddWhatsAppSimulator();
            builder.Services.AddHttpClient<WhatsAppCloudApiClient>().ConfigurePrimaryHttpMessageHandler(() => network);
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.AddSingleton<IAgentRuntime>(
                _ => new FakeAgentRuntime((_, _) => FakeAgentRuntime.Output("resposta")));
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
            return new Host(app, clock, network);
        }

        public async Task SettleAsync()
        {
            clock.Advance(TimeSpan.FromSeconds(3));
            var inbox = Services.GetRequiredService<WhatsAppInboxWorker>();
            var outbox = Services.GetRequiredService<WhatsAppOutboxDispatcher>();
            await inbox.ProcessInboxAsync(100, Ct);
            await outbox.DispatchDueAsync(100, Ct);
            clock.Advance(TimeSpan.FromSeconds(5));
            await Engine.PumpStatusesAsync(Ct);
            await inbox.ProcessInboxAsync(100, Ct);
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await app.DisposeAsync();
        }
    }
}
