using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Providers.Anthropic.Models;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>A JSON Schema response format is sent as <c>output_config.format</c>.</summary>
public sealed class AnthropicStructuredOutputTests
{
    private const string Ok = """{"id":"m","model":"claude-haiku-5-5","stop_reason":"end_turn","content":[{"type":"text","text":"{}"}],"usage":{"input_tokens":1,"output_tokens":1}}""";

    private const string Schema = """{"type":"object","properties":{"label":{"type":"string"}},"required":["label"],"additionalProperties":false}""";

    private static ChatOptions Options(ChatResponseFormat? format, ReasoningEffort? effort = null)
        => new() { ResponseFormat = format, Reasoning = effort is null ? null : new ReasoningOptions { Effort = effort } };

    private static ChatResponseFormat SchemaFormat()
        => ChatResponseFormat.ForJsonSchema(JsonDocument.Parse(Schema).RootElement.Clone(), "classification");

    private static AnthropicChatClient Client(Handler handler, AnthropicModelCatalogCache? cache = null)
        => new(new AnthropicOptions { ApiKey = "key", Model = "claude-haiku-5-5" }, new HttpClient(handler), ownsClient: true, cache);

    [Fact]
    public async Task ASchemaIsSentAsTheOutputConfigFormat()
    {
        var handler = new Handler(Ok);
        using var client = Client(handler);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], Options(SchemaFormat()), TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.MessageBody!);
        var format = body.RootElement.GetProperty("output_config").GetProperty("format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(Schema).RootElement, format.GetProperty("schema")));
    }

    [Fact]
    public async Task KeywordsTheApiRejectsAreNotSentAndTheCallerSchemaIsUntouched()
    {
        const string full = """{"type":"object","properties":{"n":{"type":"integer","minimum":1,"maximum":5},"s":{"type":"string","maxLength":4},"l":{"type":"array","items":{"type":"string"},"minItems":3,"maxItems":9},"x":{"oneOf":[{"type":"string"},{"type":"null"}]}},"additionalProperties":{"type":"string"}}""";
        var handler = new Handler(Ok);
        using var client = Client(handler);
        var element = JsonDocument.Parse(full).RootElement.Clone();

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], Options(ChatResponseFormat.ForJsonSchema(element, "x")), TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.MessageBody!);
        var sent = body.RootElement.GetProperty("output_config").GetProperty("format").GetProperty("schema");
        var props = sent.GetProperty("properties");
        Assert.False(props.GetProperty("n").TryGetProperty("minimum", out _));
        Assert.False(props.GetProperty("n").TryGetProperty("maximum", out _));
        Assert.False(props.GetProperty("s").TryGetProperty("maxLength", out _));
        Assert.False(props.GetProperty("l").TryGetProperty("minItems", out _));
        Assert.False(props.GetProperty("l").TryGetProperty("maxItems", out _));
        Assert.False(props.GetProperty("x").TryGetProperty("oneOf", out _));
        Assert.Equal(2, props.GetProperty("x").GetProperty("anyOf").GetArrayLength());
        Assert.False(sent.TryGetProperty("additionalProperties", out _));
        Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(full).RootElement, element));
    }

    [Fact]
    public async Task TheFormatIsMergedWithAnEffortInTheSameOutputConfig()
    {
        var handler = new Handler(Ok);
        using var client = Client(handler);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], Options(SchemaFormat(), ReasoningEffort.Low), TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.MessageBody!);
        var config = body.RootElement.GetProperty("output_config");
        Assert.Equal("low", config.GetProperty("effort").GetString());
        Assert.Equal("json_schema", config.GetProperty("format").GetProperty("type").GetString());
    }

    [Fact]
    public async Task WithoutAResponseFormatNothingIsAdded()
    {
        var handler = new Handler(Ok);
        using var client = Client(handler);

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], Options(null), TestContext.Current.CancellationToken);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], Options(ChatResponseFormat.Text), TestContext.Current.CancellationToken);

        Assert.DoesNotContain("output_config", handler.MessageBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlainJsonIsRefusedBeforeSending_NamingTheProvider()
    {
        var handler = new Handler(Ok);
        using var client = Client(handler);

        var error = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Hi")], Options(ChatResponseFormat.Json), TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
        Assert.False(error.IsRetryable);
        Assert.Equal(StructuredOutputErrors.UnsupportedCode, error.Data[StructuredOutputErrors.DataKey]);
        Assert.Contains("anthropic", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task AModelThatReportsNoStructuredOutputSupportIsRefusedBeforeSending()
    {
        const string page = """
            {"data":[{"type":"model","id":"claude-haiku-5-5","display_name":"Haiku",
              "capabilities":{"structured_outputs":{"supported":false}}}],"has_more":false}
            """;
        var handler = new Handler(Ok) { ModelsPage = page };
        using var client = Client(handler, new AnthropicModelCatalogCache(TimeProvider.System));
        await client.ListModelsAsync(TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Hi")], Options(SchemaFormat()), TestContext.Current.CancellationToken));

        Assert.Equal(StructuredOutputErrors.UnsupportedCode, error.Data[StructuredOutputErrors.DataKey]);
        Assert.Contains("claude-haiku-5-5", error.Message);
        Assert.Null(handler.MessageBody);
    }

    [Fact]
    public async Task TheStreamingPathRefusesThesameWayBeforeSending()
    {
        var handler = new Handler(Ok);
        using var client = Client(handler);

        var error = await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                [new ChatMessage(ChatRole.User, "Hi")], Options(ChatResponseFormat.Json), TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal(StructuredOutputErrors.UnsupportedCode, error.Data[StructuredOutputErrors.DataKey]);
        Assert.Equal(0, handler.Calls);
    }

    private sealed class Handler(string messageResponse) : HttpMessageHandler
    {
        public string? ModelsPage { get; init; }
        public string? MessageBody { get; private set; }
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ModelsPage ?? """{"data":[],"has_more":false}""", Encoding.UTF8, "application/json")
                };
            }

            Calls++;
            MessageBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(messageResponse, Encoding.UTF8, "application/json") };
        }
    }
}
