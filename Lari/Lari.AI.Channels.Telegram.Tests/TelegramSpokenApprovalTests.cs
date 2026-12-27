using System.Net;
using System.Text.Json;
using Lari.AI.Channels.TestShared;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.Telegram.Tests;

/// <summary>Voice notes through the update processor against a paused run: a spoken yes never approves, a typed one does.</summary>
public sealed class TelegramSpokenApprovalTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASpokenYesNeverApproves_AndATypedOneResumesTheVoiceRun(bool delegated)
    {
        var approval = new PausedApproval("default", "telegram", "4242", "42", delegated);
        var voice = new FakeVoice();
        var options = Options.Create(new TelegramOptions
        {
            Enabled = true, BotToken = "4242:test-token-not-real", RouterAgentId = approval.RouterAgentId
        });
        var handler = new FakeHttpMessageHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            HttpContent content = url.Contains("/file/bot", StringComparison.Ordinal)
                ? new ByteArrayContent("OggS.."u8.ToArray())
                : new StringContent(url.EndsWith("/getFile", StringComparison.Ordinal)
                    ? """{"ok":true,"result":{"file_id":"f","file_size":6,"file_path":"voice/file_0.oga"}}"""
                    : """{"ok":true,"result":{"message_id":7}}""");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        var client = new TelegramBotApiClient(new HttpClient(handler), options);
        var processor = new TelegramUpdateProcessor(
            client, new TelegramChannelOutboundSender(client, options), options, approval.Links,
            NullLogger<TelegramUpdateProcessor>.Instance, approval.Runtime, approval.Coordinator, approval.Replies, voiceInput: voice);

        async Task ReceiveAsync(int id, string content)
        {
            using var update = JsonDocument.Parse(
                $$$"""
                {"update_id":{{{id}}},"message":{"message_id":{{{id}}},"date":{{{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}}},
                 "from":{"id":42,"is_bot":false,"first_name":"Ana"},"chat":{"id":42,"type":"private"},{{{content}}}}}
                """);
            await processor.ProcessAsync(update.RootElement.Clone(), TestContext.Current.CancellationToken);
        }

        const string Note = "\"voice\":{\"duration\":2,\"mime_type\":\"audio/ogg\",\"file_id\":\"f\",\"file_size\":6}";

        voice.Said = "salve a nota";
        await ReceiveAsync(1, Note);
        Assert.Single(approval.Sent.Messages);

        voice.Said = "sim";
        await ReceiveAsync(2, Note);
        Assert.Empty(approval.Invocations);
        Assert.Equal(approval.Options.VoiceMessage, approval.Sent.Messages[^1].Text);

        await ReceiveAsync(3, "\"text\":\"sim\"");
        await approval.ResumesAsync();

        Assert.Equal(InputOrigin.ChannelVoiceNote, Assert.Single(approval.Invocations));
    }

    private sealed class FakeVoice : IVoiceInputService
    {
        public string Said { get; set; } = string.Empty;

        public Task<VoiceTranscript> TranscribeAsync(VoiceInputRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new VoiceTranscript(Said, InputOrigin.ChannelVoiceNote, 1, "local", true));
    }
}
