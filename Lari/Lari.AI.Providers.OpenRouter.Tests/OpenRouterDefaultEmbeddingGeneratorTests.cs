using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Providers.OpenRouter.Embeddings;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Net;
using Xunit;

namespace Lari.AI.Providers.OpenRouter.Tests;

public sealed class OpenRouterDefaultEmbeddingGeneratorTests
{
    [Fact]
    public void ConfiguredOpenRouter_IsRegisteredAsTheHostDefault()
    {
        var services = new ServiceCollection();
        using var httpClientFactory = new RecordingHttpClientFactory();
        services.AddSingleton<IOptions<OpenRouterOptions>>(Options.Create(new OpenRouterOptions
        {
            ApiKey = "test-key",
            BaseUrl = "https://router.example.test/api/v1",
            EmbedModel = "test-embedding-model"
        }));
        services.AddSingleton<IHttpClientFactory>(httpClientFactory);
        services.AddOpenRouterDefaultEmbeddingGenerator(_ => new StubEmbeddingGenerator());

        using var provider = services.BuildServiceProvider();
        var generator = provider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();

        Assert.IsType<OpenRouterEmbeddingGenerator>(generator);
        Assert.Equal("lari-openrouter", Assert.Single(httpClientFactory.RequestedNames));
    }

    [Fact]
    public void MissingApiKey_UsesTheHostFallbackWithoutCreatingAnHttpClient()
    {
        var services = new ServiceCollection();
        var fallback = new StubEmbeddingGenerator();
        using var httpClientFactory = new RecordingHttpClientFactory();
        services.AddSingleton<IOptions<OpenRouterOptions>>(Options.Create(new OpenRouterOptions()));
        services.AddSingleton<IHttpClientFactory>(httpClientFactory);
        services.AddOpenRouterDefaultEmbeddingGenerator(_ => fallback);

        using var provider = services.BuildServiceProvider();
        var generator = provider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();

        Assert.Same(fallback, generator);
        Assert.Empty(httpClientFactory.RequestedNames);
    }

    private sealed class RecordingHttpClientFactory : IHttpClientFactory, IDisposable
    {
        private readonly List<HttpClient> _clients = [];

        public List<string> RequestedNames { get; } = [];

        public HttpClient CreateClient(string name)
        {
            RequestedNames.Add(name);
            var client = new HttpClient(new NoRequestHandler());
            _clients.Add(client);
            return client;
        }

        public void Dispose()
        {
            foreach (var client in _clients)
            {
                client.Dispose();
            }
        }
    }

    private sealed class NoRequestHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotImplemented));
    }

    private sealed class StubEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public EmbeddingGeneratorMetadata Metadata => new("stub");

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public void Dispose() { }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType.IsInstanceOfType(this) ? this : null;
    }
}
