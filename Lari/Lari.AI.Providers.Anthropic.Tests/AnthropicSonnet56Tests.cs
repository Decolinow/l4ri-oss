using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Providers.Anthropic.Models;
using Lari.AI.Providers.Anthropic.Pricing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicSonnet56Tests
{
    [Fact]
    public void Opus56TakesAdaptiveThinkingOnly()
    {
        var caps = Lari.AI.Providers.Anthropic.Models.AnthropicModelRules.For("claude-opus-5-6");

        Assert.False(caps.ForcedToolChoice);
        Assert.False(caps.ThinkingEnabled);
        Assert.False(caps.ThinkingDisabled);
        Assert.False(caps.ThinkingBetweenTools);
        Assert.Equal(5, caps.EffortLevels.Count);
    }

    private const string Model = "claude-sonnet-5-6";

    [Fact]
    public void TheRuleTableKnowsWhatTheModelAccepts()
    {
        var caps = AnthropicModelRules.For(Model);

        Assert.False(caps.ForcedToolChoice);
        Assert.False(caps.ThinkingEnabled);
        Assert.False(caps.ThinkingDisabled);
        Assert.False(caps.ThinkingBetweenTools);
        Assert.Equal(["high", "low", "max", "medium", "xhigh"], caps.EffortLevels.Order(StringComparer.Ordinal));
        Assert.Empty(AnthropicModelRules.For("claude-sonnet-5-5").EffortLevels);
        Assert.NotNull(AnthropicModelRules.SamplingRefusal(Model, AnthropicOptions.LegacySamplingApiVersion));
        Assert.Equal(512, AnthropicCacheRules.MinimumCacheableTokens(Model));
    }

    [Fact]
    public async Task ThePriceIsSeeded()
    {
        var price = (await new AnthropicPricingProvider(new ConfigurationBuilder().Build())
            .GetPricingAsync(Model, TestContext.Current.CancellationToken))!;

        Assert.Equal((2m, 10m, 0.10m, 2.50m, 4m), (price.PricePer1MInput, price.PricePer1MOutput,
            price.PricePer1MCacheRead!.Value, price.PricePer1MCacheWrite!.Value, price.PricePer1MCacheWrite1h!.Value));
    }

    [Fact]
    public async Task NoReasoningBecomesLowEffortWithoutAThinkingField()
    {
        var handler = new Handler(Answer("end_turn", """{"type":"text","text":"ok"}"""));
        using var client = Client(handler);

        await Ask(client, new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None }, Temperature = 0.2f });

        using var body = JsonDocument.Parse(handler.Bodies[0]);
        Assert.False(body.RootElement.TryGetProperty("thinking", out _));
        Assert.False(body.RootElement.TryGetProperty("temperature", out _));
        Assert.Equal("low", body.RootElement.GetProperty("output_config").GetProperty("effort").GetString());
    }

    [Fact]
    public async Task ASchemaEnforcementFailureNeverReturnsAToolCall()
    {
        var handler = new Handler(Answer("schema_enforcement_failed",
            """{"type":"tool_use","id":"t1","name":"f","input":{}}"""));
        using var client = Client(handler);

        var response = await Ask(client);

        Assert.DoesNotContain(response.Messages[0].Contents, content => content is FunctionCallContent);
        Assert.Equal("schema_enforcement_failed", response.FinishReason!.Value.Value);
        Assert.Equal(true, response.AdditionalProperties!["lari.anthropic.schema_enforcement_failed"]);
    }

    [Fact]
    public async Task AStreamedSchemaEnforcementFailureDropsTheUnfinishedCall()
    {
        var handler = new Handler("""
            data: {"type":"message_start","message":{"id":"m","model":"claude-sonnet-5-6","usage":{"input_tokens":1,"output_tokens":1}}}

            data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"t1","name":"f","input":{}}}

            data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"a\":"}}

            data: {"type":"message_delta","delta":{"stop_reason":"schema_enforcement_failed"},"usage":{"output_tokens":5}}

            data: {"type":"message_stop"}


            """);
        using var client = Client(handler);

        var response = await client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], null, TestContext.Current.CancellationToken)
            .ToChatResponseAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain(response.Messages.SelectMany(message => message.Contents), content => content is FunctionCallContent);
        Assert.Equal("schema_enforcement_failed", response.FinishReason!.Value.Value);
    }

    [Fact]
    public async Task StructuredOutputIsReadFromTheLastTextBlock()
    {
        var handler = new Handler(Answer("end_turn",
            """{"type":"text","text":"{\"a\":"},{"type":"text","text":"{\"a\":1}"}"""));
        using var client = Client(handler);
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{"a":{"type":"integer","nullable":true}}}""");

        var response = await Ask(client, new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(schema.RootElement) });

        Assert.Equal("{\"a\":1}", response.Text);
        Assert.DoesNotContain("nullable", handler.Bodies[0], StringComparison.Ordinal);
        Assert.Contains("""{"type":"null"}""", handler.Bodies[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARepeatAfterABindingMismatchNeverTurnsThinkingOff()
    {
        var handler = new Handler(
            """{"type":"error","error":{"type":"invalid_request_error","message":"messages.1: thinking block is bound to a different conversation"}}""",
            Answer("end_turn", """{"type":"text","text":"ok"}"""));
        using var client = Client(handler);
        var signed = "anthropic-thinking:v1:" + Convert.ToBase64String(Encoding.UTF8.GetBytes("""[{"type":"thinking","thinking":"","signature":"s"}]"""));

        await client.GetResponseAsync(
            [
                new ChatMessage(ChatRole.User, "Hi"),
                new ChatMessage(ChatRole.Assistant, [new TextReasoningContent(string.Empty) { ProtectedData = signed }, new FunctionCallContent("t1", "f")]),
                new ChatMessage(ChatRole.Tool, [new FunctionResultContent("t1", "r")])
            ],
            new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low } },
            TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.Bodies.Count);
        using var repeated = JsonDocument.Parse(handler.Bodies[1]);
        Assert.Equal("adaptive", repeated.RootElement.GetProperty("thinking").GetProperty("type").GetString());
        Assert.DoesNotContain("signature", handler.Bodies[1], StringComparison.Ordinal);
    }

    private static string Answer(string stopReason, string content)
        => $$$"""{"id":"m","model":"claude-sonnet-5-6","stop_reason":"{{{stopReason}}}","content":[{{{content}}}],"usage":{"input_tokens":1,"output_tokens":1}}""";

    private static AnthropicChatClient Client(Handler handler)
        => new(new AnthropicOptions { ApiKey = "key", Model = Model, MaxRetries = 0 }, new HttpClient(handler));

    private static Task<ChatResponse> Ask(AnthropicChatClient client, ChatOptions? options = null)
        => client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], options, TestContext.Current.CancellationToken);

    // Answers in order; an error body is served as HTTP 400.
    private sealed class Handler(params string[] answers) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var answer = answers[Math.Min(Bodies.Count, answers.Length - 1)];
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            var status = answer.StartsWith("{\"type\":\"error\"", StringComparison.Ordinal) ? HttpStatusCode.BadRequest : HttpStatusCode.OK;
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(answer, Encoding.UTF8, answer.StartsWith("data:", StringComparison.Ordinal) ? "text/event-stream" : "application/json")
            };
        }
    }
}
