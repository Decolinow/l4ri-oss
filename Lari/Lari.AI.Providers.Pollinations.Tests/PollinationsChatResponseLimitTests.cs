using System.Net;
using System.Text;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Pollinations.Chat;
using Lari.AI.Providers.Pollinations.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Pollinations.Tests;

/// <summary>The non-streaming answer of the Pollinations text endpoint is read with a size limit, not whole.</summary>
public sealed class PollinationsChatResponseLimitTests
{
    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond());
    }

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static PollinationsChatClient Client(PollinationsOptions options, Func<HttpResponseMessage> respond)
        => new(options, new HttpClient(new Handler(respond)));

    [Fact]
    public async Task AnAnswerLargerThanTheLimit_IsRefusedWhileItIsRead()
    {
        var huge = "{\"choices\":[{\"message\":{\"content\":\"" + new string('x', 5_000) + "\"}}]}";
        using var client = Client(new PollinationsOptions { MaxChatResponseBytes = 1_000 }, () => Json(huge));

        var error = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Hi")], null, TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.ProviderError, error.Category);
        Assert.Contains("1000", error.Message);
    }

    [Fact]
    public async Task AnAnswerWithinTheLimit_IsReadAsBefore()
    {
        using var client = Client(
            new PollinationsOptions { MaxChatResponseBytes = 10_000 },
            () => Json("{\"id\":\"c1\",\"choices\":[{\"message\":{\"content\":\"hello\"},\"finish_reason\":\"stop\"}]}"));

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], null, TestContext.Current.CancellationToken);

        Assert.Equal("hello", response.Text);
    }
}
