using Lari.AI.Providers.OpenRouter.Chat;
using Microsoft.Extensions.AI;
using System.Net;
using System.Text;
using Lari.AI.Providers.OpenRouter.Configuration;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Providers.OpenRouter.Tests;

public sealed class OpenRouterChatClientFactoryTests
{
    // The tenant fixtures use an example host, so the operator list names it.
    private static readonly IOptions<OpenRouterHostPolicy> TestPolicy =
        Options.Create(new OpenRouterHostPolicy { AllowedBaseHosts = ["example.test"] });

    private const string CompletionJson = """
        {
          "id": "gen-1",
          "model": "openai/gpt-4o-mini",
          "choices": [
            { "index": 0, "message": { "role": "assistant", "content": "hello" }, "finish_reason": "stop" }
          ],
          "usage": { "prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2 }
        }
        """;

    [Fact]
    public async Task TwoClientsForTheSameKey_SendTheirRequestsThroughTheSameHandler()
    {
        var handler = new RecordingHandler();
        var factory = new OpenRouterChatClientFactory(handler: handler, hostPolicy: TestPolicy);

        using var first = factory.CreateClient("openrouter", Config("key-1"));
        using var second = factory.CreateClient("openrouter", Config("key-1"));
        await first.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken);
        await second.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.Calls.Count);
        Assert.All(handler.Calls, call => Assert.Equal("Bearer key-1", call.Authorization));
    }

    [Fact]
    public async Task ClientsForDifferentKeys_KeepTheirOwnAuthorizationHeaders()
    {
        var handler = new RecordingHandler();
        var factory = new OpenRouterChatClientFactory(handler: handler, hostPolicy: TestPolicy);

        using var keyA = factory.CreateClient("openrouter", Config("key-A"));
        using var keyB = factory.CreateClient("openrouter", Config("key-B"));
        await keyA.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken);
        await keyB.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "Bearer key-A", "Bearer key-B" }, handler.Calls.Select(call => call.Authorization).ToArray());
    }

    [Fact]
    public async Task WithAnHttpClientFactory_EachClientResolvesItsHttpClientByName()
    {
        var handler = new RecordingHandler();
        var httpClientFactory = new RecordingHttpClientFactory(handler);
        var factory = new OpenRouterChatClientFactory(httpClientFactory, hostPolicy: TestPolicy);

        using var first = factory.CreateClient("openrouter", Config("key-1"));
        using var second = factory.CreateClient("openrouter", Config("key-1"));
        await first.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken);
        await second.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { OpenRouterChatClientFactory.HttpClientName, OpenRouterChatClientFactory.HttpClientName }, httpClientFactory.RequestedNames.ToArray());
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public void Factory_AppliesTenMinuteDefaultRequestTimeout()
    {
        var httpClientFactory = new RecordingHttpClientFactory(new RecordingHandler());
        var factory = new OpenRouterChatClientFactory(httpClientFactory, hostPolicy: TestPolicy);

        using var client = factory.CreateClient("openrouter", Config("key-1"));

        Assert.Equal(TimeSpan.FromMinutes(10), httpClientFactory.Clients.Single().Timeout);
    }

    [Fact]
    public void Factory_AppliesConfiguredRequestTimeout()
    {
        var config = Config("key-1");
        config["TimeoutSeconds"] = "240";
        var httpClientFactory = new RecordingHttpClientFactory(new RecordingHandler());
        var factory = new OpenRouterChatClientFactory(httpClientFactory, hostPolicy: TestPolicy);

        using var client = factory.CreateClient("openrouter", config);

        Assert.Equal(TimeSpan.FromMinutes(4), httpClientFactory.Clients.Single().Timeout);
    }

    private static Dictionary<string, string> Config(string apiKey) => new()
    {
        ["ApiKey"] = apiKey,
        ["Model"] = "openai/gpt-4o-mini",
        ["BaseUrl"] = "https://router.example.test/api/v1",
    };

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<(string? Authorization, Uri? Uri)> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add((request.Headers.Authorization?.ToString(), request.RequestUri));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(CompletionJson, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class RecordingHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public List<string> RequestedNames { get; } = [];
        public List<HttpClient> Clients { get; } = [];

        public HttpClient CreateClient(string name)
        {
            RequestedNames.Add(name);
            var client = new HttpClient(handler, disposeHandler: false);
            Clients.Add(client);
            return client;
        }
    }
}
