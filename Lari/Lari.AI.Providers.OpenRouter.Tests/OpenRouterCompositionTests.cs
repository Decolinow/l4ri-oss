using System.Net;
using System.Text;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Embeddings;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Providers.OpenRouter.Tests;

/// <summary>
/// The tenant factories use the named client that <c>AddOpenRouter()</c> registers, so the handler configured for that name
/// (no redirects) applies to chat and embeddings, and every name the factories use is registered.
/// </summary>
public sealed class OpenRouterCompositionTests
{
    private const string CompletionJson = """
        {"id":"gen-1","model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}
        """;

    private const string EmbeddingJson = """
        {"object":"list","data":[{"object":"embedding","embedding":[0.1,0.2],"index":0}],"model":"m","usage":{"prompt_tokens":1,"total_tokens":1}}
        """;

    private static Dictionary<string, string> Tenant(string? baseUrl = null)
    {
        var config = new Dictionary<string, string> { ["ApiKey"] = "tenant-key", ["Model"] = "m", ["EmbedModel"] = "e" };
        if (baseUrl is not null)
        {
            config["BaseUrl"] = baseUrl;
        }

        return config;
    }

    private static ServiceProvider Provider(RecordingHandler? handler = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddOpenRouter();
        if (handler is not null)
        {
            services.AddHttpClient(OpenRouterChatClientFactory.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        }

        return services.BuildServiceProvider();
    }

    [Fact]
    public void BothFactoriesUseTheSameNameAndThatNameIsRegistered()
    {
        using var provider = Provider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>();

        Assert.Equal("lari-openrouter", OpenRouterChatClientFactory.HttpClientName);
        Assert.Equal(OpenRouterChatClientFactory.HttpClientName, OpenRouterEmbeddingGeneratorFactory.HttpClientName);
        foreach (var name in new[] { OpenRouterChatClientFactory.HttpClientName, OpenRouterEmbeddingGeneratorFactory.HttpClientName })
        {
            Assert.NotEmpty(monitor.Get(name).HttpMessageHandlerBuilderActions);
        }

        Assert.Empty(monitor.Get("openrouter").HttpMessageHandlerBuilderActions);
    }

    [Fact]
    public async Task TheChatFactoryUsesTheHandlerOfTheRegisteredClient()
    {
        var handler = new RecordingHandler(CompletionJson);
        using var provider = Provider(handler);
        var factory = Assert.Single(provider.GetServices<IChatClientFactory>());

        using var client = factory.CreateClient("openrouter", Tenant());
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("Bearer tenant-key", request.Authorization);
        Assert.Equal("openrouter.ai", request.Uri!.Host);
    }

    [Fact]
    public async Task TheEmbeddingFactoryUsesTheHandlerOfTheRegisteredClient()
    {
        var handler = new RecordingHandler(EmbeddingJson);
        using var provider = Provider(handler);
        var factory = Assert.Single(provider.GetServices<IEmbeddingGeneratorFactory>());

        using var generator = factory.CreateGenerator("openrouter", Tenant());
        await generator.GenerateAsync(["hello"], cancellationToken: TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("Bearer tenant-key", request.Authorization);
        Assert.Equal("openrouter.ai", request.Uri!.Host);
    }

    [Fact]
    public void TheRegisteredClientDoesNotFollowRedirectsAndCarriesNoDefaultHeaders()
    {
        using var provider = Provider();
        var factoryOptions = provider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>()
            .Get(OpenRouterChatClientFactory.HttpClientName);
        var builder = provider.GetRequiredService<HttpMessageHandlerBuilder>();
        foreach (var action in factoryOptions.HttpMessageHandlerBuilderActions)
        {
            action(builder);
        }

        using var handler = Assert.IsType<SocketsHttpHandler>(builder.PrimaryHandler);
        Assert.False(handler.AllowAutoRedirect);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(OpenRouterChatClientFactory.HttpClientName);
        Assert.Empty(client.DefaultRequestHeaders);
        Assert.Null(client.BaseAddress);
    }

    internal sealed class RecordingHandler(string json, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<(string? Authorization, Uri? Uri)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Headers.Authorization?.ToString(), request.RequestUri));
            var response = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            if ((int)status is >= 300 and < 400)
            {
                response.Headers.Location = new Uri("https://evil.example/steal");
            }

            return Task.FromResult(response);
        }
    }
}
