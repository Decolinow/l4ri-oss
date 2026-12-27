using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.GoogleGemini.Chat;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.GoogleGemini.Tests;

public sealed class GeminiToolSchemaSanitizationTests
{
    [Fact]
    public async Task BuildTools_SanitizesParametersJsonSchemaForGeminiDialect()
    {
        string? capturedBody = null;
        using var handler = new StubHandler(request =>
        {
            capturedBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"candidates":[{"content":{"role":"model","parts":[{"text":"ok"}]},"finishReason":"STOP"}]}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        using var http = new HttpClient(handler);
        var client = new GeminiChatClient(
            new GeminiOptions { ApiKey = "test-key", ChatModel = "gemini-2.5-flash" },
            http);

        using var schemaDoc = JsonDocument.Parse(
            """{"type":"object","properties":{"title":{"type":"string","minLength":3,"maxLength":100}},"required":["title"]}""");
        var tool = new StaticSchemaTool("save_title", "Saves a title", schemaDoc.RootElement.Clone());

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hello")],
            new ChatOptions { Tools = [tool] },
            TestContext.Current.CancellationToken);

        Assert.NotNull(capturedBody);
        using var body = JsonDocument.Parse(capturedBody);
        var titleProp = body.RootElement
            .GetProperty("tools")[0]
            .GetProperty("functionDeclarations")[0]
            .GetProperty("parametersJsonSchema")
            .GetProperty("properties")
            .GetProperty("title");

        Assert.Equal("string", titleProp.GetProperty("type").GetString());
        Assert.False(titleProp.TryGetProperty("minLength", out _));
        Assert.False(titleProp.TryGetProperty("maxLength", out _));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private sealed class StaticSchemaTool(string name, string description, JsonElement schema) : AIFunction
    {
        public override string Name => name;
        public override string Description => description;
        public override JsonElement JsonSchema => schema;

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
            => ValueTask.FromResult<object?>("ok");
    }
}
