using System.ComponentModel;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.Common.Tests;

public sealed class ScriptedChatClientTests
{
    [Fact(Timeout = 120000)]
    public async Task A_full_runtime_run_with_one_tool_call_and_a_final_answer_is_identical_on_two_runs()
    {
        var first = await RunAddAgentAsync(TestContext.Current.CancellationToken);
        var second = await RunAddAgentAsync(TestContext.Current.CancellationToken);

        Assert.Equal(first.Transcript, second.Transcript);
        Assert.Contains("tool-result:", first.Transcript);
        Assert.Contains("answer:The sum is 1110.", first.Transcript);
        Assert.Equal(2, first.Client.Requests.Count);
        Assert.All(first.Client.Requests, request => Assert.True(request.Streaming));
    }

    [Fact(Timeout = 120000)]
    public async Task Requests_are_recorded_and_a_value_that_never_reached_the_model_can_be_asserted()
    {
        var (_, client) = await RunAddAgentAsync(TestContext.Current.CancellationToken);

        Assert.True(client.Requests[0].Contains("258"));
        Assert.True(client.Requests[0].Contains("Use the add tool."), "the system prompt must be visible to Contains");
        Assert.True(client.Requests[1].Contains("1110"), "the tool result must be visible to Contains");
        Assert.True(client.NeverReceived("999-99-9999"));
        Assert.False(client.NeverReceived("258"));
    }

    [Fact(Timeout = 120000)]
    public async Task Usage_is_deterministic_per_call()
    {
        var client = new ScriptedChatClient(charactersPerToken: 4).Then(ScriptStep.Text("12345678"));

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "abcd")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, response.Usage!.InputTokenCount);
        Assert.Equal(2, response.Usage.OutputTokenCount);
        Assert.Equal(3, response.Usage.TotalTokenCount);
    }

    [Fact(Timeout = 120000)]
    public async Task A_rule_answers_before_the_script_and_leaves_it_untouched()
    {
        var client = new ScriptedChatClient()
            .WhenRequest(request => request.LastUserText.Contains("ping") ? ScriptStep.Text("pong") : null)
            .Then(ScriptStep.Text("scripted"));

        var ruled = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "ping")], cancellationToken: TestContext.Current.CancellationToken);
        var scripted = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "other")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("pong", ruled.Text);
        Assert.Equal("scripted", scripted.Text);
        Assert.Equal(0, client.RemainingSteps);
    }

    [Fact(Timeout = 120000)]
    public async Task A_reactive_step_reads_the_last_tool_result()
    {
        var client = new ScriptedChatClient().Then(
            ScriptStep.Reply(request => ScriptStep.Text($"saw:{request.LastToolResultText}")));
        List<ChatMessage> messages =
        [
            new(ChatRole.User, "go"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "add", null)]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "42")])
        ];

        var response = await client.GetResponseAsync(messages, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("saw:42", response.Text);
    }

    [Fact(Timeout = 120000)]
    public async Task An_exhausted_script_fails_loudly()
    {
        var client = new ScriptedChatClient();

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = 120000)]
    public async Task Tool_calls_get_stable_ids_and_arguments()
    {
        var client = new ScriptedChatClient().Then(
            ScriptStep.ToolCall("add", new Dictionary<string, object?> { ["left"] = 1, ["right"] = 2 }));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "x")], cancellationToken: TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        var call = Assert.Single(updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>());
        Assert.Equal("call-1", call.CallId);
        Assert.Equal("add", call.Name);
        Assert.Contains(updates.SelectMany(u => u.Contents), content => content is UsageContent);
    }

    private static async Task<(string Transcript, ScriptedChatClient Client)> RunAddAgentAsync(CancellationToken cancellationToken)
    {
        var client = new ScriptedChatClient()
            .Then(ScriptStep.ToolCall("add", new Dictionary<string, object?> { ["left"] = 258, ["right"] = 852 }))
            .Then(ScriptStep.Reply(request => ScriptStep.Text($"The sum is {request.LastToolResultText}.")));
        var services = new ServiceCollection();
        services.AddLariSampleHost(new SampleOptions { ChatClient = client });
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.EnableSampleModulesAsync();

        var toolRegistry = provider.GetRequiredService<InMemoryToolRegistry>();
        await toolRegistry.RegisterAsync(new MathTools());
        var addTool = (await toolRegistry.ListAsync(ToolQuery.All)).First(tool => tool.Name == "add");
        var agent = AgentDefinitions.CreateDefault(
            name: "calculator",
            description: "Adds numbers.",
            systemPrompt: "Use the add tool.",
            tools: [addTool],
            chatClientName: SampleHostDefaults.ChatClientName,
            modelId: "scripted-model",
            tenantId: SampleHostDefaults.TenantId);
        await provider.GetRequiredService<IMutableAgentRegistry>().RegisterAsync(agent, cancellationToken);

        var lines = new List<string>();
        var deltas = new System.Text.StringBuilder();
        await foreach (var evt in provider.GetRequiredService<IAgentRuntime>().RunAsync(
            new AgentRunRequest(agent.Id, "How much is 258 plus 852?") { TenantId = SampleHostDefaults.TenantId }, cancellationToken))
        {
            switch (evt.Type)
            {
                case AgentRunEventType.OutputDeltaProduced:
                    deltas.Append(evt.Message);
                    break;
                case AgentRunEventType.ToolCallCompleted:
                    lines.Add($"tool-result:{evt.Message}");
                    break;
                case AgentRunEventType.RunFailed:
                    lines.Add($"failed:{evt.Message}");
                    break;
                case AgentRunEventType.RunCompleted:
                    lines.Add("completed");
                    break;
            }
        }

        lines.Add($"answer:{deltas}");
        return (string.Join('\n', lines), client);
    }

    private sealed class MathTools
    {
        [Description("Adds two numbers.")]
        [ToolName("add")]
        public int Add(int left, int right) => left + right;
    }
}
