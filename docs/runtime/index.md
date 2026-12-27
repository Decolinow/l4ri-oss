← [Documentation home](../README.md)

# Runtime — orchestration and execution

![Run trace showing the events of one run](../screenshots/ui/25-runs-trace.png)

*A run as the trace page shows it: started, usage, tool call, model request, output and completion. See the [screenshot gallery](../frontend/screenshots.md#25-run-trace).*

**Capability:** the default implementation of `IAgentRuntime` and the other
execution-facing ports [Core](../core/index.md) defines — the agent loop,
built-in tools, the hook engine, placeholder substitution, and the security
components that guard tool execution. **Project:** `Lari.AI.Runtime`.
**Dependency rule:** depends on `Lari.AI.Core` only; adapters (persistence,
providers) are wired in by the host, not referenced directly — see
`Applications → Web/Hosting → Runtime → Core` in the [architecture
overview](../ARCHITECTURE.md#dependency-model).

## Pages in this section

- [Execution Loop](execution-loop.md) — the `InMemoryAgentRuntime` loop,
  approval flow, timeout enforcement, distributed orchestration/recovery,
  multi-agent delegation, run cancellation
- [Record and replay runs](record-and-replay.md) — record model calls with
  secrets masked, replay them as a test, and the `dotnet new lari-agent` template
- [Background tools](background-tools.md) — tools that return an action id at
  once and run later through a durable action, an approval that does not pause
  the run, the executor, its guarantees and configuration
- [Publishing into a conversation](conversation-publisher.md) — a host module
  adds an assistant message with media to a session outside a run, reports job
  progress, and the open chat receives both (session channel, history cursor)
- [Built-in DefaultAgent orchestration](default-agent-orchestration.md) —
  host composition, first-level routing, prompt context, knowledge-base access,
  and the DefaultAgent tests
- [Outcomes](outcomes.md) — the final answer is reviewed against a rubric and
  rewritten until it passes, within attempt and cost limits
- [Work plans](plans.md) — long tasks split into checked tasks: states, limits,
  failures, permissions, scheduling and the cost of the planner model
- [Built-in Tools](built-in-tools.md) — RAG, memory, file/network, and
  system tools registered automatically
- [Long input as a file](long-chat-input.md) — a chat message over
  `Lari:Chat:InlineInputCharacters` is saved as a file and the model gets a
  preview and the path; keys, limits, how the agent reads it, delegation,
  retention and security notes
- [Chat image attachments](chat-image-attachments.md) — attaching a PNG, JPEG
  or WebP to a message: the upload checks, the re-encode, the `mediaIds` run
  field and the reference an agent gets (never the bytes)
- [Evaluation engine](evaluation.md) — contracts, graders, job service, store and quality dashboard for agent evaluations
- [Code execution](code-execution.md) — running code on Anthropic's servers: off by default, data leaves the installation, which tools the code may call
- [Asking the user during a run](user-questions.md) — the `ask_user_question`
  tool: the `WaitingForInput` pause, answer and dismiss routes, expiry, limits
- [Tool approval attestation](tool-approval-attestation.md) — statements a person
  must make before a tool may run, and how they reach the tool
- [MCP servers](mcp-servers.md) — the stdio, Streamable HTTP and HTTP with SSE
  transports, authentication from a secret, the operator host policy, limits
  and reconnect rules
- [Prompt catalog](../prompts/index.md) — reusable prompts, nested expansion,
  module seeds, and persistence
- [Skills](../skills/index.md) — tenant catalog, agent bindings, progressive
  instruction/tool disclosure, and `SKILL.md` import/export
- [Hooks & Placeholders](hooks-and-placeholders.md) — the event-driven hook
  engine; placeholder substitution has its own [guide](../placeholders/index.md)
- [Security & Diagnostics](security-and-diagnostics.md) — `OutboundHttpPolicy`
  (SSRF guard), zip bomb guard, login lockout, runtime limits, OpenTelemetry
  diagnostics
- [CLI agents](cli-agents.md) — the operational guide: what is implemented,
  configuration keys and defaults, isolation, providers, budgets, and the
  workspace, approval, resume and structured-output extensions
- [CLI agents design contract](anthropic-and-cli-agents.md) — the design
  rationale and compatibility criteria behind CLI agents and the direct
  Anthropic provider, with an implementation-status table. Where it differs
  from the guide, the guide wins.
- [DI Registration & Tool Discovery](di-and-tool-discovery.md) — how a host
  wires the runtime together, and how `InMemoryToolRegistry` discovers C#
  methods as tools

## See also

- [Core](../core/index.md) — the contracts this project implements
  (`AgentDefinition`, `AgentRun`, `AgentRunEvent`, `ToolDescriptor`, ...)
- [Storage](../storage/index.md) — object storage the runtime's document
  ingestion and channel adapters write through (not orchestrated by the
  runtime itself)
- [Persistence](../persistence/index.md) — which adapter backs each `I*Store`/`I*Bus`
  port the execution loop depends on
- [Security](../security/index.md) — the full security documentation (this
  section's [Security & Diagnostics](security-and-diagnostics.md) page
  covers only the runtime-level components)
