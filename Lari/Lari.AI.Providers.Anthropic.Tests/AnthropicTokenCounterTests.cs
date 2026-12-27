using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicTokenCounterTests
{
    private sealed class Handler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? Path { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Path = request.RequestUri!.AbsolutePath;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    // One token per message, so the fallback's share of a count is visible.
    private sealed class PerMessage : ITokenCounter
    {
        public string? ProviderName => null;
        public string? ModelId => null;
        public int CountTokens(IReadOnlyList<ChatMessage> messages) => messages.Count;
        public int CountTokens(string text) => 1;
    }

    private static AnthropicChatClient Client(Handler handler)
        => new(new AnthropicOptions { ApiKey = "key", Model = "claude-test", ExactTokenCounting = true }, new HttpClient(handler));

    [Fact]
    public async Task CountsOnceAndReusesThePrefix()
    {
        var handler = new Handler(HttpStatusCode.OK, """{"input_tokens":100}""");
        using var client = Client(handler);
        var counter = (IAsyncTokenCounter)client.CreateCounter(null, new PerMessage());
        List<ChatMessage> messages = [new(ChatRole.User, "hello")];

        Assert.Equal(100, await counter.CountTokensAsync(messages, TestContext.Current.CancellationToken));
        Assert.Equal(100, await counter.CountTokensAsync(messages, TestContext.Current.CancellationToken));
        messages.Add(new(ChatRole.Assistant, "hi"));

        Assert.Equal(101, counter.CountTokens(messages));
        Assert.Equal(1, handler.Calls);
        Assert.EndsWith("/v1/messages/count_tokens", handler.Path!, StringComparison.Ordinal);
        using var sent = JsonDocument.Parse(handler.Body!);
        Assert.False(sent.RootElement.TryGetProperty("max_tokens", out _));
        Assert.False(sent.RootElement.TryGetProperty("cache_control", out _));
    }

    [Fact]
    public async Task ARefusedCountFallsBackToTheEstimate()
    {
        var handler = new Handler(HttpStatusCode.BadRequest, """{"type":"error","error":{"type":"invalid_request_error","message":"no"}}""");
        using var client = Client(handler);

        var count = await ((IAsyncTokenCounter)client.CreateCounter(null, new PerMessage()))
            .CountTokensAsync([new ChatMessage(ChatRole.User, "hello")], TestContext.Current.CancellationToken);

        Assert.Equal(1, count);
    }

    // The history of a run that used a server tool (tool search) is counted like any other: a refusal leaves the estimate.
    [Fact]
    public async Task AHistoryWithServerToolBlocks_FallsBackToTheEstimateWhenTheCountIsRefused()
    {
        const string searched =
            """{"id":"msg_1","model":"claude-opus-5-5","stop_reason":"tool_use","content":[{"type":"server_tool_use","id":"srvtoolu_1","name":"tool_search_tool_bm25","input":{"query":"invoices"}},{"type":"tool_search_tool_result","tool_use_id":"srvtoolu_1","content":{"type":"tool_search_tool_search_result","tool_references":[{"type":"tool_reference","tool_name":"lookup"}]}},{"type":"tool_use","id":"toolu_1","name":"lookup","input":{}}]}""";
        using var answering = Client(new Handler(HttpStatusCode.OK, searched));
        List<ChatMessage> messages = [new(ChatRole.User, "question")];
        messages.AddRange((await answering.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken)).Messages);
        messages.Add(new(ChatRole.Tool, [new FunctionResultContent("toolu_1", "done")]));
        var handler = new Handler(HttpStatusCode.BadRequest, """{"type":"error","error":{"type":"invalid_request_error","message":"no"}}""");
        using var client = Client(handler);

        var count = await ((IAsyncTokenCounter)client.CreateCounter(null, new PerMessage()))
            .CountTokensAsync(messages, TestContext.Current.CancellationToken);

        Assert.Equal(messages.Count, count);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public void TheClientOffersItsCounterOnlyWhenAsked()
    {
        using var on = Client(new Handler(HttpStatusCode.OK, "{}"));
        using var off = new AnthropicChatClient(new AnthropicOptions { ApiKey = "key", Model = "claude-test" });

        Assert.NotNull(on.GetService(typeof(ITokenCounterSource)));
        Assert.Null(off.GetService(typeof(ITokenCounterSource)));
    }
}
