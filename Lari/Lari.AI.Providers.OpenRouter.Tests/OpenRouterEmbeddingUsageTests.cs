using System.Net;
using System.Text;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Providers.OpenRouter.Embeddings;
using Xunit;

namespace Lari.AI.Providers.OpenRouter.Tests;

public sealed class OpenRouterEmbeddingUsageTests
{
    [Fact]
    public async Task GenerateAsync_ReadsTheSnakeCaseUsageOfTheResponse()
    {
        const string body = """
            {"object":"list","model":"openai/text-embedding-3-small",
             "data":[{"object":"embedding","index":0,"embedding":[0.1,0.2]}],
             "usage":{"prompt_tokens":5,"total_tokens":5}}
            """;
        using var http = new HttpClient(new StubHandler(body));
        using var generator = new OpenRouterEmbeddingGenerator(
            new OpenRouterOptions { ApiKey = "k", BaseUrl = "https://router.example.test/api/v1" },
            http);

        var result = await generator.GenerateAsync(["hello"], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(5, result.Usage?.TotalTokenCount);
        Assert.Equal(5, result.Usage?.InputTokenCount);
    }

    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
    }
}
