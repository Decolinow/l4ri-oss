using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure;

public sealed class WhatsAppCloudApiClientTests
{
    private static WhatsAppCloudApiClient CreateClient(
        HttpMessageHandler handler,
        WhatsAppOptions? options = null)
    {
        options ??= new WhatsAppOptions
        {
            GraphApiVersion = "v23.0",
            PhoneNumberId = "1234",
            AccessToken = "token-123",
        };

        var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://graph.facebook.com/"),
        };

        return new WhatsAppCloudApiClient(httpClient, Options.Create(options));
    }

    [Fact]
    public async Task SendTextAsync_PostsToVersionedMessagesEndpoint()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHttpMessageHandler(request =>
        {
            captured = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"messaging_product":"whatsapp","messages":[{"id":"wamid.out"}]}""",
                    Encoding.UTF8,
                    "application/json"),
            });
        });

        var client = CreateClient(handler);
        var response = await client.SendTextAsync(
            "15551234567",
            "Hello",
            replyToMessageId: null,
            CancellationToken.None);

        Assert.Equal("wamid.out", response.Messages![0].Id);
        Assert.Equal(
            "https://graph.facebook.com/v23.0/1234/messages",
            captured!.RequestUri!.ToString());
        Assert.Equal("Bearer token-123", captured.Headers.Authorization!.ToString());
    }

    [Theory]
    [InlineData("15551234567", "to", "recipient")]
    [InlineData("US.13491208655302741918", "recipient", "to")]
    [InlineData("US.ENT.11815799212886844830", "recipient", "to")]
    public async Task SendTextAsync_AddressesABusinessScopedUserIdAsRecipient(string id, string field, string absent)
    {
        string? body = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"messages":[{"id":"wamid.out"}]}""", Encoding.UTF8, "application/json"),
            };
        });

        await CreateClient(handler).SendTextAsync(id, "Hello", replyToMessageId: null, CancellationToken.None);

        using var json = JsonDocument.Parse(body!);
        Assert.Equal(id, json.RootElement.GetProperty(field).GetString());
        Assert.False(json.RootElement.TryGetProperty(absent, out _));
    }

    [Fact]
    public async Task SendTextAsync_SendsReplyContextWhenProvided()
    {
        string? body = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"messages":[{"id":"wamid.out"}]}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        var client = CreateClient(handler);
        await client.SendTextAsync(
            "15551234567",
            "Hello",
            replyToMessageId: "wamid.in",
            CancellationToken.None);

        var json = JsonDocument.Parse(body!);
        Assert.Equal("wamid.in", json.RootElement.GetProperty("context").GetProperty("message_id").GetString());
        Assert.Equal("whatsapp", json.RootElement.GetProperty("messaging_product").GetString());
        Assert.Equal("Hello", json.RootElement.GetProperty("text").GetProperty("body").GetString());
    }

    [Fact]
    public async Task SendTextAsync_ThrowsWhatsAppCloudApiExceptionOnError()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new StringContent("""{"error":{"code":130429}}"""),
            }));

        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<WhatsAppCloudApiException>(
            () => client.SendTextAsync("15551234567", "Hello", null, CancellationToken.None));

        Assert.Equal(HttpStatusCode.BadGateway, exception.StatusCode);
        Assert.Contains("130429", exception.ResponseBody);
    }

    [Fact]
    public async Task SendMediaAsync_Image_PostsMediaPayloadWithCaption()
    {
        string? body = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"messages":[{"id":"wamid.image"}]}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        var client = CreateClient(handler);
        var response = await client.SendMediaAsync(
            "15551234567",
            "media-42",
            ChannelMessageType.Image,
            caption: "Check this",
            replyToMessageId: null,
            CancellationToken.None);

        Assert.Equal("wamid.image", response.Messages![0].Id);

        var json = JsonDocument.Parse(body!);
        Assert.Equal("whatsapp", json.RootElement.GetProperty("messaging_product").GetString());
        Assert.Equal("image", json.RootElement.GetProperty("type").GetString());
        Assert.Equal("media-42", json.RootElement.GetProperty("image").GetProperty("id").GetString());
        Assert.Equal("Check this", json.RootElement.GetProperty("image").GetProperty("caption").GetString());
        Assert.False(json.RootElement.TryGetProperty("text", out _));
    }

    [Fact]
    public async Task SendMediaAsync_Audio_DoesNotIncludeCaption()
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

        var client = CreateClient(handler);
        await client.SendMediaAsync(
            "15551234567",
            "media-7",
            ChannelMessageType.Audio,
            caption: "ignored",
            replyToMessageId: null,
            CancellationToken.None);

        var json = JsonDocument.Parse(body!);
        Assert.Equal("audio", json.RootElement.GetProperty("type").GetString());
        Assert.Equal("media-7", json.RootElement.GetProperty("audio").GetProperty("id").GetString());
        Assert.False(json.RootElement.GetProperty("audio").TryGetProperty("caption", out _));
    }

    [Fact]
    public void TryGetMediaType_MapsSendableMediaTypes()
    {
        Assert.True(WhatsAppCloudApiClient.TryGetMediaType(ChannelMessageType.Audio, out var audio));
        Assert.Equal("audio", audio);
        Assert.True(WhatsAppCloudApiClient.TryGetMediaType(ChannelMessageType.Image, out var image));
        Assert.Equal("image", image);
        Assert.True(WhatsAppCloudApiClient.TryGetMediaType(ChannelMessageType.Document, out var document));
        Assert.Equal("document", document);
        Assert.True(WhatsAppCloudApiClient.TryGetMediaType(ChannelMessageType.Video, out var video));
        Assert.Equal("video", video);
        Assert.True(WhatsAppCloudApiClient.TryGetMediaType(ChannelMessageType.Sticker, out var sticker));
        Assert.Equal("sticker", sticker);
    }

    [Fact]
    public void TryGetMediaType_RejectsNonMediaTypes()
    {
        Assert.False(WhatsAppCloudApiClient.TryGetMediaType(ChannelMessageType.Text, out _));
        Assert.False(WhatsAppCloudApiClient.TryGetMediaType(ChannelMessageType.Location, out _));
        Assert.False(WhatsAppCloudApiClient.TryGetMediaType(ChannelMessageType.Contacts, out _));
        Assert.False(WhatsAppCloudApiClient.TryGetMediaType(ChannelMessageType.Interactive, out _));
        Assert.False(WhatsAppCloudApiClient.TryGetMediaType(ChannelMessageType.Reaction, out _));
        Assert.False(WhatsAppCloudApiClient.TryGetMediaType(ChannelMessageType.Button, out _));
        Assert.False(WhatsAppCloudApiClient.TryGetMediaType(ChannelMessageType.Unknown, out _));
    }

    [Fact]
    public async Task SendTemplateAsync_PostsTemplatePayloadWithBodyParameters()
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

        var client = CreateClient(handler);
        var response = await client.SendTemplateAsync(
            "15551234567",
            "order_confirmation",
            language: "pt_BR",
            bodyParameters: ["João"],
            headerParameters: null,
            replyToMessageId: "wamid.in",
            CancellationToken.None);

        Assert.Equal("wamid.tpl", response.Messages![0].Id);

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
    public async Task SendTemplateAsync_WithoutLanguage_UsesDefault()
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

        var options = new WhatsAppOptions
        {
            GraphApiVersion = "v23.0",
            PhoneNumberId = "1234",
            AccessToken = "token-123",
            DefaultTemplateLanguage = "en_US",
        };
        var client = CreateClient(handler, options);

        await client.SendTemplateAsync(
            "15551234567",
            "tpl",
            language: null,
            bodyParameters: null,
            headerParameters: null,
            replyToMessageId: null,
            CancellationToken.None);

        var json = JsonDocument.Parse(body!);
        Assert.Equal(
            "en_US",
            json.RootElement.GetProperty("template").GetProperty("language").GetProperty("code").GetString());
    }

    [Fact]
    public async Task SendTemplateAsync_WithoutBodyParameters_OmitsComponents()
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

        var client = CreateClient(handler);
        await client.SendTemplateAsync(
            "15551234567",
            "tpl",
            language: "pt_BR",
            bodyParameters: null,
            headerParameters: null,
            replyToMessageId: null,
            CancellationToken.None);

        var json = JsonDocument.Parse(body!);
        Assert.False(json.RootElement.GetProperty("template").TryGetProperty("components", out _));
    }

    [Fact]
    public async Task SendTemplateAsync_WithHeaderAndBodyParameters_PostsBothComponents()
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

        var client = CreateClient(handler);
        await client.SendTemplateAsync(
            "15551234567",
            "order_confirmation",
            language: "pt_BR",
            bodyParameters: ["João"],
            headerParameters: ["Olá"],
            replyToMessageId: null,
            CancellationToken.None);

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
    public async Task SendInteractiveAsync_PostsButtonPayload()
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

        var client = CreateClient(handler);
        var response = await client.SendInteractiveAsync(
            "15551234567",
            "Escolha uma opção",
            [new ChannelInteractiveButton("opt_1", "Sim"), new ChannelInteractiveButton("opt_2", "Não")],
            replyToMessageId: null,
            CancellationToken.None);

        Assert.Equal("wamid.btn", response.Messages![0].Id);

        var json = JsonDocument.Parse(body!);
        Assert.Equal("interactive", json.RootElement.GetProperty("type").GetString());
        var interactive = json.RootElement.GetProperty("interactive");
        Assert.Equal("button", interactive.GetProperty("type").GetString());
        Assert.Equal("Escolha uma opção", interactive.GetProperty("body").GetProperty("text").GetString());
        var buttons = interactive.GetProperty("action").GetProperty("buttons");
        Assert.Equal(2, buttons.GetArrayLength());
        Assert.Equal("opt_1", buttons[0].GetProperty("reply").GetProperty("id").GetString());
        Assert.Equal("Sim", buttons[0].GetProperty("reply").GetProperty("title").GetString());
    }

    [Fact]
    public async Task SendInteractiveAsync_MoreThanThreeButtons_Throws()
    {
        var handler = new StubHttpMessageHandler(_ =>
            throw new InvalidOperationException("API must not be called"));

        var client = CreateClient(handler);
        var buttons = Enumerable.Range(1, 4)
            .Select(i => new ChannelInteractiveButton($"b{i}", $"B{i}"))
            .ToArray();

        await Assert.ThrowsAsync<ArgumentException>(
            () => client.SendInteractiveAsync("15551234567", "text", buttons, null, CancellationToken.None));
    }

    [Fact]
    public async Task ResolveMediaAsync_GetsMediaMetadata()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHttpMessageHandler(request =>
        {
            captured = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"url":"https://graph.facebook.com/v23.0/dl/abc","mime_type":"image/jpeg","file_size":"1234","id":"media-9"}""",
                    Encoding.UTF8,
                    "application/json"),
            });
        });

        var client = CreateClient(handler);
        var info = await client.ResolveMediaAsync("media-9", CancellationToken.None);

        Assert.Equal("https://graph.facebook.com/v23.0/dl/abc", info.Url);
        Assert.Equal("image/jpeg", info.MimeType);
        Assert.Equal(1234, info.FileSizeBytes);
        Assert.Equal(
            "https://graph.facebook.com/v23.0/media-9?phone_number_id=1234",
            captured!.RequestUri!.ToString());
        Assert.Equal("Bearer token-123", captured.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task DownloadMediaAsync_GetsBytesWithAuth()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHttpMessageHandler(request =>
        {
            captured = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes("fake-image-bytes")),
            });
        });

        var client = CreateClient(handler);
        var content = await client.DownloadMediaAsync(
            "https://graph.facebook.com/v23.0/dl/abc",
            maxBytes: 1024,
            CancellationToken.None);

        Assert.Equal("fake-image-bytes", Encoding.UTF8.GetString(content));
        Assert.Equal(
            "https://graph.facebook.com/v23.0/dl/abc",
            captured!.RequestUri!.ToString());
        Assert.Equal("Bearer token-123", captured.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task DownloadMediaAsync_NonSuccess_Throws()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"error":{"code":190}}"""),
            }));

        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<WhatsAppCloudApiException>(
            () => client.DownloadMediaAsync(
                "https://graph.facebook.com/v23.0/dl/abc",
                maxBytes: 1024,
                CancellationToken.None));

        Assert.Equal(HttpStatusCode.NotFound, exception.StatusCode);
    }

    [Fact]
    public async Task DownloadMediaAsync_DeclaredSizeOverLimit_IsRefused()
    {
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[20]),
            }));

        var client = CreateClient(handler);

        await Assert.ThrowsAsync<WhatsAppMediaTooLargeException>(
            () => client.DownloadMediaAsync(
                "https://graph.facebook.com/v23.0/dl/abc",
                maxBytes: 4,
                CancellationToken.None));
    }

    [Fact]
    public async Task DownloadMediaAsync_StreamedSizeOverLimitWithoutContentLength_IsRefused()
    {
        // No Content-Length is declared, so the limit must be enforced while streaming.
        var handler = new StubHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(new byte[20])),
            }));

        var client = CreateClient(handler);

        await Assert.ThrowsAsync<WhatsAppMediaTooLargeException>(
            () => client.DownloadMediaAsync(
                "https://graph.facebook.com/v23.0/dl/abc",
                maxBytes: 4,
                CancellationToken.None));
    }

    [Theory]
    [InlineData("http://graph.facebook.com/v23.0/dl/abc")]
    [InlineData("http://evil.example/dl/abc")]
    [InlineData("https://user:pw@graph.facebook.com/dl/abc")]
    [InlineData("file:///etc/passwd")]
    [InlineData("/v23.0/dl/abc")]
    public async Task DownloadMediaAsync_UntrustedUrl_IsRefusedWithoutSendingTheToken(string url)
    {
        var sent = false;
        var handler = new StubHttpMessageHandler(_ =>
        {
            sent = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var client = CreateClient(handler);

        await Assert.ThrowsAsync<ArgumentException>(
            () => client.DownloadMediaAsync(url, maxBytes: 1024, CancellationToken.None));
        Assert.False(sent);
    }

    [Fact]
    public async Task SendTextAsync_ReadsTheMessagingProductOfTheResponse()
    {
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"messaging_product":"whatsapp","messages":[{"id":"wamid.out"}]}""", Encoding.UTF8, "application/json"),
        }));

        var response = await CreateClient(handler).SendTextAsync("15551234567", "Hello", null, CancellationToken.None);

        Assert.Equal("whatsapp", response.MessagingProduct);
    }

    [Fact]
    public async Task AFailedCall_KeepsTheRawBodyButBoundsTheMessage()
    {
        var body = new string('x', 5000);
        var handler = new StubHttpMessageHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(body),
        }));

        var exception = await Assert.ThrowsAsync<WhatsAppCloudApiException>(
            () => CreateClient(handler).SendTextAsync("15551234567", "Hello", null, CancellationToken.None));

        Assert.Equal(body, exception.ResponseBody);
        Assert.True(exception.Message.Length < 700);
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
