using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Channels.Application;
using Lari.AI.Channels.Domain;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Runtime.ChannelApprovals;
using Lari.AI.Testing.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.Telegram.Tests;

/// <summary>Offline: every request goes to a fake handler, and the token is made up.</summary>
public sealed class TelegramChannelTests
{
    private const string Token = "4242:test-token-not-real";

    private static readonly IOptions<TelegramOptions> On =
        Options.Create(new TelegramOptions { Enabled = true, BotToken = Token });

    private readonly FakeHttpMessageHandler _handler = new(_ => new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent("""{"ok":true,"result":{"message_id":7}}""")
    });

    [Theory]
    [InlineData(false, Token)]
    [InlineData(true, null)]
    [InlineData(true, "not/a token")]
    public async Task OffByDefaultOrWithoutAToken_NothingIsSent(bool enabled, string? token)
    {
        Assert.False(new TelegramOptions().Enabled);
        var options = Options.Create(new TelegramOptions { Enabled = enabled, BotToken = token });

        var result = await Sender(options).SendAsync(Message("42"), TestContext.Current.CancellationToken);

        Assert.Equal("provider_not_configured", result.ErrorCode);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task Send_PostsTheTextAndTheButtons()
    {
        var result = await Sender(On).SendAsync(
            Message("42") with { InteractiveButtons = [new ChannelInteractiveButton("approve:x", "Sim")] },
            TestContext.Current.CancellationToken);

        Assert.Equal("7", result.ExternalMessageId);
        var request = Assert.Single(_handler.Requests);
        Assert.Equal($"https://api.telegram.org/bot{Token}/sendMessage", request.Uri!.ToString());
        Assert.Contains("\"callback_data\":\"approve:x\"", request.Body);
    }

    [Theory]
    [InlineData("-100123")]
    [InlineData("@some_channel")]
    public async Task Send_NeverWritesToAGroupOrChannel(string recipient)
    {
        var result = await Sender(On).SendAsync(Message(recipient), TestContext.Current.CancellationToken);

        Assert.Equal("invalid_recipient", result.ErrorCode);
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("group", 42, false)]
    [InlineData("private", 43, false)]
    [InlineData("private", 42, true)]
    public void Read_IgnoresGroupsForeignChatsAndBots(string chatType, long chatId, bool isBot)
    {
        var update = Json($$$"""
            {"update_id":1,"message":{"message_id":2,"date":1700000000,"text":"sim",
             "from":{"id":42,"is_bot":{{{(isBot ? "true" : "false")}}} },"chat":{"id":{{{chatId}}},"type":"{{{chatType}}}"} }
            }
            """);

        Assert.Null(TelegramUpdate.Read(update, "default", "4242", DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Read_AButtonTapAnswersItsPrompt()
    {
        var promptId = Guid.NewGuid();

        var update = TelegramUpdate.Read(
            Tap(ChannelApprovalReplyParser.ApproveButtonId(promptId)), "default", "4242", DateTimeOffset.UtcNow)!;

        Assert.Equal("42", update.Message.SenderId);
        Assert.Equal("7", update.Message.ReplyToExternalMessageId);
        Assert.Equal(
            new ChannelApprovalReply(ChannelApprovalReplyKind.Yes, promptId),
            ChannelApprovalReplyParser.Parse(update.Message, new ChannelApprovalOptions()));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task Process_AnswersOnlyALinkedSender(bool linked, int requests)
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

        var processor = new TelegramUpdateProcessor(
            Client(On), Sender(On), On, links, NullLogger<TelegramUpdateProcessor>.Instance);

        // Delivered twice: handled once.
        await processor.ProcessAsync(Tap("approve:x"), TestContext.Current.CancellationToken);
        await processor.ProcessAsync(Tap("approve:x"), TestContext.Current.CancellationToken);

        Assert.Equal(requests, _handler.Requests.Count);
    }

    [Theory]
    [InlineData("s3cret", 200)]
    [InlineData("wrong", 401)]
    [InlineData("", 401)]
    public async Task Webhook_NeedsTheSecret(string header, int status)
    {
        var options = Options.Create(new TelegramOptions
        {
            Enabled = true, BotToken = Token, WebhookUrl = "https://example.test/webhooks/telegram", WebhookSecret = "s3cret"
        });
        var context = new DefaultHttpContext();
        context.Request.Headers[TelegramWebhookEndpoint.SecretHeader] = header;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""{"update_id":1}"""));

        var result = await TelegramWebhookEndpoint.HandleAsync(
            context.Request, options, new TelegramWebhookQueue(), TestContext.Current.CancellationToken);

        Assert.Equal(status, ((IStatusCodeHttpResult)result).StatusCode);
    }

    private TelegramBotApiClient Client(IOptions<TelegramOptions> options) => new(new HttpClient(_handler), options);

    private TelegramChannelOutboundSender Sender(IOptions<TelegramOptions> options) => new(Client(options), options);

    private static OutboundChannelMessage Message(string recipient) => new("telegram", "4242", recipient, "olá");

    private static JsonElement Tap(string data) => Json($$$"""
        {"update_id":1,"callback_query":{"id":"cb-1","data":"{{{data}}}","from":{"id":42,"is_bot":false},
         "message":{"message_id":7,"chat":{"id":42,"type":"private"} } }
        }
        """);

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
