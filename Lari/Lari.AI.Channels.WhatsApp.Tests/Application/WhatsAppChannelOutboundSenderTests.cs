using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Application;

public sealed class WhatsAppChannelOutboundSenderTests
{
    private static WhatsAppChannelOutboundSender CreateSender(
        HttpMessageHandler handler)
    {
        var options = new WhatsAppOptions
        {
            GraphApiVersion = "v23.0",
            PhoneNumberId = "1234",
            AccessToken = "token-123",
        };
        var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://graph.facebook.com/"),
        };
        var client = new WhatsAppCloudApiClient(httpClient, Options.Create(options));
        return new WhatsAppChannelOutboundSender(client);
    }

    [Theory]
    [InlineData(null, "Veja o calendário (no menu do console).")]
    [InlineData("https://lari.example.test", "Veja o calendário: https://lari.example.test/marketing/calendar.")]
    public async Task SendAsync_ARelativeLink_NeverLeavesAsWritten(string? console, string expected)
    {
        string? body = null;
        var handler = new LinkCapture(sent => body = sent);
        var options = Options.Create(new WhatsAppOptions
        {
            GraphApiVersion = "v23.0", PhoneNumberId = "1234", AccessToken = "token-123", ConsoleBaseUrl = console
        });
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com/") };
        var sender = new WhatsAppChannelOutboundSender(new WhatsAppCloudApiClient(http, options), options: options);

        await sender.SendAsync(CreateMessage("Veja [o calendário](/marketing/calendar)."), CancellationToken.None);

        using var json = JsonDocument.Parse(body!);
        Assert.Equal(expected, json.RootElement.GetProperty("text").GetProperty("body").GetString());
    }

    private sealed class LinkCapture(Action<string> capture) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            capture(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"messages":[{"id":"wamid.1"}]}""", Encoding.UTF8, "application/json")
            };
        }
    }

    private static OutboundChannelMessage CreateMessage(string text = "Hello")
        => new(
            Channel: "whatsapp",
            ChannelAccountId: "1234",
            ExternalConversationId: "15551234567",
            Text: text);

    private static OutboundChannelMessage CreateMediaMessage(
        ChannelAttachment attachment,
        string? text = null)
        => new(
            Channel: "whatsapp",
            ChannelAccountId: "1234",
            ExternalConversationId: "15551234567",
            Text: text ?? string.Empty,
            Attachments: [attachment]);

    private sealed class PaidService(decimal cap) : IWhatsAppSpendSettingsSource
    {
        public ValueTask<WhatsAppSpendSettings> GetAsync(string tenantId, CancellationToken cancellationToken)
            => ValueTask.FromResult(new WhatsAppSpendSettings
            {
                MonthlyCap = cap,
                FreeServiceMessages = 0,
                Prices = new ChannelPriceTable("BRL", new Dictionary<string, decimal>
                {
                    [ChannelPricingCategories.Service] = 1m,
                    [ChannelPricingCategories.Utility] = 1m,
                }),
            });
    }

    private sealed class Graph(HttpStatusCode status) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent("""{"messages":[{"id":"wamid.direct"}]}""", Encoding.UTF8, "application/json"),
            });
        }
    }

    private static (WhatsAppChannelOutboundSender Sender, WhatsAppSpendGuard Guard) Metered(Graph graph, decimal cap = 10m)
    {
        var options = new WhatsAppOptions { GraphApiVersion = "v23.0", PhoneNumberId = "1234", AccessToken = "token-123" };
        var http = new HttpClient(graph) { BaseAddress = new Uri("https://graph.facebook.com/") };
        var guard = new WhatsAppSpendGuard(TimeProvider.System, new PaidService(cap));
        return (new WhatsAppChannelOutboundSender(new WhatsAppCloudApiClient(http, Options.Create(options)), spendGuard: guard), guard);
    }

    [Fact]
    public async Task SendAsync_DirectMessage_IsCountedOnce_AndAReservedOneIsNotCountedAgain()
    {
        var (sender, guard) = Metered(new Graph(HttpStatusCode.OK));

        await sender.SendAsync(CreateMessage() with { TenantId = "tenant-a" }, CancellationToken.None);
        await sender.SendAsync(CreateMessage() with { TenantId = "tenant-a", SpendReserved = true }, CancellationToken.None);

        var spend = await guard.GetSpendAsync("tenant-a", CancellationToken.None);
        Assert.Equal((1m, 1), (spend.Committed, spend.FreeServiceUsed));
    }

    [Fact]
    public async Task SendAsync_AtTheCap_DoesNotCallTheProvider()
    {
        var graph = new Graph(HttpStatusCode.OK);
        var (sender, _) = Metered(graph, cap: 0m);

        var result = await sender.SendAsync(CreateMessage(), CancellationToken.None);

        Assert.Equal((false, WhatsAppChannelOutboundSender.SpendHoldErrorCode), (result.IsSuccess, result.ErrorCode));
        Assert.Equal(0, graph.Requests);
    }

    [Fact]
    public async Task SendAsync_RefusedByTheProvider_ReleasesTheReservation()
    {
        var (sender, guard) = Metered(new Graph(HttpStatusCode.BadRequest));

        await sender.SendAsync(CreateMessage(), CancellationToken.None);

        Assert.Equal(0m, (await guard.GetSpendAsync("default", CancellationToken.None)).Committed);
    }

    [Fact]
    public async Task SendAsync_WithImageAttachment_SendsMediaWithCaption()
    {
        string? body = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"messages":[{"id":"wamid.media"}]}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(
            CreateMediaMessage(
                new ChannelAttachment("media-42", ChannelMessageType.Image, "image/jpeg"),
                text: "Here is the photo"),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("wamid.media", result.ExternalMessageId);

        var json = JsonDocument.Parse(body!);
        Assert.Equal("image", json.RootElement.GetProperty("type").GetString());
        Assert.Equal("media-42", json.RootElement.GetProperty("image").GetProperty("id").GetString());
        Assert.Equal("Here is the photo", json.RootElement.GetProperty("image").GetProperty("caption").GetString());
    }

    [Fact]
    public async Task SendAsync_WithImageAttachmentAndReplyTo_IncludesContext()
    {
        string? body = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"messages":[{"id":"wamid.media"}]}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        var message = CreateMediaMessage(
            new ChannelAttachment("media-42", ChannelMessageType.Image, "image/jpeg"))
            with { ReplyToExternalMessageId = "wamid.in" };

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(message, CancellationToken.None);

        Assert.True(result.IsSuccess);

        var json = JsonDocument.Parse(body!);
        Assert.Equal("wamid.in", json.RootElement.GetProperty("context").GetProperty("message_id").GetString());
    }

    [Fact]
    public async Task SendAsync_WithAudioAttachment_SendsAudioWithoutCaption()
    {
        string? body = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"messages":[{"id":"wamid.audio"}]}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(
            CreateMediaMessage(
                new ChannelAttachment("media-7", ChannelMessageType.Audio, "audio/ogg"),
                text: "Listen to this"),
            CancellationToken.None);

        Assert.True(result.IsSuccess);

        var json = JsonDocument.Parse(body!);
        Assert.Equal("audio", json.RootElement.GetProperty("type").GetString());
        Assert.Equal("media-7", json.RootElement.GetProperty("audio").GetProperty("id").GetString());
        Assert.False(json.RootElement.GetProperty("audio").TryGetProperty("caption", out _));
    }

    [Fact]
    public async Task SendAsync_WithUnsupportedAttachmentType_ReturnsFailureWithoutCallingApi()
    {
        var handler = new StubHttpMessageHandler(_ =>
            throw new InvalidOperationException("API must not be called"));

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(
            CreateMediaMessage(
                new ChannelAttachment("c-1", ChannelMessageType.Contacts, "text/vcard")),
            CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Contains("Contacts", result.ErrorDescription);
    }

    [Fact]
    public async Task SendAsync_ReturnsSuccessWithExternalMessageId()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"messages":[{"id":"wamid.out"}]}""",
                    Encoding.UTF8,
                    "application/json"),
            }));

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(CreateMessage(), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("wamid.out", result.ExternalMessageId);
    }

    [Fact]
    public async Task SendAsync_ReturnsFailureWhenApiRespondsWithoutMessageId()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"messages":[]}""", Encoding.UTF8, "application/json"),
            }));

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(CreateMessage(), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Contains("no message id", result.ErrorDescription, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SendAsync_ReturnsFailureWhenApiReturnsError()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"code":130429}}"""),
            }));

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(CreateMessage(), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("429", result.ErrorCode);
        Assert.Contains("130429", result.ErrorDescription);
    }

    [Fact]
    public async Task SendAsync_RateLimitedResponse_IsClassifiedAsRetryable()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"code":130429}}"""),
            }));

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(CreateMessage(), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task SendAsync_ServerErrorResponse_IsClassifiedAsRetryable()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("""{"error":{"code":2}}"""),
            }));

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(CreateMessage(), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task SendAsync_ClientErrorResponse_IsNotRetryable()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"code":131026}}"""),
            }));

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(CreateMessage(), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task SendAsync_ReturnsFailureWhenApiReturnsUnauthorized()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"error":{"code":190}}"""),
            }));

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(CreateMessage(), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("401", result.ErrorCode);
        Assert.Contains("190", result.ErrorDescription);
    }

    [Fact]
    public async Task SendAsync_RejectsNonTextMessagesWithoutCallingApi()
    {
        var handler = new StubHttpMessageHandler(_ =>
            throw new InvalidOperationException("API must not be called"));

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(
            CreateMessage(text: "   "),
            CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Contains("text messages", result.ErrorDescription, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SendAsync_WithTemplate_SendsTemplatePayload()
    {
        string? body = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"messages":[{"id":"wamid.tpl"}]}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        var message = CreateMessage(text: string.Empty) with
        {
            TemplateName = "order_confirmation",
            TemplateBodyParameters = ["João"],
        };

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(message, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("wamid.tpl", result.ExternalMessageId);

        var json = JsonDocument.Parse(body!);
        Assert.Equal("template", json.RootElement.GetProperty("type").GetString());
        var template = json.RootElement.GetProperty("template");
        Assert.Equal("order_confirmation", template.GetProperty("name").GetString());
        Assert.Equal("pt_BR", template.GetProperty("language").GetProperty("code").GetString());
        Assert.Equal(
            "João",
            template.GetProperty("components")[0].GetProperty("parameters")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task SendAsync_WithTemplateHeaderAndBodyParameters_PostsBothComponents()
    {
        string? body = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"messages":[{"id":"wamid.tpl"}]}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        var message = CreateMessage(text: string.Empty) with
        {
            TemplateName = "order_confirmation",
            TemplateBodyParameters = ["João"],
            TemplateHeaderParameters = ["Olá"],
        };

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(message, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("wamid.tpl", result.ExternalMessageId);

        var json = JsonDocument.Parse(body!);
        var components = json.RootElement.GetProperty("template").GetProperty("components");
        Assert.Equal(2, components.GetArrayLength());
        Assert.Equal("header", components[0].GetProperty("type").GetString());
        Assert.Equal(
            "Olá",
            components[0].GetProperty("parameters")[0].GetProperty("text").GetString());
        Assert.Equal("body", components[1].GetProperty("type").GetString());
        Assert.Equal(
            "João",
            components[1].GetProperty("parameters")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task SendAsync_WithTemplate_ReturnsFailureWhenApiReturnsError()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"code":132001}}"""),
            }));

        var message = CreateMessage(text: string.Empty) with
        {
            TemplateName = "order_confirmation",
        };

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(message, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("400", result.ErrorCode);
        Assert.Contains("132001", result.ErrorDescription);
    }

    [Fact]
    public async Task SendAsync_WithInteractiveButtons_SendsInteractivePayload()
    {
        string? body = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"messages":[{"id":"wamid.btn"}]}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        var message = CreateMessage(text: "Escolha uma opção") with
        {
            InteractiveButtons =
            [
                new ChannelInteractiveButton("opt_1", "Sim"),
                new ChannelInteractiveButton("opt_2", "Não"),
            ],
        };

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(message, CancellationToken.None);

        Assert.True(result.IsSuccess);

        var json = JsonDocument.Parse(body!);
        Assert.Equal("interactive", json.RootElement.GetProperty("type").GetString());
        var interactive = json.RootElement.GetProperty("interactive");
        Assert.Equal("button", interactive.GetProperty("type").GetString());
        Assert.Equal("Escolha uma opção", interactive.GetProperty("body").GetProperty("text").GetString());
        var buttons = interactive.GetProperty("action").GetProperty("buttons");
        Assert.Equal(2, buttons.GetArrayLength());
        Assert.Equal("Sim", buttons[0].GetProperty("reply").GetProperty("title").GetString());
    }

    [Fact]
    public async Task SendAsync_WithInteractiveButtons_ReturnsFailureWhenApiReturnsError()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("""{"error":{"code":131049}}"""),
            }));

        var message = CreateMessage(text: "Escolha uma opção") with
        {
            InteractiveButtons = [new ChannelInteractiveButton("opt_1", "Sim")],
        };

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(message, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("500", result.ErrorCode);
        Assert.Contains("131049", result.ErrorDescription);
    }

    [Fact]
    public async Task SendAsync_InteractiveButtonsTakePrecedenceOverTemplate()
    {
        string? body = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"messages":[{"id":"wamid.btn"}]}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        var message = CreateMessage(text: "Escolha uma opção") with
        {
            TemplateName = "order_confirmation",
            InteractiveButtons = [new ChannelInteractiveButton("opt_1", "Sim")],
        };

        var sender = CreateSender(handler);
        var result = await sender.SendAsync(message, CancellationToken.None);

        Assert.True(result.IsSuccess);

        var json = JsonDocument.Parse(body!);
        Assert.Equal("interactive", json.RootElement.GetProperty("type").GetString());
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => handler(request);
    }
}
