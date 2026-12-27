using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>Code execution from the runtime to the wire and back, and the cost of the container.</summary>
public sealed class AnthropicCodeExecutionRunTests
{
    private const string Calls = """
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_1","model":"claude-opus-5-5","container":{"id":"container_1"},"usage":{"input_tokens":10,"output_tokens":1}}}

        data: {"type":"content_block_start","index":0,"content_block":{"type":"server_tool_use","id":"srvtoolu_1","name":"code_execution","input":{}}}

        data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"code\":\"x\"}"}}

        data: {"type":"content_block_stop","index":0}

        data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_1","name":"list_invoices","input":{},"caller":{"type":"code_execution_20260120","tool_id":"srvtoolu_1"}}}

        data: {"type":"content_block_stop","index":1}

        data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":5,"server_tool_use":{"code_execution_requests":1}}}

        data: {"type":"message_stop"}


        """;

    private const string Answers = """
        data: {"type":"message_start","message":{"id":"msg_2","model":"claude-opus-5-5","usage":{"input_tokens":20,"output_tokens":1}}}

        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"done"}}

        data: {"type":"content_block_stop","index":0}

        data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":7}}

        data: {"type":"message_stop"}


        """;

    [Fact]
    public async Task ARunWhoseCodeCallsATool_AnswersInTheSameContainer()
    {
        var tools = new InMemoryToolRegistry();
        await tools.RegisterAsync(new InvoiceTools(), cancellationToken: TestContext.Current.CancellationToken);
        var listInvoices = (await tools.ListAsync(ToolQuery.All, TestContext.Current.CancellationToken)).Single(tool => tool.Name == "list_invoices");
        var agent = AgentDefinitions.CreateDefault(
            "finance", "Adds up invoices.", "You answer about invoices.",
            tools: [listInvoices], chatClientName: "anthropic", modelId: "claude-opus-5-5") with { AllowCodeExecution = true };
        var handler = new Handler(Calls, Answers);
        using var chat = Client(handler);
        var clients = new DefaultChatClientProvider();
        clients.RegisterClient("anthropic", chat);
        var runtime = new InMemoryAgentRuntime(agentRegistry: new InMemoryAgentRegistry([agent]), toolRegistry: tools, chatClientProvider: clients);

        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "How much is open?") { TenantId = "default" }, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Contains(events, runEvent => runEvent.Type == AgentRunEventType.ToolCallCompleted);
        Assert.Equal(AgentRunEventType.RunCompleted, events[^1].Type);
        Assert.Equal(2, handler.Bodies.Count);
        Assert.Equal("container_1", handler.Bodies[1].GetProperty("container").GetString());
    }

    [Fact]
    public async Task ACallFromCodeToAToolNotReleasedForIt_IsRefused()
    {
        var tools = new InMemoryToolRegistry();
        await tools.RegisterAsync(new UnreleasedTools(), cancellationToken: TestContext.Current.CancellationToken);
        var listInvoices = (await tools.ListAsync(ToolQuery.All, TestContext.Current.CancellationToken)).Single(tool => tool.Name == "list_invoices");
        var agent = AgentDefinitions.CreateDefault(
            "finance", "Adds up invoices.", "You answer about invoices.",
            tools: [listInvoices], chatClientName: "anthropic", modelId: "claude-opus-5-5") with { AllowCodeExecution = true };
        using var chat = Client(new Handler(Calls, Answers));
        var clients = new DefaultChatClientProvider();
        clients.RegisterClient("anthropic", chat);
        var runtime = new InMemoryAgentRuntime(agentRegistry: new InMemoryAgentRegistry([agent]), toolRegistry: tools, chatClientProvider: clients);

        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "How much is open?") { TenantId = "default" }, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        // The call is answered with a refusal, and the tool never runs.
        Assert.Contains("is not released to calls from code", Assert.Single(events, runEvent => runEvent.Type == AgentRunEventType.ToolCallCompleted).Message, StringComparison.Ordinal);
    }

    // The installation and the agent switch turn code execution off; the tool switch only keeps that tool out of the code.
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task EachSwitchOff_LeavesTheToolOutOfCode(bool installation, bool agentAllows, bool toolAllows)
    {
        var tools = new InMemoryToolRegistry();
        object instance = toolAllows ? new InvoiceTools() : new UnreleasedTools();
        await tools.RegisterAsync(instance.GetType(), instance, cancellationToken: TestContext.Current.CancellationToken);
        var listInvoices = (await tools.ListAsync(ToolQuery.All, TestContext.Current.CancellationToken)).Single(tool => tool.Name == "list_invoices");
        var agent = AgentDefinitions.CreateDefault(
            "finance", "Adds up invoices.", "You answer about invoices.",
            tools: [listInvoices], chatClientName: "anthropic", modelId: "claude-opus-5-5") with { AllowCodeExecution = agentAllows };
        var handler = new Handler(Answers);
        using var chat = new AnthropicChatClient(
            new AnthropicOptions { ApiKey = "key", Model = "claude-opus-5-5", CodeExecution = installation }, new HttpClient(handler));
        var clients = new DefaultChatClientProvider();
        clients.RegisterClient("anthropic", chat);
        var runtime = new InMemoryAgentRuntime(agentRegistry: new InMemoryAgentRegistry([agent]), toolRegistry: tools, chatClientProvider: clients);

        await runtime.RunAsync(new AgentRunRequest(agent.Id, "How much is open?") { TenantId = "default" }, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        var sent = Assert.Single(handler.Bodies).GetProperty("tools");
        Assert.DoesNotContain(sent.EnumerateArray(), tool => tool.TryGetProperty("allowed_callers", out _));
        Assert.Equal(
            installation && agentAllows,
            sent.EnumerateArray().Any(tool => tool.TryGetProperty("type", out var type) && type.GetString()!.StartsWith("code_execution", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TheCallThatStartsAContainer_CarriesItsConfiguredCost()
    {
        using var chat = Client(new Handler(Calls));

        var response = await chat.GetStreamingResponseAsync(
                [new(ChatRole.User, "q")],
                new ChatOptions { AdditionalProperties = new() { ["lari.tools.code_execution"] = true } },
                TestContext.Current.CancellationToken)
            .ToChatResponseAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, response.Usage!.AdditionalCounts!["code_execution_requests"]);
        Assert.Equal(4_200_000, response.Usage.AdditionalCounts["server_tool_cost_usd_nanos"]);
    }

    private static AnthropicChatClient Client(Handler handler)
        => new(new AnthropicOptions { ApiKey = "key", Model = "claude-opus-5-5", CodeExecution = true, CodeExecutionContainerCostUsd = 0.0042m }, new HttpClient(handler));

    private sealed class InvoiceTools
    {
        [Description("Lists the open invoices.")]
        [LariTool("list_invoices", AllowCodeCalls = true)]
        public string ListInvoices() => "[100, 250]";
    }

    private sealed class UnreleasedTools
    {
        [Description("Lists the open invoices.")]
        [LariTool("list_invoices")]
        public string ListInvoices() => "[100, 250]";
    }

    private sealed class Handler(params string[] answers) : HttpMessageHandler
    {
        public List<JsonElement> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Bodies.Add(body.RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(answers[Bodies.Count - 1], Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
