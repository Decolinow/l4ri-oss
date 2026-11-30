using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicToolChoiceTests
{
    private const string Ok = """{"id":"m","model":"claude-haiku-5-5","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":1,"output_tokens":1}}""";

    private static AnthropicChatClient Client(string model, Handler handler, AnthropicForcedToolChoicePolicy policy = AnthropicForcedToolChoicePolicy.Fail, ILogger? logger = null)
        => new(new AnthropicOptions { ApiKey = "key", Model = model, ForcedToolChoicePolicy = policy }, new HttpClient(handler), ownsClient: true, catalog: null, logger);

    private static Task<ChatResponse> Ask(AnthropicChatClient client, ChatOptions options)
        => client.GetResponseAsync([new ChatMessage(ChatRole.User, "Hi")], options, TestContext.Current.CancellationToken);

    private static ChatOptions Options(ChatToolMode? mode, bool? parallel = null, string? description = "Gets the time")
        => new() { Tools = [new TestFunction("get_time", description)], ToolMode = mode, AllowMultipleToolCalls = parallel };

    [Theory]
    [InlineData("claude-sonnet-5-5")]
    [InlineData("claude-opus-5-5")]
    [InlineData("claude-fable-5-2")]
    public async Task RequiredToolsAreRejectedLocallyOnModelsThatRefuseThem(string model)
    {
        var handler = new Handler(Ok);
        using var client = Client(model, handler);

        var any = await Assert.ThrowsAsync<LariException>(() => Ask(client, Options(ChatToolMode.RequireAny)));
        var named = await Assert.ThrowsAsync<LariException>(() => Ask(client, Options(ChatToolMode.RequireSpecific("get_time"))));

        Assert.All([any, named], error =>
        {
            Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
            Assert.Equal("forced_tool_choice_unsupported", error.Data["anthropic.error_code"]);
            Assert.Contains(model, error.Message);
        });
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task RequiredToolsAreSentOnModelsThatAcceptThem()
    {
        var any = new Handler(Ok);
        using (var client = Client("claude-haiku-5-5", any))
            await Ask(client, Options(ChatToolMode.RequireAny));
        var named = new Handler(Ok);
        using (var client = Client("claude-haiku-5-5", named))
            await Ask(client, Options(ChatToolMode.RequireSpecific("get_time")));

        using (var body = JsonDocument.Parse(any.Body!))
            Assert.Equal("""{"type":"any"}""", body.RootElement.GetProperty("tool_choice").GetRawText());
        using (var body = JsonDocument.Parse(named.Body!))
            Assert.Equal("""{"type":"tool","name":"get_time"}""", body.RootElement.GetProperty("tool_choice").GetRawText());
    }

    [Fact]
    public async Task AutoPolicyDowngradesToAutoWarnsOncePerModelAndFlagsTheResponse()
    {
        var logger = new ListLogger();
        var handler = new Handler(Ok);
        var model = "claude-sonnet-5-5-" + Guid.NewGuid().ToString("N");
        using var client = Client(model, handler, AnthropicForcedToolChoicePolicy.Auto, logger);

        var first = await Ask(client, Options(ChatToolMode.RequireAny));
        await Ask(client, Options(ChatToolMode.RequireSpecific("get_time")));

        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("""{"type":"auto"}""", body.RootElement.GetProperty("tool_choice").GetRawText());
        Assert.Equal("required->auto", first.AdditionalProperties!["lari.anthropic.tool_choice_downgraded"]);
        Assert.Single(logger.Messages, m => m.Contains("forced tool choice"));
    }

    [Fact]
    public async Task UnknownModelsGetTheForcedValueAsAsked()
    {
        var handler = new Handler(Ok);
        using var client = Client("claude-brand-new", handler);

        await Ask(client, Options(ChatToolMode.RequireAny));

        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("any", body.RootElement.GetProperty("tool_choice").GetProperty("type").GetString());
    }

    [Fact]
    public async Task ToolChoiceVariantsAndModelOverrideShapeTheBody()
    {
        var auto = new Handler(Ok);
        using (var client = Client("claude-haiku-5-5", auto))
            await Ask(client, Options(null));
        var none = new Handler(Ok);
        using (var client = Client("claude-haiku-5-5", none))
            await Ask(client, Options(ChatToolMode.None));
        var overridden = new Handler(Ok);
        using (var client = Client("claude-haiku-5-5", overridden))
        {
            var options = Options(ChatToolMode.Auto);
            options.ModelId = "claude-other";
            await Ask(client, options);
        }

        using (var body = JsonDocument.Parse(auto.Body!))
        {
            Assert.Equal("""{"type":"auto"}""", body.RootElement.GetProperty("tool_choice").GetRawText());
            Assert.Single(body.RootElement.GetProperty("tools").EnumerateArray());
        }
        using (var body = JsonDocument.Parse(none.Body!))
        {
            Assert.False(body.RootElement.TryGetProperty("tools", out _));
            Assert.False(body.RootElement.TryGetProperty("tool_choice", out _));
        }
        using (var body = JsonDocument.Parse(overridden.Body!))
            Assert.Equal("claude-other", body.RootElement.GetProperty("model").GetString());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(null, false)]
    public async Task DisableParallelToolUseFollowsAllowMultipleToolCalls(bool? allow, bool expected)
    {
        var handler = new Handler(Ok);
        using var client = Client("claude-haiku-5-5", handler);

        await Ask(client, Options(ChatToolMode.Auto, allow));

        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal(expected, body.RootElement.GetProperty("tool_choice").TryGetProperty("disable_parallel_tool_use", out var flag) && flag.GetBoolean());
    }

    [Fact]
    public async Task DisableParallelToolUseAlsoAppliesToRequiredModes()
    {
        var handler = new Handler(Ok);
        using var client = Client("claude-haiku-5-5", handler);

        await Ask(client, Options(ChatToolMode.RequireSpecific("get_time"), parallel: false));

        using var body = JsonDocument.Parse(handler.Body!);
        Assert.True(body.RootElement.GetProperty("tool_choice").GetProperty("disable_parallel_tool_use").GetBoolean());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task ToolWithoutADescriptionOmitsTheField(string? description)
    {
        var handler = new Handler(Ok);
        using var client = Client("claude-haiku-5-5", handler);

        await Ask(client, Options(ChatToolMode.Auto, description: description));

        using var body = JsonDocument.Parse(handler.Body!);
        var tool = body.RootElement.GetProperty("tools")[0];
        Assert.False(tool.TryGetProperty("description", out _));
        Assert.Equal("get_time", tool.GetProperty("name").GetString());
    }

    [Fact]
    public async Task ToolFailureWithoutResultTextStillSendsAnErrorMessage()
    {
        var handler = new Handler(Ok);
        using var client = Client("claude-haiku-5-5", handler);
        var longMessage = new string('x', 800);
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "Hi"),
            new(ChatRole.Assistant, [new FunctionCallContent("tool_1", "get_time", new Dictionary<string, object?>())]),
            new(ChatRole.Tool, [new FunctionResultContent("tool_1", null) { Exception = new InvalidOperationException(longMessage) }])
        };

        await client.GetResponseAsync(messages, Options(ChatToolMode.Auto), TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.Body!);
        var result = body.RootElement.GetProperty("messages")[2].GetProperty("content")[0];
        Assert.True(result.GetProperty("is_error").GetBoolean());
        Assert.Equal(500, result.GetProperty("content").GetString()!.Length);
    }

    private sealed class TestFunction(string name, string? description) : AIFunction
    {
        public override string Name => name;
        public override string Description => description ?? string.Empty;
        public override JsonElement JsonSchema { get; } = JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone();
        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) => new((object?)null);
    }

    private sealed class Handler(string content) : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
