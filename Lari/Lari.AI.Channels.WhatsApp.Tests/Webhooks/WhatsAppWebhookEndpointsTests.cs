using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Core.ChannelSettings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Webhooks;

public sealed class WhatsAppWebhookEndpointsTests : IAsyncLifetime
{
    private WhatsAppWebhookTestHost _host = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _host = new WhatsAppWebhookTestHost();
        await _host.InitializeAsync();
        _client = _host.Client;
    }

    public ValueTask DisposeAsync()
        => _host.DisposeAsync();

    private InMemoryWhatsAppWebhookInbox Inbox
        => Assert.IsType<InMemoryWhatsAppWebhookInbox>(
            _host.Services.GetRequiredService<IWhatsAppWebhookInbox>());

    [Fact]
    public async Task Verify_WithCorrectToken_ReturnsChallenge()
    {
        var ct = TestContext.Current.CancellationToken;

        var response = await _client.GetAsync(
            "/webhooks/whatsapp?hub.mode=subscribe&hub.verify_token=test-verify-token&hub.challenge=1234567890",
            ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("1234567890", await response.Content.ReadAsStringAsync(ct));
    }

    [Fact]
    public async Task Verify_WithWrongMode_ReturnsUnauthorized()
    {
        var ct = TestContext.Current.CancellationToken;

        var response = await _client.GetAsync(
            "/webhooks/whatsapp?hub.mode=unsubscribe&hub.verify_token=test-verify-token&hub.challenge=1234567890",
            ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Verify_WithWrongToken_ReturnsUnauthorized()
    {
        var ct = TestContext.Current.CancellationToken;

        var response = await _client.GetAsync(
            "/webhooks/whatsapp?hub.mode=subscribe&hub.verify_token=wrong&hub.challenge=1234567890",
            ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Receive_WithValidSignature_ReturnsOkAndPersists()
    {
        var payload = CreatePayload(sequence: 1);

        var response = await _client.PostAsync(
            "/webhooks/whatsapp",
            SignedContent(payload),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(payload, Assert.Single(Inbox.All).Payload);
    }

    [Fact]
    public async Task Receive_WithInvalidSignature_ReturnsUnauthorized()
    {
        var payload = CreatePayload(sequence: 2);

        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/whatsapp")
        {
            Content = new ByteArrayContent(payload),
        };
        request.Headers.Add("X-Hub-Signature-256", "sha256=deadbeef");

        var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(Inbox.All);
    }

    [Fact]
    public async Task Receive_WithoutSignature_ReturnsUnauthorized()
    {
        var response = await _client.PostAsync(
            "/webhooks/whatsapp",
            new ByteArrayContent(CreatePayload(sequence: 4)),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(Inbox.All);
    }

    [Fact]
    public async Task Receive_InvalidJsonWithValidSignature_ReturnsOkAndPersists()
    {
        var payload = Encoding.UTF8.GetBytes("""{ "unclosed": """ );

        var response = await _client.PostAsync(
            "/webhooks/whatsapp",
            SignedContent(payload),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(payload, Assert.Single(Inbox.All).Payload);
    }

    [Fact]
    public async Task Receive_NumbersOfTwoTenantsInOnePayload_IsUnauthorized()
    {
        var store = _host.Services.GetRequiredService<IWhatsAppSettingsStore>();
        await store.TrySaveAsync(
            new WhatsAppTenantSettings { TenantId = "other", PhoneNumberId = "555", Mode = WhatsAppMode.Meta },
            TestContext.Current.CancellationToken);
        var payload = Encoding.UTF8.GetBytes(
            """{"entry":[{"changes":[{"value":{"metadata":{"phone_number_id":"1234"}}},{"value":{"metadata":{"phone_number_id":"555"}}}]}]}""");

        var response = await _client.PostAsync(
            "/webhooks/whatsapp", SignedContent(payload), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(Inbox.All);
    }

    [Fact]
    public async Task Receive_ForANumberTurnedOff_IsAcknowledgedAndNotKept()
    {
        var store = _host.Services.GetRequiredService<IWhatsAppSettingsStore>();
        await store.TrySaveAsync(
            new WhatsAppTenantSettings { TenantId = "default", PhoneNumberId = "1234", Mode = WhatsAppMode.Off },
            TestContext.Current.CancellationToken);
        var payload = Encoding.UTF8.GetBytes("""{"entry":[{"changes":[{"value":{"metadata":{"phone_number_id":"1234"}}}]}]}""");

        var response = await _client.PostAsync(
            "/webhooks/whatsapp", SignedContent(payload), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(Inbox.All);
    }

    [Fact]
    public async Task Receive_DuplicatePayload_IsDeduplicated()
    {
        var payload = CreatePayload(sequence: 3);

        var first = await _client.PostAsync(
            "/webhooks/whatsapp",
            SignedContent(payload),
            TestContext.Current.CancellationToken);
        var second = await _client.PostAsync(
            "/webhooks/whatsapp",
            SignedContent(payload),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Single(Inbox.All);
    }

    [Fact]
    public async Task Receive_OversizedPayload_ReturnsRequestTooLargeAndDoesNotPersist()
    {
        await using var host = new WhatsAppWebhookTestHost(new Dictionary<string, string?>
        {
            ["Modules:whatsapp:MaxInboundPayloadBytes"] = "16",
        });
        await host.InitializeAsync();
        var client = host.Client;
        var inbox = Assert.IsType<InMemoryWhatsAppWebhookInbox>(
            host.Services.GetRequiredService<IWhatsAppWebhookInbox>());

        var response = await client.PostAsync(
            "/webhooks/whatsapp",
            SignedContent(CreatePayload(sequence: 99)),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Empty(inbox.All);
    }

    [Fact]
    public async Task Receive_ChunkedOversizedPayloadWithoutContentLength_ReturnsRequestTooLargeAndDoesNotPersist()
    {
        await using var host = new WhatsAppWebhookTestHost(new Dictionary<string, string?>
        {
            ["Modules:whatsapp:MaxInboundPayloadBytes"] = "16",
        });
        await host.InitializeAsync();
        var client = host.Client;
        var inbox = Assert.IsType<InMemoryWhatsAppWebhookInbox>(
            host.Services.GetRequiredService<IWhatsAppWebhookInbox>());

        // A stream body carries no Content-Length, so the size cap must hold while reading.
        var content = new StreamContent(new MemoryStream(CreatePayload(sequence: 101)));

        var response = await client.PostAsync(
            "/webhooks/whatsapp",
            content,
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Empty(inbox.All);
    }

    [Fact]
    public async Task Receive_InboxUnavailable_ReturnsServiceUnavailable()
    {
        await using var host = new WhatsAppWebhookTestHost(
            configureServices: services =>
                services.AddSingleton<IWhatsAppWebhookInbox>(new ThrowingWebhookInbox()));
        await host.InitializeAsync();
        var client = host.Client;

        var response = await client.PostAsync(
            "/webhooks/whatsapp",
            SignedContent(CreatePayload(sequence: 100)),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    private sealed class ThrowingWebhookInbox : IWhatsAppWebhookInbox
    {
        public Task StoreAsync(
            ReadOnlyMemory<byte> rawBody,
            string signature,
            DateTimeOffset receivedAt,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("inbox unavailable");
    }

    private static ByteArrayContent SignedContent(byte[] payload)
    {
        var signature = "sha256=" + Convert.ToHexString(
            HMACSHA256.HashData(
                Encoding.UTF8.GetBytes("test-app-secret"),
                payload)).ToLowerInvariant();

        var content = new ByteArrayContent(payload);
        content.Headers.Add("X-Hub-Signature-256", signature);
        return content;
    }

    private static byte[] CreatePayload(int sequence)
        => JsonSerializer.SerializeToUtf8Bytes(new
        {
            @object = "whatsapp_business_account",
            entry = new[]
            {
                new
                {
                    id = "waba-1",
                    changes = new[]
                    {
                        new
                        {
                            field = "messages",
                            value = new
                            {
                                messaging_product = "whatsapp",
                                metadata = new { phone_number_id = "1234" },
                                messages = new[]
                                {
                                    new
                                    {
                                        from = "15551234567",
                                        id = $"wamid.{sequence}",
                                        timestamp = "1720000000",
                                        type = "text",
                                        text = new { body = $"Message {sequence}" },
                                    },
                                },
                            },
                        },
                    },
                },
            },
        });

    [Fact]
    public async Task Verify_DoesNotWriteTheVerifyTokenToTheHostLogs()
    {
        var ct = TestContext.Current.CancellationToken;
        var logs = new CapturingLoggerProvider();
        await using var host = new WhatsAppWebhookTestHost(
            configureServices: services => services.AddLogging(builder =>
            {
                builder.SetMinimumLevel(LogLevel.Trace);
                builder.AddProvider(logs);
            }));
        await host.InitializeAsync();

        var response = await host.Client.GetAsync(
            "/webhooks/whatsapp?hub.mode=subscribe&hub.verify_token=test-verify-token&hub.challenge=1234567890",
            ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(logs.Messages, message => message.Contains("test-verify-token", StringComparison.Ordinal));
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _messages = new();

        public IReadOnlyCollection<string> Messages => _messages.ToArray();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(_messages);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(System.Collections.Concurrent.ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => messages.Enqueue(formatter(state, exception));
        }
    }
}
