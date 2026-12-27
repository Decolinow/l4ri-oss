using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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

// Offline: the Messages API is scripted. The first answer starts a container whose code calls list_invoices; the second is
// what the code printed, as the model reports it.
var tools = new InMemoryToolRegistry();
await tools.RegisterAsync(new InvoiceTools());
var listInvoices = (await tools.ListAsync(ToolQuery.All)).Single(tool => tool.Name == "list_invoices");

var agent = AgentDefinitions.CreateDefault(
    "finance", "Adds up invoices.", "You answer questions about invoices.",
    tools: [listInvoices], chatClientName: "anthropic", modelId: "claude-opus-5-5") with
{
    AllowCodeExecution = true
};

using var chat = new AnthropicChatClient(
    new AnthropicOptions { ApiKey = "offline", Model = "claude-opus-5-5", CodeExecution = true, CodeExecutionContainerCostUsd = 0.0042m },
    new HttpClient(new ScriptedMessagesApi(
        """
        {"id":"msg_1","model":"claude-opus-5-5","stop_reason":"tool_use","container":{"id":"container_1"},
         "usage":{"input_tokens":900,"output_tokens":80,"server_tool_use":{"code_execution_requests":1}},
         "content":[{"type":"server_tool_use","id":"srvtoolu_1","name":"code_execution","input":{"code":"rows = list_invoices()"}},
                    {"type":"tool_use","id":"toolu_1","name":"list_invoices","input":{},"caller":{"type":"code_execution_20260120","tool_id":"srvtoolu_1"}}]}
        """,
        """
        {"id":"msg_2","model":"claude-opus-5-5","stop_reason":"end_turn","usage":{"input_tokens":950,"output_tokens":30},
         "content":[{"type":"text","text":"The open invoices add up to 350.00."}]}
        """)));
var clients = new DefaultChatClientProvider();
clients.RegisterClient("anthropic", chat);
var runtime = new InMemoryAgentRuntime(agentRegistry: new InMemoryAgentRegistry([agent]), toolRegistry: tools, chatClientProvider: clients);

await foreach (var runEvent in runtime.RunAsync(new AgentRunRequest(agent.Id, "How much is open?") { TenantId = "default" }))
{
    if (runEvent.Type is AgentRunEventType.ToolCallCompleted or AgentRunEventType.OutputDeltaProduced
        or AgentRunEventType.RunCompleted or AgentRunEventType.RunFailed)
    {
        Console.WriteLine($"{runEvent.Type}: {runEvent.Message}");
    }
}

internal sealed class InvoiceTools
{
    [Description("Lists the open invoices with their amounts.")]
    [LariTool("list_invoices", Risk = ToolRisk.ReadOnly, AllowCodeCalls = true)]
    public string ListInvoices() => "[{\"number\":\"A-1\",\"amount\":100.00},{\"number\":\"A-2\",\"amount\":250.00}]";
}

/// <summary>Answers each request with the next scripted message, as a stream when the request asks for one.</summary>
internal sealed class ScriptedMessagesApi(params string[] answers) : HttpMessageHandler
{
    private int _next;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = await request.Content!.ReadAsStringAsync(cancellationToken);
        var answer = answers[Math.Min(_next++, answers.Length - 1)];
        var streamed = body.Contains("\"stream\":true", StringComparison.Ordinal);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                streamed ? Stream(answer) : answer, Encoding.UTF8, streamed ? "text/event-stream" : "application/json")
        };
    }

    // The runtime streams, so the message is replayed as server-sent events.
    private static string Stream(string answer)
    {
        var message = JsonNode.Parse(answer)!.AsObject();
        var events = new StringBuilder();
        void Send(object data) => events.Append("data: ").Append(JsonSerializer.Serialize(data)).Append("\n\n");

        Send(new { type = "message_start", message = new { id = message["id"], model = message["model"], usage = message["usage"], container = message["container"] } });
        var index = 0;
        foreach (var block in message["content"]!.AsArray())
        {
            if (block!["type"]!.GetValue<string>() == "text")
            {
                Send(new { type = "content_block_start", index, content_block = new { type = "text", text = "" } });
                Send(new { type = "content_block_delta", index, delta = new { type = "text_delta", text = block["text"] } });
            }
            else
            {
                var start = block.DeepClone().AsObject();
                start["input"] = new JsonObject();
                Send(new { type = "content_block_start", index, content_block = start });
                Send(new { type = "content_block_delta", index, delta = new { type = "input_json_delta", partial_json = block["input"]!.ToJsonString() } });
            }

            Send(new { type = "content_block_stop", index });
            index++;
        }

        Send(new { type = "message_delta", delta = new { stop_reason = message["stop_reason"] }, usage = message["usage"] });
        Send(new { type = "message_stop" });
        return events.ToString();
    }
}
