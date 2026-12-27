using Lari.AI.Providers.ZAI.Chat;
using Microsoft.Extensions.AI;
using System.Net;
using System.Text;
using Lari.AI.Providers.ZAI.Configuration;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Providers.ZAI.Tests;

public sealed class ZAIChatClientFactoryTests
{
    // The tenant fixtures use an example host, so the operator list names it.
    private static readonly IOptions<ZAIHostPolicy> TestPolicy =
        Options.Create(new ZAIHostPolicy { AllowedBaseHosts = ["example.test"] });

    private const string CompletionJson = """
        {
          "id": "gen-1",
          "model": "glm-4",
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
        var factory = new ZAIChatClientFactory(handler: handler, hostPolicy: TestPolicy);

        using var first = factory.CreateClient("zai", Config("key-1"));
        using var second = factory.CreateClient("zai", Config("key-1"));
        await first.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken);
        await second.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.Authorizations.Count);
        Assert.All(handler.Authorizations, authorization => Assert.Equal("Bearer key-1", authorization));
    }

    [Fact]
    public async Task ClientsForDifferentKeys_KeepTheirOwnAuthorizationHeaders()
    {
        var handler = new RecordingHandler();
        var factory = new ZAIChatClientFactory(handler: handler, hostPolicy: TestPolicy);

        using var keyA = factory.CreateClient("zai", Config("key-A"));
        using var keyB = factory.CreateClient("zai", Config("key-B"));
        await keyA.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken);
        await keyB.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "Bearer key-A", "Bearer key-B" }, handler.Authorizations.ToArray());
    }

    [Fact]
    public async Task WithAnHttpClientFactory_EachClientResolvesItsHttpClientByName()
    {
        var handler = new RecordingHandler();
        var httpClientFactory = new RecordingHttpClientFactory(handler);
        var factory = new ZAIChatClientFactory(httpClientFactory, hostPolicy: TestPolicy);

        using var first = factory.CreateClient("zai", Config("key-1"));
        using var second = factory.CreateClient("zai", Config("key-1"));
        await first.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken);
        await second.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { ZAIChatClientFactory.HttpClientName, ZAIChatClientFactory.HttpClientName }, httpClientFactory.RequestedNames.ToArray());
        Assert.Equal(2, handler.Authorizations.Count);
    }

    [Fact]
    public async Task CachedTokensAreReportedSeparatelyFromUncachedInput()
    {
        // prompt_tokens includes the cached part. Reporting it unchanged charged the cached tokens twice, and
        // the cached count was read but dropped.
        const string json = """
            {
              "id": "gen-2",
              "model": "glm-4",
              "choices": [
                { "index": 0, "message": { "role": "assistant", "content": "hello" }, "finish_reason": "stop" }
              ],
              "usage": {
                "prompt_tokens": 10, "completion_tokens": 2, "total_tokens": 12,
                "prompt_tokens_details": { "cached_tokens": 6 }
              }
            }
            """;
        var factory = new ZAIChatClientFactory(handler: new FixedBodyHandler(json), hostPolicy: TestPolicy);

        using var client = factory.CreateClient("zai", Config("key-1"));
        var result = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken);

        Assert.Equal(4, result.Usage!.InputTokenCount);
        Assert.Equal(6, result.Usage.CachedInputTokenCount);
        Assert.Equal(12, result.Usage.TotalTokenCount);
    }

    [Fact]
    public async Task ReasoningTokensAreReportedAsAPartOfTheOutput()
    {
        const string json = """
            {
              "id": "gen-3",
              "model": "glm-4",
              "choices": [
                { "index": 0, "message": { "role": "assistant", "content": "hello" }, "finish_reason": "stop" }
              ],
              "usage": {
                "prompt_tokens": 10, "completion_tokens": 50, "total_tokens": 60,
                "completion_tokens_details": { "reasoning_tokens": 40 }
              }
            }
            """;
        var factory = new ZAIChatClientFactory(handler: new FixedBodyHandler(json), hostPolicy: TestPolicy);

        using var client = factory.CreateClient("zai", Config("key-1"));
        var result = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], null, TestContext.Current.CancellationToken);

        Assert.Equal(50, result.Usage!.OutputTokenCount);
        Assert.Equal(40, result.Usage.ReasoningTokenCount);
    }

    private static Dictionary<string, string> Config(string apiKey) => new()
    {
        ["ApiKey"] = apiKey,
        ["Model"] = "glm-4",
        ["BaseUrl"] = "https://zai.example.test/api/paas/v4",
    };

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string?> Authorizations { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorizations.Add(request.Headers.Authorization?.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(CompletionJson, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class FixedBodyHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }

    private sealed class RecordingHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public List<string> RequestedNames { get; } = [];

        public HttpClient CreateClient(string name)
        {
            RequestedNames.Add(name);
            return new HttpClient(handler, disposeHandler: false);
        }
    }
}
