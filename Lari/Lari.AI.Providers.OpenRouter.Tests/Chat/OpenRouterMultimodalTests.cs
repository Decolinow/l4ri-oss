using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.OpenRouter.Tests.Chat;

public sealed class OpenRouterMultimodalTests
{
    [Fact]
    public async Task GetResponseAsync_PreservesDataAndUriImagePartsInUserMessage()
    {
        string? capturedBody = null;
        using var handler = new StubHandler(request =>
        {
            capturedBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"id":"gen-1","choices":[{"message":{"role":"assistant","content":"seen"},"finish_reason":"stop"}]}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        using var http = new HttpClient(handler);
        var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openai/gpt-4o-mini" },
            http);

        var message = new ChatMessage(
            ChatRole.User,
            [
                new TextContent("Describe these images"),
                new DataContent(new byte[] { 1, 2, 3, 4 }, "image/png"),
                new UriContent(new Uri("https://example.test/photo.jpg"), "image/jpeg")
            ]);

        await client.GetResponseAsync([message], cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody);
        var content = doc.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal(JsonValueKind.Array, content.ValueKind);
        var parts = content.EnumerateArray().ToArray();
        Assert.Equal(3, parts.Length);
        Assert.Equal("text", parts[0].GetProperty("type").GetString());
        Assert.Equal("Describe these images", parts[0].GetProperty("text").GetString());
        Assert.Equal("image_url", parts[1].GetProperty("type").GetString());
        Assert.Equal("data:image/png;base64,AQIDBA==", parts[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal("image_url", parts[2].GetProperty("type").GetString());
        Assert.Equal("https://example.test/photo.jpg", parts[2].GetProperty("image_url").GetProperty("url").GetString());
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
