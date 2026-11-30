using Lari.AI.Providers.ZAI.Configuration;
using Lari.AI.Providers.ZAI.Embeddings;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Providers.ZAI.Tests;

/// <summary>
/// Regression: the Z.ai embedding request used to
/// hit <c>https://api.z.ai/v1/embeddings</c>, which returns an nginx 404
/// because the global endpoint does not serve embeddings. The default base URL
/// is now the OpenAI-compatible <c>https://api.z.ai/api/paas/v4</c>, and
/// <see cref="ZAIOptions.EmbeddingModel"/> takes precedence over
/// <see cref="ZAIOptions.Model"/>. All requests are routed through a stub
/// handler, so the test is fully deterministic.
/// </summary>
public sealed class ZAIEmbeddingGeneratorTests
{
    [Fact]
    public async Task GenerateAsync_UsesTheEmbeddingCompatibleBaseUrl()
    {
        var captured = new CapturedRequest();
        var generator = new ZAIEmbeddingGenerator(
            new ZAIOptions
            {
                ApiKey = "test-key",
                Model = "glm-4.5"
            },
            new HttpClient(captured));

        var result = await generator.GenerateAsync(
            ["hello"],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ZAIOptions.DefaultBaseUrl, "https://api.z.ai/api/paas/v4");
        Assert.StartsWith("https://api.z.ai/api/paas/v4/", captured.Uri.ToString());
        Assert.EndsWith("embeddings", captured.Uri.AbsolutePath);
        Assert.Single(result);
    }

    [Fact]
    public async Task GenerateAsync_SendsEmbeddingModelWhenConfigured()
    {
        var captured = new CapturedRequest();
        var generator = new ZAIEmbeddingGenerator(
            new ZAIOptions
            {
                ApiKey = "test-key",
                Model = "glm-4.5",
                EmbeddingModel = "z-embedding-2"
            },
            new HttpClient(captured));

        await generator.GenerateAsync(
            ["hello"],
            cancellationToken: TestContext.Current.CancellationToken);

        using var document = JsonDocument.Parse(captured.Body);
        Assert.Equal("z-embedding-2", document.RootElement.GetProperty("model").GetString());
        Assert.Equal("z-embedding-2", generator.Metadata.DefaultModelId);
    }

    [Fact]
    public async Task GenerateAsync_FallsBackToChatModelWhenEmbeddingModelIsEmpty()
    {
        var captured = new CapturedRequest();
        var generator = new ZAIEmbeddingGenerator(
            new ZAIOptions
            {
                ApiKey = "test-key",
                Model = "glm-4.5"
            },
            new HttpClient(captured));

        await generator.GenerateAsync(
            ["hello"],
            cancellationToken: TestContext.Current.CancellationToken);

        using var document = JsonDocument.Parse(captured.Body);
        Assert.Equal("glm-4.5", document.RootElement.GetProperty("model").GetString());
        Assert.Equal("glm-4.5", generator.Metadata.DefaultModelId);
    }

    [Fact]
    public async Task GenerateAsync_SurfacesUsageFromTheResponse()
    {
        var generator = new ZAIEmbeddingGenerator(
            new ZAIOptions
            {
                ApiKey = "test-key",
                Model = "glm-4.5",
                EmbeddingModel = "z-embedding-2"
            },
            new HttpClient(new CapturedRequest()));

        var result = await generator.GenerateAsync(
            ["hello", "world"],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(result.Usage);
        Assert.Equal(14, result.Usage.InputTokenCount);
        Assert.Equal(14, result.Usage.TotalTokenCount);
    }

    private sealed class CapturedRequest : HttpMessageHandler
    {
        public Uri Uri { get; private set; } = null!;
        public string Body { get; private set; } = string.Empty;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Uri = request.RequestUri!;
            Body = request.Content is null
                ? string.Empty
                : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();

            const string payload = "{\"object\":\"list\",\"data\":[{\"object\":\"embedding\",\"embedding\":[0.1,0.2,0.3],\"index\":0}],\"model\":\"z-embedding-2\",\"usage\":{\"prompt_tokens\":14,\"total_tokens\":14}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }
    }
}
