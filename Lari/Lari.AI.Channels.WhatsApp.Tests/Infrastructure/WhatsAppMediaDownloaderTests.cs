using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure;

public sealed class WhatsAppMediaDownloaderTests
{
    private const string InternalIdPrefix = "lari-media:";
    private const string TestTenantId = "test-tenant";

    private static WhatsAppMediaDownloader CreateDownloader(
        HttpMessageHandler handler,
        InMemoryObjectStorage? storage = null,
        WhatsAppOptions? options = null,
        ILogger<WhatsAppMediaDownloader>? logger = null)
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
        var client = new WhatsAppCloudApiClient(httpClient, Options.Create(options));
        var actualStorage = storage ?? new InMemoryObjectStorage();
        var resolver = new FakeStorageUsageResolver(actualStorage);
        return new WhatsAppMediaDownloader(client, resolver, Options.Create(options), logger);
    }

    private static InboundChannelMessage MessageWithAttachment(ChannelAttachment attachment)
        => new(
            TenantId: TestTenantId,
            Channel: "whatsapp",
            ChannelAccountId: "1234",
            ExternalConversationId: "15551234567",
            ExternalMessageId: "wamid.m1",
            SenderId: "15551234567",
            SenderName: null,
            Type: ChannelMessageType.Image,
            Text: null,
            OccurredAt: DateTimeOffset.UtcNow,
            ReplyToExternalMessageId: null,
            Attachments: [attachment],
            Metadata: JsonDocument.Parse("{}"));

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    private static HttpResponseMessage Bytes(string body)
        => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)),
        };

    [Fact]
    public async Task ResolveAttachmentsAsync_DownloadsAndStoresMedia()
    {
        var storage = new InMemoryObjectStorage();
        var downloader = CreateDownloader(new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/media/media-9"))
            {
                return Task.FromResult(Json(
                    """{"url":"https://graph.facebook.com/v23.0/dl/abc","mime_type":"image/jpeg","file_size":1234,"id":"media-9"}"""));
            }

            if (request.RequestUri!.AbsolutePath == "/v23.0/dl/abc")
            {
                return Task.FromResult(Bytes("fake-image-bytes"));
            }

            throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
        }), storage);

        var message = MessageWithAttachment(
            new ChannelAttachment("media-9", ChannelMessageType.Image, "image/jpeg"));
        var resolved = await downloader.ResolveAttachmentsAsync(message, TestTenantId, CancellationToken.None);

        var attachment = Assert.Single(resolved);
        Assert.StartsWith(InternalIdPrefix, attachment.Id);

        var stored = Assert.Single(storage.All);
        Assert.Equal("lari-media/" + attachment.Id[InternalIdPrefix.Length..], stored.Key);
        Assert.Equal("image/jpeg", stored.ContentType);
        Assert.Equal("fake-image-bytes", Encoding.UTF8.GetString(stored.Content));
    }

    [Fact]
    public async Task ResolveAttachmentsAsync_OversizedMedia_KeepsOriginalWithoutDownloading()
    {
        var storage = new InMemoryObjectStorage();
        var downloader = CreateDownloader(new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/media/media-9"))
            {
                return Task.FromResult(Json(
                    """{"url":"https://graph.facebook.com/v23.0/dl/abc","mime_type":"image/jpeg","file_size":200000000,"id":"media-9"}"""));
            }

            throw new InvalidOperationException("Download must not be called for oversized media.");
        }), storage);

        var message = MessageWithAttachment(
            new ChannelAttachment("media-9", ChannelMessageType.Image, "image/jpeg"));
        var resolved = await downloader.ResolveAttachmentsAsync(message, TestTenantId, CancellationToken.None);

        var attachment = Assert.Single(resolved);
        Assert.Equal("media-9", attachment.Id);
        Assert.Empty(storage.All);
    }

    [Fact]
    public async Task ResolveAttachmentsAsync_UnderstatedFileSize_RejectedAfterDownload()
    {
        var storage = new InMemoryObjectStorage();
        var options = new WhatsAppOptions
        {
            GraphApiVersion = "v23.0",
            PhoneNumberId = "1234",
            AccessToken = "token-123",
            MaxMediaSizeBytes = 4,
        };
        var downloader = CreateDownloader(new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/media/media-9"))
            {
                return Task.FromResult(Json(
                    """{"url":"https://graph.facebook.com/v23.0/dl/abc","mime_type":"image/jpeg","file_size":4,"id":"media-9"}"""));
            }

            if (request.RequestUri!.AbsolutePath == "/v23.0/dl/abc")
            {
                return Task.FromResult(Bytes("fake-image-bytes"));
            }

            throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
        }), storage, options);

        var message = MessageWithAttachment(
            new ChannelAttachment("media-9", ChannelMessageType.Image, "image/jpeg"));
        var resolved = await downloader.ResolveAttachmentsAsync(message, TestTenantId, CancellationToken.None);

        // The reported file_size passed, but the downloaded bytes exceed the
        // limit, so the media is dropped instead of stored.
        var attachment = Assert.Single(resolved);
        Assert.Equal("media-9", attachment.Id);
        Assert.Empty(storage.All);
    }

    [Fact]
    public async Task ResolveAttachmentsAsync_DownloadOverLimitWithoutFileSize_IsRefusedAndKeepsOriginal()
    {
        // Meta may omit file_size, so the limit must hold on the downloaded bytes themselves.
        var storage = new InMemoryObjectStorage();
        var options = new WhatsAppOptions
        {
            GraphApiVersion = "v23.0",
            PhoneNumberId = "1234",
            AccessToken = "token-123",
            MaxMediaSizeBytes = 4,
        };
        var downloader = CreateDownloader(new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/media/media-9"))
            {
                return Task.FromResult(Json(
                    """{"url":"https://graph.facebook.com/v23.0/dl/abc","mime_type":"image/jpeg","id":"media-9"}"""));
            }

            if (request.RequestUri!.AbsolutePath == "/v23.0/dl/abc")
            {
                return Task.FromResult(Bytes("fake-image-bytes"));
            }

            throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
        }), storage, options);

        var message = MessageWithAttachment(
            new ChannelAttachment("media-9", ChannelMessageType.Image, "image/jpeg"));
        var resolved = await downloader.ResolveAttachmentsAsync(message, TestTenantId, CancellationToken.None);

        var attachment = Assert.Single(resolved);
        Assert.Equal("media-9", attachment.Id);
        Assert.Empty(storage.All);
    }

    [Fact]
    public async Task ResolveAttachmentsAsync_DownloadFails_IsLoggedAndKeepsOriginalAttachment()
    {
        var logger = new CapturingLogger();
        var downloader = CreateDownloader(new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/media/media-9"))
            {
                return Task.FromResult(Json(
                    """{"url":"https://graph.facebook.com/v23.0/dl/abc","mime_type":"image/jpeg","file_size":1234,"id":"media-9"}"""));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }), logger: logger);

        var message = MessageWithAttachment(
            new ChannelAttachment("media-9", ChannelMessageType.Image, "image/jpeg"));
        var resolved = await downloader.ResolveAttachmentsAsync(message, TestTenantId, CancellationToken.None);

        Assert.Equal("media-9", Assert.Single(resolved).Id);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.IsType<WhatsAppCloudApiException>(entry.Exception);
    }

    [Fact]
    public async Task ResolveAttachmentsAsync_ResolveFails_KeepsOriginalAttachment()
    {
        var downloader = CreateDownloader(new StubHttpMessageHandler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))));

        var message = MessageWithAttachment(
            new ChannelAttachment("media-9", ChannelMessageType.Image, "image/jpeg"));
        var resolved = await downloader.ResolveAttachmentsAsync(message, TestTenantId, CancellationToken.None);

        var attachment = Assert.Single(resolved);
        Assert.Equal("media-9", attachment.Id);
    }

    [Fact]
    public async Task ResolveAttachmentsAsync_DownloadFails_KeepsOriginalAttachment()
    {
        var downloader = CreateDownloader(new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/media/media-9"))
            {
                return Task.FromResult(Json(
                    """{"url":"https://graph.facebook.com/v23.0/dl/abc","mime_type":"image/jpeg","file_size":1234,"id":"media-9"}"""));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }));

        var message = MessageWithAttachment(
            new ChannelAttachment("media-9", ChannelMessageType.Image, "image/jpeg"));
        var resolved = await downloader.ResolveAttachmentsAsync(message, TestTenantId, CancellationToken.None);

        var attachment = Assert.Single(resolved);
        Assert.Equal("media-9", attachment.Id);
    }

    [Fact]
    public async Task ResolveAttachmentsAsync_AlreadyInternal_ReturnsWithoutCallingApi()
    {
        var downloader = CreateDownloader(new StubHttpMessageHandler(_ =>
            throw new InvalidOperationException("API must not be called")));

        var message = MessageWithAttachment(
            new ChannelAttachment(
                InternalIdPrefix + "abc",
                ChannelMessageType.Image,
                "image/jpeg"));
        var resolved = await downloader.ResolveAttachmentsAsync(message, TestTenantId, CancellationToken.None);

        var attachment = Assert.Single(resolved);
        Assert.Equal(InternalIdPrefix + "abc", attachment.Id);
    }

    [Fact]
    public async Task ResolveAttachmentsAsync_NoAttachments_ReturnsEmpty()
    {
        var downloader = CreateDownloader(new StubHttpMessageHandler(_ =>
            throw new InvalidOperationException("API must not be called")));

        var resolved = await downloader.ResolveAttachmentsAsync(TestFixtures.InboundMessage(), TestTenantId, CancellationToken.None);

        Assert.Empty(resolved);
    }

    [Fact]
    public async Task ResolveAttachmentsAsync_Cancellation_IsPropagated()
    {
        var downloader = CreateDownloader(new StubHttpMessageHandler(_ =>
            throw new InvalidOperationException("API must not be called")));

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var message = MessageWithAttachment(
            new ChannelAttachment("media-9", ChannelMessageType.Image, "image/jpeg"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => downloader.ResolveAttachmentsAsync(message, TestTenantId, cts.Token));
    }

    private sealed class CapturingLogger : ILogger<WhatsAppMediaDownloader>
    {
        public List<(LogLevel Level, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, exception));
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return handler(request);
        }
    }
}
