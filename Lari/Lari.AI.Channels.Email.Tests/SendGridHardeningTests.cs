using System.Net;
using System.Text;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Email.Configuration;
using Lari.AI.Channels.Email.Domain;
using Lari.AI.Channels.Email.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.Email.Tests;

/// <summary>Redirects, bounded responses, deadlines and key redaction of the SendGrid client.</summary>
public sealed class SendGridHardeningTests
{
    private const string ApiKey = "SG.secret-api-key-value";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public readonly List<string> Requests = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
            {
                Requests.Add($"{request.Method} {request.RequestUri}");
            }

            return send(request, cancellationToken);
        }
    }

    private static async Task<HttpResponseMessage> Hang(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }

    private static HttpResponseMessage Text(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static Task<OutboundSendResult> Send(HttpMessageHandler handler)
    {
        var client = new SendGridEmailProviderClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.sendgrid.com") },
            Options.Create(new EmailOptions { ApiKey = ApiKey, FromAddress = "noreply@lari.test", RequestTimeoutSeconds = 1 }));
        return client.SendAsync(
            new EmailProviderMessage("noreply@lari.test", "LARI", "to@example.com", "Hello", "Body"), "idem-1", Ct);
    }

    [Fact]
    public async Task RedirectedSend_IsAFailureWithItsStatusAndNotFollowed()
    {
        var handler = new DelegateHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://elsewhere.example/steal");
            return Task.FromResult(response);
        });

        var result = await Send(handler);

        Assert.False(result.IsSuccess);
        Assert.Equal("302", result.ErrorCode);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AcceptedSend_WithoutMessageIdHeader_HasUnknownExternalIdNotTheIdempotencyKey()
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted)));

        var result = await Send(handler);

        Assert.True(result.IsSuccess);
        Assert.Null(result.ExternalMessageId);
    }

    [Fact]
    public async Task AcceptedSend_WithBlankMessageIdHeader_HasUnknownExternalId()
    {
        var handler = new DelegateHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Accepted);
            response.Headers.TryAddWithoutValidation("X-Message-Id", " ");
            return Task.FromResult(response);
        });

        var result = await Send(handler);

        Assert.True(result.IsSuccess);
        Assert.Null(result.ExternalMessageId);
    }

    [Fact]
    public async Task AcceptedSend_WithMessageIdHeader_ReportsThatId()
    {
        var handler = new DelegateHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Accepted);
            response.Headers.TryAddWithoutValidation("X-Message-Id", "sg-123");
            return Task.FromResult(response);
        });

        var result = await Send(handler);

        Assert.True(result.IsSuccess);
        Assert.Equal("sg-123", result.ExternalMessageId);
    }

    [Fact]
    public async Task OversizedResponse_IsNotRetryableResponseTooLarge()
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(Text(HttpStatusCode.BadRequest, new string('x', 300 * 1024))));

        var result = await Send(handler);

        Assert.Equal("response_too_large", result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task SendThatTimesOut_IsOutcomeUnknownAndNotRetryable()
    {
        var handler = new DelegateHandler((_, ct) => Hang(ct));

        var result = await Send(handler);

        Assert.Equal("email_outcome_unknown", result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task AmbiguousTransportFailure_IsOutcomeUnknown()
    {
        var handler = new DelegateHandler((_, _) => throw new HttpRequestException("connection reset by peer"));

        var result = await Send(handler);

        Assert.Equal("email_outcome_unknown", result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task FailureBeforeAConnectionExisted_IsATransportErrorThatMayBeRetried()
    {
        var handler = new DelegateHandler((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"));

        var result = await Send(handler);

        Assert.Equal("transport_error", result.ErrorCode);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task FailureText_NeverCarriesTheApiKeyAndIsBounded()
    {
        var body = "{\"errors\":[{\"message\":\"bad Bearer " + ApiKey + " " + ApiKey + " " + new string('y', 2000) + "\"}]}";
        var handler = new DelegateHandler((_, _) => Task.FromResult(Text(HttpStatusCode.Unauthorized, body)));

        var result = await Send(handler);

        Assert.Equal("401", result.ErrorCode);
        Assert.DoesNotContain(ApiKey, result.ErrorDescription, StringComparison.Ordinal);
        Assert.True(result.ErrorDescription!.Length <= 1_000);
    }

    [Fact]
    public async Task TransportFailureText_NeverCarriesTheApiKey()
    {
        var handler = new DelegateHandler((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused for " + ApiKey));

        var result = await Send(handler);

        Assert.DoesNotContain(ApiKey, result.ErrorDescription, StringComparison.Ordinal);
    }

    [Fact]
    public void RegisteredClient_NeverFollowsRedirects()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddEmail(configuration);
        using var provider = services.BuildServiceProvider();

        var factoryOptions = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get("IEmailProviderClient");
        var builder = provider.GetRequiredService<HttpMessageHandlerBuilder>();
        foreach (var action in factoryOptions.HttpMessageHandlerBuilderActions)
        {
            action(builder);
        }

        using var handler = Assert.IsType<SocketsHttpHandler>(builder.PrimaryHandler);
        Assert.False(handler.AllowAutoRedirect);
        Assert.Equal(Timeout.InfiniteTimeSpan, provider.GetRequiredService<IHttpClientFactory>().CreateClient("IEmailProviderClient").Timeout);
    }
}
