using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Channels.TestShared;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Channels.WhatsApp.Tests.Infrastructure;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Application;

/// <summary>Voice notes through the inbox worker against a paused run: a spoken yes never approves, a typed one does.</summary>
public sealed class WhatsAppSpokenApprovalTests
{
    private const string Contact = "15551234567";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASpokenYesNeverApproves_AndATypedOneResumesTheVoiceRun(bool delegated)
    {
        var approval = new PausedApproval("tenant-1", "whatsapp", "1234", Contact, delegated);
        var voice = new FakeVoice();
        var inbox = new InMemoryWhatsAppWebhookInbox(TimeProvider.System);
        var worker = Worker(approval, voice, inbox);
        var token = TestContext.Current.CancellationToken;

        async Task ReceiveAsync(string id, object message)
        {
            var payload = JsonSerializer.Serialize(new
            {
                @object = "whatsapp_business_account",
                entry = new[] { new { id = "WABA", changes = new[] { new { field = "messages", value = new
                {
                    metadata = new { phone_number_id = "1234" },
                    messages = new[] { message }
                } } } } }
            });
            await inbox.StoreAsync(Encoding.UTF8.GetBytes(payload), "sha256=" + id, DateTimeOffset.UtcNow, token);
            Assert.Equal(1, await worker.ProcessInboxAsync(10, token));
        }

        object Audio(string id) => new
        {
            from = Contact, id, timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(),
            type = "audio", audio = new { id = "media-1", mime_type = "audio/ogg" }
        };

        voice.Said = "salve a nota";
        await ReceiveAsync("wamid.1", Audio("wamid.1"));
        Assert.Single(approval.Sent.Messages);

        // Words that are neither yes nor no are told to write too, not only "answer yes or no".
        voice.Said = "assim mesmo";
        await ReceiveAsync("wamid.1b", Audio("wamid.1b"));
        Assert.Equal(approval.Options.VoiceMessage, approval.Sent.Messages[^1].Text);

        voice.Said = "sim";
        await ReceiveAsync("wamid.2", Audio("wamid.2"));
        Assert.Empty(approval.Invocations);
        Assert.Equal(approval.Options.VoiceMessage, approval.Sent.Messages[^1].Text);

        await ReceiveAsync("wamid.3", new
        {
            from = Contact, id = "wamid.3", timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(),
            type = "text", text = new { body = "sim" }
        });
        await approval.ResumesAsync();

        Assert.Equal(InputOrigin.ChannelVoiceNote, Assert.Single(approval.Invocations));
    }

    [Theory]
    [InlineData("me responda em áudio", true)]
    [InlineData("Responda por voz, por favor.", true)]
    [InlineData("me manda um audio com o resumo", true)]
    [InlineData("não me responda em áudio", false)]
    [InlineData("o que diz o áudio?", false)]
    public void ARequestForAudioIsRecognised(string text, bool asked)
        => Assert.Equal(asked, WhatsAppInboxWorker.AsksForAudio(text));

    private static WhatsAppInboxWorker Worker(PausedApproval approval, IVoiceInputService voice, InMemoryWhatsAppWebhookInbox inbox)
    {
        var settings = TestFixtures.Options(approval.RouterAgentId);
        settings.PhoneNumberId = "1234";
        settings.DebounceWindow = TimeSpan.Zero;
        settings.AccessToken = "test-token";
        var options = TestFixtures.OptionsWrapper(settings);
        var client = new WhatsAppCloudApiClient(
            new HttpClient(new MediaGraph()) { BaseAddress = new Uri("https://graph.facebook.com/") }, options);
        var outbox = new InMemoryChannelOutboxStore();
        return new WhatsAppInboxWorker(
            inbox,
            new WhatsAppInboundNormalizer(),
            new InMemoryWhatsAppProcessedEventStore(),
            new InMemoryChannelConversationResolver(options),
            new InMemoryHumanHandoffService(),
            outbox,
            new WhatsAppStatusProcessor(outbox),
            approval.Runtime,
            new WhatsAppMediaDownloader(client, new FakeStorageUsageResolver(new InMemoryObjectStorage()), options),
            options,
            TimeProvider.System,
            runStore: approval.Runs,
            approvals: new WhatsAppApprovalBridge(approval.Options, approval.Coordinator, approval.Replies, approval.Prompts),
            voiceInput: voice);
    }

    private sealed class MediaGraph : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpContent content = request.RequestUri!.Host == "lookaside.fbsbx.com"
                ? new ByteArrayContent("OggS.."u8.ToArray())
                : new StringContent(
                    """{"url":"https://lookaside.fbsbx.com/media-1","mime_type":"audio/ogg","file_size":6,"id":"media-1"}""",
                    Encoding.UTF8, "application/json");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class FakeVoice : IVoiceInputService
    {
        public string Said { get; set; } = string.Empty;

        public Task<VoiceTranscript> TranscribeAsync(VoiceInputRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new VoiceTranscript(Said, InputOrigin.ChannelVoiceNote, 1, "local", true));
    }
}
