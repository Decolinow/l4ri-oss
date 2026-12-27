using System.Text;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;

namespace LariAgent;

/// <summary>Builds the runtime, the agent and its tools around any chat client.</summary>
public sealed class AgentHost
{
    private const string ClientName = "agent";

    private AgentHost(InMemoryAgentRuntime runtime, AgentDefinition agent)
    {
        Runtime = runtime;
        Agent = agent;
    }

    /// <summary>The agent this host runs.</summary>
    public AgentDefinition Agent { get; }

    /// <summary>The runtime, for evaluations.</summary>
    public InMemoryAgentRuntime Runtime { get; }

    /// <summary>Composes the host.</summary>
    public static async Task<AgentHost> CreateAsync(IChatClient chatClient, string modelId)
    {
        var tools = new InMemoryToolRegistry();
        await tools.RegisterAsync(new CalculatorTools());
        var add = (await tools.ListAsync(ToolQuery.All)).Single(tool => tool.Name == "add");
        var agent = AgentDefinitions.CreateDefault(
            name: "assistant",
            description: "A helpful assistant.",
            systemPrompt: "You are a concise assistant. Use the 'add' tool for every sum.",
            tools: [add],
            chatClientName: ClientName,
            modelId: modelId);
        var clients = new DefaultChatClientProvider();
        clients.RegisterClient(ClientName, chatClient);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            toolRegistry: tools,
            chatClientProvider: clients);
        return new AgentHost(runtime, agent);
    }

    /// <summary>Runs one request and returns the answer and the types of the run events.</summary>
    public async Task<(string Answer, IReadOnlyList<string> Events)> AskAsync(string input, CancellationToken cancellationToken)
    {
        var answer = new StringBuilder();
        var events = new List<string>();
        var request = new AgentRunRequest(Agent.Id, input) { TenantId = "default" };
        await foreach (var evt in Runtime.RunAsync(request, cancellationToken))
        {
            events.Add(evt.Type.ToString());
            if (evt.Type == AgentRunEventType.OutputDeltaProduced)
            {
                answer.Append(evt.Message);
            }
        }

        return (answer.ToString(), events);
    }
}
