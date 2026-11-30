using System.Net;
using System.Text.Json;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Email.Application;
using Lari.AI.Channels.Email.Configuration;
using Lari.AI.Channels.Email.Domain;
using Lari.AI.Channels.Email.Infrastructure;
using Lari.AI.Channels.Email.Ports;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.Email.Tests;

public sealed class EmailChannelOutboundSenderTests
{
    [Fact]
    public async Task SenderValidatesRecipientAndPassesIdempotencyKeyToProvider()
    {
        var provider = new RecordingProvider();
        var sender = new EmailChannelOutboundSender(
            provider,
            Options.Create(new EmailOptions { FromAddress = "noreply@lari.test" }));

        var result = await sender.SendAsync(
            new OutboundChannelMessage(
                "email",
                "account-1",
                "recipient@example.com",
                "Hello",
                IdempotencyKey: "outreach:tenant:sequence:1"),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("outreach:tenant:sequence:1", provider.IdempotencyKey);
        Assert.Equal("recipient@example.com", provider.Message!.ToAddress);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SendWithoutIdempotencyKeyFailsWithMissingIdempotencyKeyAndSendsNothing(string? key)
    {
        var provider = new RecordingProvider();
        var sender = new EmailChannelOutboundSender(
            provider,
            Options.Create(new EmailOptions { FromAddress = "noreply@lari.test" }));

        var result = await sender.SendAsync(
            new OutboundChannelMessage("email", "account-1", "recipient@example.com", "Hello", IdempotencyKey: key),
            CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("missing_idempotency_key", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Null(provider.Message);
    }

    [Fact]
    public async Task SameKeyIsForwardedTwiceAndDifferentKeysForTheSameTextStayDifferent()
    {
        var provider = new RecordingProvider();
        var sender = new EmailChannelOutboundSender(
            provider,
            Options.Create(new EmailOptions { FromAddress = "noreply@lari.test" }));
        var keys = new List<string?>();

        foreach (var key in new[] { "k-1", "k-1", "k-2" })
        {
            await sender.SendAsync(
                new OutboundChannelMessage("email", "account-1", "recipient@example.com", "Same text", IdempotencyKey: key),
                CancellationToken.None);
            keys.Add(provider.IdempotencyKey);
        }

        Assert.Equal(["k-1", "k-1", "k-2"], keys);
    }

    [Fact]
    public async Task UnsupportedChannelStillAnswersUnsupportedChannelWithoutAKey()
    {
        var sender = new EmailChannelOutboundSender(
            new RecordingProvider(),
            Options.Create(new EmailOptions { FromAddress = "noreply@lari.test" }));

        var result = await sender.SendAsync(
            new OutboundChannelMessage("whatsapp", "account-1", "recipient@example.com", "Hello"),
            CancellationToken.None);

        Assert.Equal("unsupported_channel", result.ErrorCode);
    }

    [Fact]
    public async Task SendGridClientUsesOfficialEndpointAndHeader()
    {
        HttpRequestMessage? captured = null;
        string? body = null;
        var handler = new StubHandler(request =>
        {
            captured = request;
            body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
        });
        var client = new SendGridEmailProviderClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.sendgrid.com") },
            Options.Create(new EmailOptions
            {
                ApiKey = "api-key",
                FromAddress = "noreply@lari.test"
            }));

        var result = await client.SendAsync(
            new EmailProviderMessage(
                "noreply@lari.test", "LARI", "recipient@example.com", "Subject", "Body"),
            "outreach:tenant:sequence:1",
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("/v3/mail/send", captured!.RequestUri!.AbsolutePath);
        Assert.Equal("outreach:tenant:sequence:1", captured.Headers.GetValues("X-Idempotency-Key").Single());
        using var json = JsonDocument.Parse(body!);
        Assert.Equal("recipient@example.com", json.RootElement.GetProperty("personalizations")[0].GetProperty("to")[0].GetProperty("email").GetString());
    }

    private sealed class RecordingProvider : IEmailProviderClient
    {
        public EmailProviderMessage? Message { get; private set; }
        public string? IdempotencyKey { get; private set; }

        public Task<OutboundSendResult> SendAsync(
            EmailProviderMessage message,
            string idempotencyKey,
            CancellationToken cancellationToken)
        {
            Message = message;
            IdempotencyKey = idempotencyKey;
            return Task.FromResult(OutboundSendResult.Success("email-provider-1"));
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => handler(request);
    }
}
