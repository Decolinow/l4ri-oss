using System.Net;
using System.Text;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Providers.OpenRouter.Embeddings;
using Xunit;

namespace Lari.AI.Providers.OpenRouter.Tests;

/// <summary>A failed embedding call surfaces a categorized error whose message holds a bounded part of the response.</summary>
public sealed class OpenRouterEmbeddingErrorTests
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, LariErrorCategory.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests, LariErrorCategory.RateLimited)]
    [InlineData(HttpStatusCode.BadRequest, LariErrorCategory.InvalidRequest)]
    [InlineData(HttpStatusCode.InternalServerError, LariErrorCategory.InternalError)]
    public async Task AFailedCall_IsALariExceptionWithTheMatchingCategory(HttpStatusCode status, LariErrorCategory expected)
    {
        using var http = new HttpClient(new StubHandler(status, "boom"));
        using var generator = new OpenRouterEmbeddingGenerator(
            new OpenRouterOptions { ApiKey = "k", BaseUrl = "https://router.example.test/api/v1" }, http);

        var ex = await Assert.ThrowsAsync<LariException>(() =>
            generator.GenerateAsync(["x"], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(expected, ex.Category);
        Assert.Contains("boom", ex.Message);
    }

    [Fact]
    public async Task AHugeErrorBody_IsTruncatedInTheMessage()
    {
        using var http = new HttpClient(new StubHandler(HttpStatusCode.BadGateway, new string('A', 50_000)));
        using var generator = new OpenRouterEmbeddingGenerator(
            new OpenRouterOptions { ApiKey = "k", BaseUrl = "https://router.example.test/api/v1" }, http);

        var ex = await Assert.ThrowsAsync<LariException>(() =>
            generator.GenerateAsync(["x"], cancellationToken: TestContext.Current.CancellationToken));

        Assert.True(ex.Message.Length < 700, ex.Message.Length.ToString());
        Assert.Contains("[truncated]", ex.Message);
    }

    [Fact]
    public async Task AnOutOfOrderResponse_IsReturnedInTheOrderOfTheInputs()
    {
        const string body = "{\"object\":\"list\",\"model\":\"m\",\"data\":[{\"object\":\"embedding\",\"index\":1,\"embedding\":[2.0]},{\"object\":\"embedding\",\"index\":0,\"embedding\":[1.0]}],\"usage\":{\"prompt_tokens\":2,\"total_tokens\":2}}";
        using var http = new HttpClient(new StubHandler(HttpStatusCode.OK, body));
        using var generator = new OpenRouterEmbeddingGenerator(
            new OpenRouterOptions { ApiKey = "k", BaseUrl = "https://router.example.test/api/v1" }, http);

        var result = await generator.GenerateAsync(["first", "second"], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1.0f, result[0].Vector.Span[0]);
        Assert.Equal(2.0f, result[1].Vector.Span[0]);
    }

    [Theory]
    [InlineData("[{\"object\":\"embedding\",\"index\":0,\"embedding\":[1.0]}]")]
    [InlineData("[{\"object\":\"embedding\",\"index\":0,\"embedding\":[1.0]},{\"object\":\"embedding\",\"index\":0,\"embedding\":[2.0]},{\"object\":\"embedding\",\"index\":5,\"embedding\":[3.0]}]")]
    public async Task AWrongCountOrABrokenIndex_IsAProviderErrorAndNotAShiftOfVectors(string data)
    {
        var body = "{\"object\":\"list\",\"model\":\"m\",\"data\":" + data + ",\"usage\":{\"prompt_tokens\":2,\"total_tokens\":2}}";
        using var http = new HttpClient(new StubHandler(HttpStatusCode.OK, body));
        using var generator = new OpenRouterEmbeddingGenerator(
            new OpenRouterOptions { ApiKey = "k", BaseUrl = "https://router.example.test/api/v1" }, http);

        var ex = await Assert.ThrowsAsync<LariException>(() =>
            generator.GenerateAsync(["first", "second"], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.ProviderError, ex.Category);
    }

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "text/plain") });
    }
}
