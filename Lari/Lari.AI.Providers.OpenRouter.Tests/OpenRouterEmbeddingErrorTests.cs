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

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "text/plain") });
    }
}
