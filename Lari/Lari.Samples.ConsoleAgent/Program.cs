using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;


Console.WriteLine("LARI — OpenRouter Console Agent");
Console.WriteLine("================================");

// --- Validate configuration ---
var apiKey = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY");
if (string.IsNullOrWhiteSpace(apiKey))
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.Error.WriteLine("Error: OPENROUTER_API_KEY environment variable is not set.");
    Console.Error.WriteLine("       Set it to your OpenRouter API key from https://openrouter.ai/keys");
    Console.ResetColor();
    return 1;
}

var model = Environment.GetEnvironmentVariable("OPENROUTER_MODEL") ?? "openai/gpt-4o";

Console.WriteLine($"Model  : {model}");
Console.WriteLine();

// --- Wire up Tools ---
var toolRegistry = new InMemoryToolRegistry();
await toolRegistry.RegisterAsync(new MathTools());
var tools = await toolRegistry.ListAsync(ToolQuery.All);
var addTool = tools.First(t => t.Name == "add");

// --- Wire up the runtime ---
var chatClient = new OpenRouterChatClient(new OpenRouterOptions
{
    ApiKey = apiKey,
    Model = model,
    SiteName = "LARI Console Agent",
    SiteUrl = "https://github.com/Decolinow/l4ri-oss"
});

var agent = AgentDefinitions.CreateDefault(
    name: "assistant",
    description: "A helpful assistant powered by OpenRouter.",
    systemPrompt: "You are a helpful and concise assistant. Use the 'add' tool for ANY math calculation.",
    tools: [addTool],
    chatClientName: "openrouter",
    modelId: model);

var agentRegistry = new InMemoryAgentRegistry([agent]);
var chatClientProvider = new DefaultChatClientProvider();
chatClientProvider.RegisterClient("openrouter", chatClient);
var runtime = new InMemoryAgentRuntime(
    agentRegistry: agentRegistry,
    toolRegistry: toolRegistry,
    chatClientProvider: chatClientProvider);

// --- Run the agent ---
var input = args.Length > 0
    ? string.Join(" ", args)
    : "Quanto é 258 mais 852? Use a ferramenta de soma.";

Console.WriteLine($"You: {input}");
Console.Write("Assistant: ");

var request = new AgentRunRequest(agent.Id, input) { TenantId = "default" };

try
{
    await foreach (var evt in runtime.RunAsync(request, CancellationToken.None))
    {
        switch (evt.Type)
        {
            case AgentRunEventType.OutputDeltaProduced:
                Console.Write(evt.Message);
                break;
            case AgentRunEventType.ToolCallRequested:
                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine($"\n[Tool Requested: {evt.Message}]");
                Console.ResetColor();
                break;
            case AgentRunEventType.ToolCallStarted:
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"[Tool Execution: {evt.Message}]");
                Console.ResetColor();
                break;
            case AgentRunEventType.ToolCallCompleted:
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"[Tool Result: {evt.Message}]");
                Console.ResetColor();
                break;
            case AgentRunEventType.UsageRecorded:
                Console.WriteLine();
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine($"[{evt.Message}]");
                Console.ResetColor();
                break;
            case AgentRunEventType.RunFailed:
            case AgentRunEventType.BudgetExceeded:
            case AgentRunEventType.ContextLimitExceeded:
                Console.WriteLine();
                Console.ForegroundColor = ConsoleColor.Red;
                Console.Error.WriteLine($"Run failed: {evt.Message}");
                Console.ResetColor();
                break;
        }
    }

    Console.WriteLine();
}
catch (LariException ex)
{
    Console.WriteLine();
    Console.ForegroundColor = ConsoleColor.Red;
    Console.Error.WriteLine($"Error [{ex.Category}]: {ex.Message}");
    Console.ResetColor();
    return 2;
}

return 0;

internal sealed class MathTools
{
    [System.ComponentModel.Description("Adds two numbers.")]
    [ToolName("add")]
    public int Add(int left, int right) => left + right;
}
