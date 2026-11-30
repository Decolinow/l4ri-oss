← [Examples](index.md) · [Documentation home](../README.md)

# Framework Examples

These examples compose reusable Lari.AI packages: Core, Runtime, provider,
retrieval, managed tools, placeholders, and persistence. For runnable project
layouts, see the [sample index](index.md) and
[distributed sample guide](distributed.md).

## Creating a Basic Agent with OpenRouter

The runnable console sample is [`Lari.Samples.ConsoleAgent`](../../Lari/Lari.Samples.ConsoleAgent/Program.cs). It uses the OpenRouter provider and a local C# tool; no ASP.NET host or database is needed.

### Define a C# tool

```csharp
using System.ComponentModel;
using Lari.AI.Core.Tools.Ports;

public class MathTools
{
    [Description("Adds two numbers.")]
    [ToolName("add")]
    public int Add(int left, int right) => left + right;
}
```

### Compose and run the agent

The sample reads `OPENROUTER_API_KEY` and optional `OPENROUTER_MODEL` from the
environment. Its default model is `openai/gpt-4o`.

```csharp
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;

var apiKey = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY")
    ?? throw new InvalidOperationException("OPENROUTER_API_KEY is required.");
var model = Environment.GetEnvironmentVariable("OPENROUTER_MODEL") ?? "openai/gpt-4o";

var toolRegistry = new InMemoryToolRegistry();
await toolRegistry.RegisterAsync(new MathTools());
var addTool = (await toolRegistry.ListAsync(ToolQuery.All))
    .Single(tool => tool.Name == "add");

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
    systemPrompt: "You are concise. Use the 'add' tool for math calculations.",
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

var request = new AgentRunRequest(agent.Id, "How much is 123 + 456?")
{
    TenantId = "default",
    UserId = "user-1"
};

await foreach (var evt in runtime.RunAsync(request, CancellationToken.None))
{
    if (evt.Type == AgentRunEventType.OutputDeltaProduced)
    {
        Console.Write(evt.Message);
    }
}
```

For ASP.NET Core hosting, use the current [`Lari.AI.Api/Program.cs`](../../Lari/Lari.AI.Api/Program.cs) and [API host guide](../../Lari/Lari.AI.Api/README.md). The community API composes `AddLariWebApi()` and `AddLariWeb()` and conditionally registers Redis persistence; it does not automatically select MongoDB.

## Two-stage RAG Retrieval

Assign one or more vector store names to `AgentDefinition.KnowledgeBases`. The runtime automatically exposes:

```text
search_knowledge_base(collection, query)
search_document(documentId, query, limit)
```

The first call discovers relevant chunks and returns their `documentId`. Use the second call to search only inside a selected long document. The runtime injects the execution tenant; the model cannot override it.

Example tool sequence:

```text
search_knowledge_base(
  collection: "lari-default-policies-...",
  query: "privileged access"
)

search_document(
  documentId: "019fa123-...",
  query: "How often must privileged access be reviewed?",
  limit: 5
)
```

## Managed API Tools

Use the administration API or React admin UI to publish an HTTP endpoint as an agent tool:

```http
POST /api/admin/integrations/api-tools
Content-Type: application/json

{
  "name": "Weather API",
  "description": "Get current weather for a city",
  "httpMethod": "GET",
  "endpointTemplate": "https://api.example.com/weather?city={{city}}",
  "contentType": "application/json",
  "headers": { "Authorization": "Bearer ${{secret:weather-api-key}}" },
  "parameters": [
    { "name": "city", "description": "City name", "type": "string", "isRequired": true }
  ],
  "isEnabled": true,
  "risk": "ReadOnly",
  "requiresApproval": false,
  "timeoutSeconds": 30
}
```

Test the tool before enabling it:

```http
POST /api/admin/integrations/api-tools/{toolId}/test
Content-Type: application/json

{ "arguments": "{\"city\": \"São Paulo\"}" }
```

The tool appears in the agent editor for assignment. Headers are masked in admin responses; the `ReconcileMaskedHeaders` logic preserves secrets on save.

## Managed MCP Servers

Register an MCP `stdio` server:

```http
POST /api/admin/integrations/mcp-servers
Content-Type: application/json

{
  "name": "My MCP Server",
  "command": "node",
  "arguments": "server.js",
  "workingDirectory": "/path/to/server",
  "isEnabled": true
}
```

Discover tools:

```http
POST /api/admin/integrations/mcp-servers/{serverId}/discover
```

Newly discovered tools are disabled, privileged, and approval-required until reviewed. Configure each tool's policy:

```http
PUT /api/admin/integrations/mcp-servers/{serverId}/tools/{toolName}
Content-Type: application/json

{
  "isEnabled": true,
  "risk": "Write",
  "requiresApproval": false,
  "requiredRoles": [],
  "requiredPermissions": ["lari.tools.execute"]
}
```

## Placeholders

Configure a placeholder via the admin API:

```http
POST /api/admin/placeholders
Content-Type: application/json

{
  "name": "company-name",
  "description": "The company name",
  "source": "Fixed",
  "value": "Acme Corp"
}
```

Use it in an agent's system prompt:

```
You work for ${{company-name}}. The current user is ${{userId}}.
```

See [Placeholders](../placeholders/index.md) for the complete system documentation.

## Multi-Agent Delegation

Agents can delegate work to other agents configured in `DelegationTargets`. The runtime exposes each allowed target as a synthetic function `delegate_to_<agent_name>`.

```csharp
var specialist = AgentDefinitions.CreateDefault(
    name: "specialist",
    description: "Handles math and calculations",
    systemPrompt: "You are a math specialist. Solve calculations precisely.",
    chatClientName: "OpenRouter",
    modelId: "anthropic/claude-3.5-sonnet");

var orchestrator = AgentDefinitions.CreateDefault(
    name: "orchestrator",
    description: "Routes tasks to specialists",
    systemPrompt: "Delegate math tasks to the specialist agent.",
    chatClientName: "OpenRouter",
    modelId: "anthropic/claude-3.5-sonnet",
    delegationTargets: [specialist.Id]);

// Register both agents in the registry, then run the orchestrator.
// The model will call delegate_to_specialist when it needs math help.
// DelegationStarted/DelegationCompleted events carry RootRunId/ParentRunId
// for correlation across the delegation chain.
```

Limits enforced at runtime: `MaxDelegationDepth` (default 3), `MaxChildAgents` (default 8), and cycle detection via `DelegationChain`.

## Running the community API with MongoDB

```bash
export ConnectionStrings__Mongo="mongodb://root:<password>@<host>/?authSource=admin"
export Lari__Persistence__Mongo__Required="true"
export LARI_ENCRYPTION_KEY="$(openssl rand -base64 32)"
dotnet run --project Lari/Lari.AI.Api/Lari.AI.Api.csproj
```

The community API keeps its core state in MongoDB when `ConnectionStrings__Mongo` is configured (the Docker Compose install does this by default); without it the stores are in memory. Redis (`ConnectionStrings__Redis`) is optional and only supplies locks and cancellation flags, never state. Qdrant is not registered automatically. See the [API README](../../Lari/Lari.AI.Api/README.md#persistence) for the exact persistence boundary and OpenRouter/default-agent configuration.
