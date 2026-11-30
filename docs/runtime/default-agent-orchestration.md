← [Runtime](index.md) · [Documentation home](../README.md)

# Built-in DefaultAgent orchestration

The shared implementation lives in `Lari.AI.Core` and `Lari.AI.Runtime`; a host opts in and supplies the provider and model.

## Ownership

| Concern | Owner | Responsibility |
| --- | --- | --- |
| Agent identity and routing contracts | `Lari.AI.Core` | `AgentKind`, `AgentDelegationMode`, `IAgentTopologyResolver`, routing summaries, limits, and knowledge-base resolver ports. |
| Default definition and execution | `Lari.AI.Runtime` | System prompt, generic tool catalog, idempotent registration/migration, first-level routing, dynamic placeholders, and RAG access checks. |
| Host composition | community or consuming host | Supplies registry/stores, provider credentials and model choice; opts into orchestration and decides whether to register the default agent. |
| Product agents and screens | Consuming application | Adds product-specific agents/tools through host extension points and consumes the shared contracts. |

Important source files are `Lari/Lari.AI.Core/Agents/Domain/AgentRouting.cs`,
`Lari/Lari.AI.Runtime/Agents/Application/DefaultAgentDefinitionFactory.cs`,
`DefaultAgentRegistrationService.cs`, `DefaultAgentTopologyResolver.cs`,
`Lari/Lari.AI.Runtime/Placeholders/Application/DefaultAgentRoutingPlaceholderProvider.cs`,
and `Lari/Lari.AI.Runtime/Agents/Application/DefaultAgentKnowledgeBaseResolver.cs`.

## Host setup

1. Register the runtime and the host's registry, stores, authentication, and
   chat client provider.
2. Call `AddLariAgentOrchestration()`. It registers the topology resolver,
   knowledge-base resolver, placeholder providers, and registration service.
3. If the host has a configured `DefaultAgent:ModelId`, create
   `DefaultAgentOptions.CreateCore(chatClientName, modelId)` and pass it to
   `InitializeLariCoreHostAsync()`. The shared initialization calls
   `EnsureLariDefaultAgentAsync()`; the host still owns provider/model settings.
4. Do not add a second prompt, topology algorithm, or generic skill/RAG list in
   the host. Add-on tools and agents belong in the host's extension callback.

The community API host reads two keys for step 3 (`Lari/Lari.AI.Api/Program.cs`):

| Key | Default | Effect |
| --- | --- | --- |
| `DefaultAgent:ChatClientName` | empty: automatic | Pins the built-in agent to a chat provider module. Empty keeps it automatic: the provider and model are resolved at run time, per tenant, from `DefaultAgent:ProviderPreference`. The value `local-echo` selects the offline, keyless provider of the API host; see [First chat](../../Lari/Lari.AI.Api/README.md#first-chat) |
| `DefaultAgent:ModelId` | empty | Model of a pinned built-in agent (empty: the provider's default). A model without a name points at OpenRouter |
| `DefaultAgent:ProviderPreference` | `anthropic, google-gemini, openrouter, amazon, google, openai, zai, pollinations, local-echo` | Module ids the automatic agent tries, in order, comma-separated. A module is usable when it is registered, enabled for the tenant and fully configured (every required parameter set, AWS Bedrock with one credential set); `local-echo` is the last fallback and exists only when the host registers it. With none usable the run fails with `provider_not_configured` ("No model provider is configured: add a key in Admin > Modules"). The run trace names the provider and model it used |

The `DefaultAgent` definition is the host's. An Administrator can edit it per tenant (prompt, model, parameters, tools, roles, enabled state, and so on) in Administration, Agents; the edit is a per-tenant override that never rewrites the shared definition, and "Reset to default" removes it. See [host-defined agents and tenant overrides](../core/agents-and-runs.md#host-defined-agents-and-tenant-overrides).

An Administrator can also choose which agent the chat UI and `useDefaultAgent` runs use per tenant through `defaultAgentId`
in [`PUT /api/admin/settings`](../api/index.md#put-apiadminsettings); the built-in orchestrator is the fallback. The dynamic context
blocks are switched per tenant with [`/api/admin/context-settings`](../api/index.md#get-apiadmincontext-settings).

Registration is explicit because the library cannot choose a provider, model,
or persistence implementation for a consumer. `DefaultAgentRegistrationService`
uses the built-in kind when present, migrates a legacy shared agent by name,
preserves its ID, and does not register a duplicate on repeated initialization.

## Delegation input

A `delegate_to_*` call passes its `task` argument to the child run as the child's input text, unchanged, for every target agent whatever its owner module. The child starts without the parent's chat session, so the task has to carry everything the child needs; the parent's original request is not added. The child run is correlated to the parent through its parent, root and depth fields.

### Shaping the delegation input

A host or product that needs another input shape for some targets implements `IDelegationInputFormatter` (`Lari.AI.Core.Agents.Ports`) and registers it as a singleton; the runtime needs no fork and no change. With none registered the behavior above is unchanged (`IdentityDelegationInputFormatter` documents it). The runtime calls the formatter once per delegation, after the depth and cycle checks and before the child run is created, with a `DelegationInputRequest`:

| Member | Content |
| --- | --- |
| `TenantId`, `ParentRunId`, `RootRunId`, `ParentAgentId` | Ids of the delegating run and agent. |
| `TargetAgentId`, `TargetAgentName`, `TargetOwnerModule` | The target agent; the owner module is null for an agent no module owns. |
| `ChildDepth` | Delegation depth of the child (1 for a delegation from a top-level run). |
| `Task` | The `task` text of the `delegate_to_*` call. |

The request carries ids, names and the task text only: no credentials, settings, user identity or chat history. The returned text becomes the child's input (its stored `Input`); the `DelegationStarted` event and the trace keep the model's original task. `ModuleDelegationInputFormatter` is a ready-made selector by owner module (case-insensitive; other modules keep the task unchanged):

```csharp
services.AddSingleton<IDelegationInputFormatter>(
    new ModuleDelegationInputFormatter()
        .Add("reports", request => $"Report request for tenant run {request.RootRunId.Value}:\n{request.Task}"));
```

A formatter that throws, or returns null or white space, fails that delegation only: no child run is created, the parent's model receives the stable result `Delegation input could not be prepared.`, the `DelegationCompleted` event is an `isError` event with `errorCode` `delegation_input_failed`, and the parent keeps running. The exception text goes to the log, never to the model. A cancellation propagates. The formatter runs for every route that delegates (the model loop, a deterministic plan and a CLI agent's delegation tool) because they share one delegation path. It must not do slow or side-effecting work.

## Routing and prompt context

`DefaultAgentTopologyResolver` produces a tenant-scoped snapshot. The standard
DI path also supplies `IAgentAccessPolicy` and `IAgentKnowledgeBaseResolver`.
The same resolver is injected into runtime delegation and the dynamic
placeholder provider, so the prompt catalog and `delegate_to_*` tools use the
same routing result.

The resolver builds topology in this order:

1. Loads the tenant's agents, including shared agents, and excludes any
   wrong-tenant record and the built-in DefaultAgent from the structural graph.
2. Derives explicit `DelegationTargets` edges across all remaining tenant
   agents, including disabled agents and agents the current user cannot
   execute. An edge from another tenant is ignored.
3. Removes disabled agents and the current requesting agent, then applies the
   user's `IAgentAccessPolicy` to find agents available to that user.
4. Applies legacy `AllVisibleAgents` as a dynamic discovery mode only among
   available parents and targets. A disabled or unauthorized `AllVisibleAgents`
   parent does not hide every other agent in the tenant.
5. Removes candidates with an incoming explicit edge or an incoming dynamic
   `AllVisibleAgents` edge, then sorts the roots by module owner, name, and ID
   and applies the configured maximum.

The built-in DefaultAgent is a catalog consumer and never acts as a structural
parent. An explicit child stays out of the first-level catalog even when its
parent is unavailable; dynamic `AllVisibleAgents` targets follow the current
user's available-agent set.

Deriving structure before user authorization intentionally keeps a child out
of a user's top-level catalog even when its parent is not authorized for that
user. The same resolved catalog must drive routing placeholders and
`delegate_to_*` tools so the prompt never advertises a different set of agents
from the runtime.

The default bounds are 32 agents, 6 knowledge bases per agent, 6 capabilities
per agent, 240 characters for an agent description, 160 characters for a
knowledge-base description, and 6,000 characters for the rendered routing
context. The topology is recomputed for each run; placeholder values are cached
inside that run's resolution context.

The provider offers these built-in names: `defaultAgent.routingContext`,
`defaultAgent.firstLevelAgents`, `defaultAgent.knowledgeBases`,
`defaultAgent.catalogVersion`, `defaultAgent.ragCollections`,
`defaultAgent.workspaceContext`, and `defaultAgent.contextGuidance`. It returns
them only for an agent with kind `BuiltInDefaultOrchestrator` and respects the
tenant's persisted DefaultAgent context settings.

## Knowledge-base enforcement

For ordinary agents, a collection is usable only when its ID, name, or vector
store name appears in `AgentDefinition.KnowledgeBases`, the collection is
enabled, and it belongs to the current tenant. The RAG search and document
search tools resolve the run and its agent before access; missing wiring or an
unresolvable run fails closed. The built-in orchestrator has a separate rule:
it may use enabled collections in the current tenant when the host authorizes
the retrieval tool. Tenant scoping and tool authorization still apply.

## Tests

- `Lari/Lari.AI.Runtime.Tests/Agents/Execution/Domain/DefaultAgentRoutingTests.cs`: resolver cases for denied and disabled explicit parents, tenant isolation and `AllVisibleAgents` behavior.
- `DefaultAgentRuntimeRoutingE2ETests.cs`: a denied parent/child tree exposes only the allowed root in both the prompt catalog and the delegate tools.
- `DefaultAgentCompositionTests.cs`: orchestration and execution extensions resolve the runtime and placeholder provider against one resolver.
- `Lari/Lari.AI.Runtime.Tests/Agents/Application/DefaultAgentDefinitionFactoryTests.cs` and `Lari/Lari.AI.Api.Tests/CoreApiBootstrapJourneyTests.cs`: registration migrates a legacy shared agent, keeps its ID, reuses the definition on repeated registration, and seeds only when a model is configured.
- `Lari/Lari.AI.Runtime.Tests/Retrieval/Domain/AgentKnowledgeBaseAccessTests.cs`: RAG collection and document search fail closed on missing run, agent or access wiring.

- `Lari/Lari.Samples.AgentTeam.Tests` runs the [agent team example](../examples/agent-team.md) offline: the built-in orchestrator, a delegation tree, refusals, limits and access filtering.

The deterministic routing contract tests need no external model.
