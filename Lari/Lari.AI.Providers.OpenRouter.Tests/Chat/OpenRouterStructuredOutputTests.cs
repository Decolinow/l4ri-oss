using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.OpenRouter.Tests.Chat;

/// <summary>A JSON Schema response format is sent as the OpenAI-shaped <c>response_format</c>.</summary>
public sealed class OpenRouterStructuredOutputTests
{
    private const string Schema = """{"type":"object","properties":{"label":{"type":"string"}},"required":["label"],"additionalProperties":false}""";

    private const string Reply = """{"id":"r","model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"{}"},"finish_reason":"stop"}]}""";

    [Fact]
    public async Task ASchemaIsSentAsJsonSchemaWithNameStrictAndDocument()
    {
        var body = await SendAsync(new ChatOptions
        {
            ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonDocument.Parse(Schema).RootElement.Clone(), "classification", "Spam or not"),
            AdditionalProperties = new AdditionalPropertiesDictionary { ["lari.structured_output.strict"] = false }
        });

        var format = body.RootElement.GetProperty("response_format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        var jsonSchema = format.GetProperty("json_schema");
        Assert.Equal("classification", jsonSchema.GetProperty("name").GetString());
        Assert.False(jsonSchema.GetProperty("strict").GetBoolean());
        Assert.Equal("Spam or not", jsonSchema.GetProperty("description").GetString());
        Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(Schema).RootElement, jsonSchema.GetProperty("schema")));
    }

    [Fact]
    public async Task StrictDefaultsToTrue()
    {
        var body = await SendAsync(new ChatOptions
        {
            ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonDocument.Parse(Schema).RootElement.Clone(), "classification")
        });

        Assert.True(body.RootElement.GetProperty("response_format").GetProperty("json_schema").GetProperty("strict").GetBoolean());
    }

    [Fact]
    public async Task PlainJsonIsSentAsJsonObject()
    {
        var body = await SendAsync(new ChatOptions { ResponseFormat = ChatResponseFormat.Json });

        Assert.Equal("""{"type":"json_object"}""", body.RootElement.GetProperty("response_format").GetRawText());
    }

    [Fact]
    public async Task WithoutAResponseFormatTheBodyHasNoResponseFormat()
    {
        var plain = await SendAsync(new ChatOptions { Temperature = 0.2f });
        var text = await SendAsync(new ChatOptions { ResponseFormat = ChatResponseFormat.Text });

        Assert.False(plain.RootElement.TryGetProperty("response_format", out _));
        Assert.False(text.RootElement.TryGetProperty("response_format", out _));
    }

    private static async Task<JsonDocument> SendAsync(ChatOptions options)
    {
        string? body = null;
        var handler = new Handler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync(TestContext.Current.CancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply, Encoding.UTF8, "application/json") };
        });
        using var client = new OpenRouterChatClient(
            new OpenRouterOptions { ApiKey = "test-key", Model = "openrouter/free" },
            new HttpClient(handler));

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], options, TestContext.Current.CancellationToken);
        return JsonDocument.Parse(body!);
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request);
    }
}
