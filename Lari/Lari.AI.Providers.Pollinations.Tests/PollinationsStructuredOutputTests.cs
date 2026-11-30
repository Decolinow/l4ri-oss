using System.Net;
using System.Text.Json;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Pollinations.Chat;
using Lari.AI.Providers.Pollinations.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Pollinations.Tests;

/// <summary>The Pollinations text endpoint cannot honor a response format, so it refuses before sending.</summary>
public sealed class PollinationsStructuredOutputTests
{
    private static ChatOptions SchemaOptions()
        => new() { ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone(), "x") };

    [Fact]
    public async Task AResponseFormatIsRefusedBeforeAnythingIsSent()
    {
        var calls = 0;
        using var client = new PollinationsChatClient(
            new PollinationsOptions { ApiKey = "key", BaseUrl = "https://gen.pollinations.ai" },
            new HttpClient(new Handler(() => calls++)));

        var error = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Hi")], SchemaOptions(), TestContext.Current.CancellationToken));
        var streamError = await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "Hi")], SchemaOptions(), TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.All([error, streamError], e =>
        {
            Assert.Equal(LariErrorCategory.InvalidRequest, e.Category);
            Assert.False(e.IsRetryable);
            Assert.Equal(StructuredOutputErrors.UnsupportedCode, e.Data[StructuredOutputErrors.DataKey]);
            Assert.Contains("pollinations", e.Message, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Equal(0, calls);
    }

    private sealed class Handler(Action onSend) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onSend();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        }
    }
}
