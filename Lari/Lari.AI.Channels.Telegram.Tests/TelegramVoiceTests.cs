using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lari.AI.Channels.Application;
using Lari.AI.Channels.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Lari.AI.Runtime.ChannelApprovals;
using Lari.AI.Runtime.Voice;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.Telegram.Tests;

/// <summary>Offline: the Bot API answers are recorded ones, and the voice services are fakes.</summary>
public sealed class TelegramVoiceTests
{
    private const string Token = "4242:test-token-not-real";

    private const string VoiceUpdate = """
        {"update_id":10,"message":{"message_id":2,"date":1700000000,
         "from":{"id":42,"is_bot":false,"first_name":"Ana"},"chat":{"id":42,"type":"private"},
         "voice":{"duration":4,"mime_type":"audio/ogg","file_id":"AwACAgEAAxk","file_unique_id":"AgAD","file_size":6}}}
        """;

    private static readonly IOptions<TelegramOptions> On = Options.Create(new TelegramOptions
    {
        Enabled = true, BotToken = Token, RouterAgentId = Guid.Parse("7b0f0a51-0f57-4a57-9d2b-1f9a3c1e0001")
    });

    private readonly FakeHttpMessageHandler _handler = new(request =>
    {
        var url = request.RequestUri!.ToString();
        HttpContent content = url.Contains("/file/bot", StringComparison.Ordinal)
            ? new ByteArrayContent("OggS.."u8.ToArray())
            : new StringContent(url.EndsWith("/getFile", StringComparison.Ordinal)
                ? """{"ok":true,"result":{"file_id":"AwACAgEAAxk","file_size":6,"file_path":"voice/file_0.oga"}}"""
                : """{"ok":true,"result":{"message_id":7}}""");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    });

    private readonly FakeVoice _voice = new();
    private readonly FakeRuntime _runtime = new();
    private readonly InMemoryVoiceSettingsStore _settings = new();

    [Fact]
    public void Read_TakesAVoiceNoteAsAudioOfVoiceOrigin()
    {
        var update = TelegramUpdate.Read(Json(VoiceUpdate), "default", "4242", DateTimeOffset.UtcNow)!;

        Assert.Equal(ChannelMessageType.Audio, update.Message.Type);
        Assert.Equal(InputOrigin.ChannelVoiceNote, update.Message.InputOrigin);
        Assert.Equal(new TelegramAudio("AwACAgEAAxk", "audio/ogg", 4, 6, null), update.Audio);
    }

    [Fact]
    public async Task Process_AnUnlinkedSenderIsNeitherDownloadedNorTranscribed()
    {
        await ProcessAsync(linked: false);

        Assert.Empty(_handler.Requests);
        Assert.Null(_voice.Input);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Process_RunsTheTranscriptAndSpeaksOnlyWhenAskedTo(bool audioReplies)
    {
        await _settings.SavePreferencesAsync(
            "default", "user-1", new VoicePreferences { ReplyWithAudioOnChannels = audioReplies },
            TestContext.Current.CancellationToken);

        await ProcessAsync(linked: true);

        Assert.Equal("user-1", _voice.Input!.UserId);
        Assert.Equal(VoiceInputKind.ChannelNote, _voice.Input.Kind);
        Assert.Equal("que horas são?", _runtime.Request!.Input);
        Assert.Equal(InputOrigin.ChannelVoiceNote, _runtime.Request.InputOrigin);
        Assert.Contains(_handler.Requests, r => r.Uri!.ToString().EndsWith("/file/bot" + Token + "/voice/file_0.oga", StringComparison.Ordinal));
        Assert.Contains(_handler.Requests, r => r.Uri!.ToString().EndsWith("/sendMessage", StringComparison.Ordinal));
        Assert.Equal(audioReplies, _handler.Requests.Any(r => r.Uri!.ToString().EndsWith("/sendVoice", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("\"duration\":301", "300 segundos")]
    [InlineData("\"file_size\":11000000", "10 MB")]
    public async Task Process_AudioOverALimitIsRefusedWithTheNumber(string field, string said)
    {
        var update = field.StartsWith("\"duration\"", StringComparison.Ordinal)
            ? VoiceUpdate.Replace("\"duration\":4", field, StringComparison.Ordinal)
            : VoiceUpdate.Replace("\"file_size\":6", field, StringComparison.Ordinal);

        await ProcessAsync(linked: true, update);

        var request = Assert.Single(_handler.Requests);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Contains(said, body.RootElement.GetProperty("text").GetString());
        Assert.Null(_voice.Input);
        Assert.Null(_runtime.Request);
    }

    private async Task ProcessAsync(bool linked, string update = VoiceUpdate)
    {
        var links = new InMemoryChannelSenderLinkStore();
        if (linked)
        {
            await links.TryAddAsync(new ChannelSenderLink
            {
                Id = Guid.CreateVersion7(), TenantId = "default", Channel = "telegram", ChannelAccountId = "4242",
                SenderId = "42", UserId = "user-1", CreatedBy = "admin-1", CreatedAt = DateTimeOffset.UtcNow
            }, TestContext.Current.CancellationToken);
        }

        await using var services = new ServiceCollection().AddSingleton<IVoiceReplyService>(_voice).BuildServiceProvider();
        var client = new TelegramBotApiClient(new HttpClient(_handler), On);
        var processor = new TelegramUpdateProcessor(
            client, new TelegramChannelOutboundSender(client, On), On, links, NullLogger<TelegramUpdateProcessor>.Instance,
            agentRuntime: _runtime, voiceInput: _voice, voiceSettings: _settings,
            scopes: services.GetRequiredService<IServiceScopeFactory>(), encoder: new FakeEncoder());

        await processor.ProcessAsync(Json(update), TestContext.Current.CancellationToken);
    }

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private sealed class FakeVoice : IVoiceInputService, IVoiceReplyService
    {
        public VoiceInputRequest? Input { get; private set; }

        public Task<VoiceTranscript> TranscribeAsync(VoiceInputRequest request, CancellationToken cancellationToken = default)
        {
            Input = request;
            return Task.FromResult(new VoiceTranscript("que horas são?", InputOrigin.ChannelVoiceNote, 4, "local", true));
        }

        public async IAsyncEnumerable<VoiceReplySegment> SynthesizeAsync(
            VoiceReplyRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new VoiceReplySegment(0, request.Text, new byte[] { 1 }, "audio/wav", "local", true) { IsLast = true };
        }
    }

    private sealed class FakeEncoder : TelegramVoiceNoteEncoder
    {
        public override Task<ReadOnlyMemory<byte>> EncodeAsync(
            IReadOnlyList<VoiceReplySegment> segments, CancellationToken cancellationToken)
            => Task.FromResult(segments[0].Audio);
    }

    private sealed class FakeRuntime : IAgentRuntime
    {
        public AgentRunRequest? Request { get; private set; }

        public async IAsyncEnumerable<AgentRunEvent> RunAsync(
            AgentRunRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Request = request;
            await Task.Yield();
            yield return new AgentRunEvent(AgentRunEventType.OutputDeltaProduced, "São dez horas.", DateTimeOffset.UtcNow)
            {
                RunId = new AgentRunId(request.RunId!.Value)
            };
        }

        public IAsyncEnumerable<AgentRunEvent> ResumeAsync(AgentRunId runId, string tenantId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task ApproveToolAsync(AgentRunId runId, string tenantId, string toolCallId, string? decidedBy = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task RejectToolAsync(AgentRunId runId, string tenantId, string toolCallId, string? reason = null, string? decidedBy = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
