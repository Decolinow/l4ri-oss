using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicServerFallbackTests
{
    private const string FallbackBlock =
        """{"type":"fallback","from":{"model":"claude-opus-5-5"},"to":{"model":"claude-opus-4-8"},"trigger":{"type":"refusal","category":"cyber"}}""";

    private static readonly string Answered =
        """{"id":"m1","model":"claude-opus-4-8","stop_reason":"end_turn","content":[""" + FallbackBlock + """,{"type":"text","text":"ok"}]}""";

    [Fact]
    public async Task ASupportedModelAsksForTheDefaultFallbackAndReplaysTheBlockAsItCame()
    {
        var handler = new Handler(Answered);
        using var client = Client(handler, "claude-opus-5-5");
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("claude-opus-4-8", response.ModelId);
        Assert.Equal("claude-opus-4-8", response.AdditionalProperties!["lari.anthropic.fallback_model"]);
        Assert.Equal("server-side-fallback-2026-07-01", handler.Beta);
        using (var first = JsonDocument.Parse(handler.Body!))
            Assert.Equal("default", first.RootElement.GetProperty("fallbacks").GetString());

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi"), response.Messages[0], new ChatMessage(ChatRole.User, "more")],
            cancellationToken: TestContext.Current.CancellationToken);

        using var second = JsonDocument.Parse(handler.Body!);
        var replayed = second.RootElement.GetProperty("messages")[1].GetProperty("content")[0];
        using var sent = JsonDocument.Parse(FallbackBlock);
        Assert.True(JsonElement.DeepEquals(sent.RootElement, replayed));
    }

    [Theory]
    [InlineData("claude-haiku-5-5", AnthropicOptions.DefaultBaseUrl)]
    [InlineData("claude-opus-5-5", "https://gateway.example.test")]
    public async Task OtherModelsAndHostsSendNoFallback(string model, string baseUrl)
    {
        var handler = new Handler("""{"id":"m1","model":"x","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}]}""");
        using var client = Client(handler, model, baseUrl);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.Body!);
        Assert.False(body.RootElement.TryGetProperty("fallbacks", out _));
        Assert.Null(handler.Beta);
    }

    [Fact]
    public async Task ARefusedTurnRunsNoTool()
    {
        var handler = new Handler("""{"id":"m1","model":"x","stop_reason":"refusal","content":[{"type":"tool_use","id":"t1","name":"f","input":{}}]}""");
        using var client = Client(handler, "claude-opus-5-5");
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(response.Messages[0].Contents.OfType<FunctionCallContent>());
    }

    private static AnthropicChatClient Client(HttpMessageHandler handler, string model, string baseUrl = AnthropicOptions.DefaultBaseUrl)
        => new(new AnthropicOptions { ApiKey = "test-key", Model = model, BaseUrl = baseUrl, ServerSideFallback = true }, new HttpClient(handler));

    private sealed class Handler(string response) : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public string? Beta { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Beta = request.Headers.TryGetValues("anthropic-beta", out var values) ? string.Join(",", values) : null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
    }
}
