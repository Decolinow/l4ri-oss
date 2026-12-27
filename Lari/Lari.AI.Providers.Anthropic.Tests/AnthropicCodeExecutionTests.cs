using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>Code execution on the provider's servers and programmatic tool calls.</summary>
public sealed class AnthropicCodeExecutionTests
{
    private const string Paused = """
        {"id":"msg_1","model":"claude-opus-5-5","stop_reason":"tool_use","container":{"id":"container_1"},"usage":{"input_tokens":10,"output_tokens":5},
         "content":[{"type":"server_tool_use","id":"srvtoolu_1","name":"code_execution","input":{"code":"x"}},
                    {"type":"tool_use","id":"toolu_1","name":"list_invoices","input":{},"caller":{"type":"code_execution_20260120","tool_id":"srvtoolu_1"}}]}
        """;

    private const string Done = """
        {"id":"msg_2","model":"claude-opus-5-5","stop_reason":"end_turn","usage":{"input_tokens":20,"output_tokens":7},"content":[{"type":"text","text":"done"}]}
        """;

    private static ChatOptions Options(bool enabled) => new()
    {
        Tools =
        [
            AIFunctionFactory.Create(() => "r", new AIFunctionFactoryOptions
            {
                Name = "list_invoices",
                AdditionalProperties = new Dictionary<string, object?> { ["lari.tool.allow_code"] = true }
            }),
            AIFunctionFactory.Create(() => "r", new AIFunctionFactoryOptions { Name = "pay_invoice" })
        ],
        AdditionalProperties = enabled ? new() { ["lari.tools.code_execution"] = true } : null
    };

    private static AnthropicChatClient Client(ScriptedHandler handler)
        => new(new AnthropicOptions { ApiKey = "key", Model = "claude-opus-5-5", MaxOutputTokens = 1024, CodeExecution = true, ServerSideFallback = true }, new HttpClient(handler));

    [Fact]
    public async Task NotAskedFor_SendsNoCodeExecution()
    {
        var handler = new ScriptedHandler(Done);
        using var client = Client(handler);

        await client.GetResponseAsync([new(ChatRole.User, "q")], Options(enabled: false), TestContext.Current.CancellationToken);

        var tools = handler.Bodies[0].GetProperty("tools");
        Assert.Equal(2, tools.GetArrayLength());
        Assert.False(tools[0].TryGetProperty("allowed_callers", out _));
    }

    [Fact]
    public async Task ProgrammaticCall_IsAnsweredInTheSameContainerWithTheServerBlocksRepeated()
    {
        var handler = new ScriptedHandler(Paused, Done);
        using var client = Client(handler);
        var messages = new List<ChatMessage> { new(ChatRole.User, "q") };

        var first = await client.GetResponseAsync(messages, Options(enabled: true), TestContext.Current.CancellationToken);
        messages.AddRange(first.Messages);
        messages.Add(new(ChatRole.Tool, [new FunctionResultContent("toolu_1", "[]")]));
        await client.GetResponseAsync(messages, Options(enabled: true), TestContext.Current.CancellationToken);

        var tools = handler.Bodies[0].GetProperty("tools");
        Assert.Equal("code_execution_20260521", tools[0].GetProperty("type").GetString());
        Assert.Equal(2, tools[1].GetProperty("allowed_callers").GetArrayLength());
        Assert.False(tools[2].TryGetProperty("allowed_callers", out _));

        var body = handler.Bodies[1];
        Assert.Equal("container_1", body.GetProperty("container").GetString());
        var assistant = body.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal("server_tool_use", assistant[0].GetProperty("type").GetString());
        Assert.Equal("srvtoolu_1", assistant[1].GetProperty("caller").GetProperty("tool_id").GetString());
        var results = body.GetProperty("messages")[2].GetProperty("content");
        Assert.Equal(1, results.GetArrayLength());
        Assert.Equal("tool_result", results[0].GetProperty("type").GetString());
    }

    [Fact]
    public async Task AbandonedCodeRun_IsSentAsPlainToolCalls()
    {
        var handler = new ScriptedHandler(Paused, Done);
        using var client = Client(handler);
        var messages = new List<ChatMessage> { new(ChatRole.User, "q") };

        var first = await client.GetResponseAsync(messages, Options(enabled: true), TestContext.Current.CancellationToken);
        messages.AddRange(first.Messages);
        messages.Add(new(ChatRole.Tool, [new FunctionResultContent("toolu_1", "[]")]));
        messages.Add(new(ChatRole.User, "something else"));
        await client.GetResponseAsync(messages, Options(enabled: true), TestContext.Current.CancellationToken);

        var body = handler.Bodies[1];
        Assert.False(body.TryGetProperty("container", out _));
        var assistant = body.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal(1, assistant.GetArrayLength());
        Assert.False(assistant[0].TryGetProperty("caller", out _));
    }

    [Fact]
    public async Task PauseTurn_IsContinuedAndTheUsageAdded()
    {
        var handler = new ScriptedHandler(
            """
            {"id":"msg_1","model":"claude-opus-5-5","stop_reason":"pause_turn","container":{"id":"container_1"},"usage":{"input_tokens":10,"output_tokens":5},
             "content":[{"type":"server_tool_use","id":"srvtoolu_1","name":"code_execution","input":{"code":"x"}}]}
            """,
            Done);
        using var client = Client(handler);

        var response = await client.GetResponseAsync([new(ChatRole.User, "q")], Options(enabled: true), TestContext.Current.CancellationToken);

        Assert.Equal("done", response.Text);
        Assert.Equal(30, response.Usage!.InputTokenCount);
        Assert.Equal("assistant", handler.Bodies[1].GetProperty("messages")[1].GetProperty("role").GetString());
        Assert.Equal("container_1", handler.Bodies[1].GetProperty("container").GetString());
    }

    private sealed class ScriptedHandler(params string[] answers) : HttpMessageHandler
    {
        public List<JsonElement> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Bodies.Add(body.RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(answers[Bodies.Count - 1], Encoding.UTF8, "application/json")
            };
        }
    }
}
