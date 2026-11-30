using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Storage.Local.Configuration;
using Lari.AI.Storage.Local.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure;

/// <summary>
/// Regression: the media key used to be <c>lari-media:&lt;guid&gt;</c>, which <c>storage-local</c> rejects (a colon
/// is not a portable file-name character), so every inbound download on the local provider was skipped with a
/// warning. The object is now stored as <c>lari-media/&lt;guid&gt;</c>; the attachment id keeps its form.
/// </summary>
public sealed class WhatsAppMediaDownloaderLocalStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"lari-whatsapp-media-local-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task ResolveAttachmentsAsync_OnStorageLocal_StoresTheMedia()
    {
        var storage = new LocalFileObjectStorage(Options.Create(new LocalStorageOptions { RootPath = _root }));
        var options = new WhatsAppOptions { GraphApiVersion = "v23.0", PhoneNumberId = "1234", AccessToken = "token-123" };
        var httpClient = new HttpClient(new MediaHandler()) { BaseAddress = new Uri("https://graph.facebook.com/") };
        var downloader = new WhatsAppMediaDownloader(
            new WhatsAppCloudApiClient(httpClient, Options.Create(options)),
            new FakeStorageUsageResolver(storage),
            Options.Create(options));
        var message = new InboundChannelMessage(
            TenantId: "t1",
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
            Attachments: [new ChannelAttachment("media-9", ChannelMessageType.Image, "image/jpeg")],
            Metadata: JsonDocument.Parse("{}"));

        var resolved = await downloader.ResolveAttachmentsAsync(message, "t1", TestContext.Current.CancellationToken);

        var attachment = Assert.Single(resolved);
        Assert.StartsWith("lari-media:", attachment.Id);
        var key = Assert.Single(await storage.ListAsync(null, TestContext.Current.CancellationToken));
        Assert.Equal("lari-media/" + attachment.Id["lari-media:".Length..], key);
        var stored = await storage.GetAsync(key, TestContext.Current.CancellationToken);
        Assert.Equal("fake-image-bytes", Encoding.UTF8.GetString(stored!.Content));
    }

    private sealed class MediaHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/media/media-9", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"url":"https://graph.facebook.com/v23.0/dl/abc","mime_type":"image/jpeg","file_size":1234,"id":"media-9"}""",
                        Encoding.UTF8,
                        "application/json"),
                });
            }

            if (path == "/v23.0/dl/abc")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes("fake-image-bytes")),
                });
            }

            throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
        }
    }
}
