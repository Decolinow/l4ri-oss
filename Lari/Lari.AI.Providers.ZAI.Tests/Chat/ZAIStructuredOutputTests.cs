using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.ZAI.Chat;
using Lari.AI.Providers.ZAI.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.ZAI.Tests.Chat;

/// <summary>
/// Z.ai has JSON mode but no schema parameter, so a schema is served by JSON mode plus an instruction.
/// </summary>
public sealed class ZAIStructuredOutputTests
{
    private const string Schema = """{"type":"object","properties":{"label":{"type":"string"}},"required":["label"]}""";

    private const string Reply = """{"id":"r","model":"glm-4.6","choices":[{"index":0,"message":{"role":"assistant","content":"{}"},"finish_reason":"stop"}]}""";

    [Fact]
    public async Task ASchemaUsesJsonModeAndAnInstructionThatCarriesTheSchema()
    {
        var body = await SendAsync(
            [new ChatMessage(ChatRole.System, "Be brief."), new ChatMessage(ChatRole.User, "Hi")],
            new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(JsonDocument.Parse(Schema).RootElement.Clone(), "classification") });

        Assert.Equal("""{"type":"json_object"}""", body.RootElement.GetProperty("response_format").GetRawText());
        var messages = body.RootElement.GetProperty("messages");
        Assert.Equal(3, messages.GetArrayLength());
        Assert.Equal("Be brief.", messages[0].GetProperty("content").GetString());
        Assert.Equal("system", messages[1].GetProperty("role").GetString());
        var instruction = messages[1].GetProperty("content").GetString()!;
        Assert.Contains("classification", instruction);
        Assert.Contains(JsonDocument.Parse(Schema).RootElement.GetRawText(), instruction);
        Assert.Equal("user", messages[2].GetProperty("role").GetString());
    }

    [Fact]
    public async Task PlainJsonUsesJsonModeWithoutAnInstruction()
    {
        var body = await SendAsync([new ChatMessage(ChatRole.User, "Hi")], new ChatOptions { ResponseFormat = ChatResponseFormat.Json });

        Assert.Equal("""{"type":"json_object"}""", body.RootElement.GetProperty("response_format").GetRawText());
        Assert.Equal(1, body.RootElement.GetProperty("messages").GetArrayLength());
    }

    [Fact]
    public async Task WithoutAResponseFormatTheRequestIsUnchanged()
    {
        var body = await SendAsync([new ChatMessage(ChatRole.User, "Hi")], new ChatOptions());
        var text = await SendAsync([new ChatMessage(ChatRole.User, "Hi")], new ChatOptions { ResponseFormat = ChatResponseFormat.Text });

        Assert.False(body.RootElement.TryGetProperty("response_format", out _));
        Assert.False(text.RootElement.TryGetProperty("response_format", out _));
        Assert.Equal(1, body.RootElement.GetProperty("messages").GetArrayLength());
    }

    private static async Task<JsonDocument> SendAsync(IEnumerable<ChatMessage> messages, ChatOptions options)
    {
        string? body = null;
        var handler = new Handler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync(TestContext.Current.CancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Reply, Encoding.UTF8, "application/json") };
        });
        using var client = new ZAIChatClient(new ZAIOptions { ApiKey = "test-key", Model = "glm-4.6" }, new HttpClient(handler));

        await client.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);
        return JsonDocument.Parse(body!);
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request);
    }
}
