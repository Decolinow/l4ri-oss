← [Web integration](index.md)

# Agents over MCP and A2A

`Lari.AI.Extensions.Web` can expose the agents of a tenant to other programs: as a
[Model Context Protocol](https://modelcontextprotocol.io/specification/2026-07-28) (MCP) server, for clients such as Claude Code
or Claude Desktop, and as an [Agent2Agent](https://a2a-protocol.org/v1.0.0/specification/) (A2A) 1.0 server, for agents of other
runtimes. Both are **off by default**.

## Switch it on

| Setting | Default | Meaning |
|---|---|---|
| `Lari:AgentProtocols:Mcp:Enabled` | `false` | Serves `POST /api/lari/mcp`. |
| `Lari:AgentProtocols:A2A:Enabled` | `false` | Serves the routes under `/api/lari/a2a/agents/{agentId}`. |
| `Lari:AgentProtocols:Agents` | empty | The agents exposed to both protocols, by id or name; `*` lists every agent. **Empty exposes none.** |
| `Lari:AgentProtocols:AllowedOrigins` | empty | Web origins allowed to call. A request with any other `Origin` header gets 403; a request without one (a program, not a web page) passes. A browser client also needs the host's CORS policy. |
| `Lari:AgentProtocols:PublicBaseUrl` | request host | The base URL written in agent cards. Set it behind a proxy. |
| `Lari:AgentProtocols:WaitSeconds` | `60` | How long a call waits for the run to end before it answers "still working" (0 to 600). |
| `Lari:AgentProtocols:StreamSeconds` | `300` | How long one A2A stream stays open for a task that has not ended (1 to 3600). The run goes on; subscribe again. |

A switched-off endpoint answers 404 to a signed-in caller.

## What applies to every call

- **Authentication.** A [personal access token](../api/index.md#personal-access-tokens-apimetokens) with `lari.runs.execute`, sent
  as `Authorization: Bearer lpt_...`. A session token is refused.
- **Tenant.** The tenant of the token. Agents and runs of another tenant do not exist for the caller. A caller reads and cancels
  only their own top-level runs.
- **Which agents.** Listed (`Lari:AgentProtocols:Agents`), enabled agents whose required roles and access profiles the caller meets. A personal access token carries no
  role, so an agent that requires a role is not exposed.
- **Permission ceiling.** Every run is limited to the permissions of the token, delegated runs included.
- **Runs.** A call starts an ordinary run: input guardrails, budgets, tool authorization, the run history and the rate limit of
  `POST /api/lari/runs` (30 requests per minute per user by default, shared with it) apply.
- **Approvals.** A tool that needs approval pauses the run. Neither protocol can approve: the answer says the run is waiting and
  links to the approvals screen (`Frontend:BaseUrl` + `/approvals`), and nothing runs until a person decides.

> **Keep the approval a human one.** The [approval routes](../api/index.md#approvals-apilarirunsrunidapprovals) of the REST API
> accept a personal access token of the run's owner. A program that holds the token and can send arbitrary HTTP requests could call
> them. Do not give such a program the token value: put it in the MCP or A2A client configuration, give it `lari.runs.execute` only,
> and never `lari.tools.privileged` (privileged calls then cannot be approved with it).

Questions to the user (`ask_user_question`) are not offered to the agent. A message is limited to 32,000 characters. MCP calls
are independent of each other; A2A keeps a conversation per context (below).

## Controllers, not a separate package

The design asked for a package `Lari.AI.Extensions.Mcp.Server` with `AddLariMcpServer()` and `MapLariMcp()`. Both servers are
controllers of `Lari.AI.Extensions.Web` instead: they need what that package already owns (personal access token authentication, the
tenant claim, the rate-limit policy, background dispatch and draining, the agent access policy), so a second package would repeat it
or depend on all of it. The opt-in the design asked for is kept by configuration: nothing answers until a protocol is enabled **and**
agents are listed. Also different from the design: there is one tool per agent rather than a `run_agent` tool, and an approval is
always answered with the approval link (no MCP elicitation), so no protocol client can approve.

## MCP

The server speaks Streamable HTTP and answers each request with one JSON response. It serves revision `2026-07-28` and the
`initialize` revisions `2025-03-26`, `2025-06-18` and `2025-11-25`. It offers tools only:

- one tool per agent, `agent_<name>` (`message`); agents whose names give the same tool name also carry their id;
- `get_run` (`runId`): the state and the answer of a run.

The result's `structuredContent` holds `runId` and `status`: `completed`, `working`, `awaiting_approval` (with `approvalUrl`),
`awaiting_input`, `failed` or `cancelled`. Tools of an agent are not exposed on their own; they run only inside an agent's run, where
approvals are enforced.

Claude Code:

```bash
claude mcp add --transport http lari https://your-host/api/lari/mcp --header "Authorization: Bearer $LARI_TOKEN"
```

## A2A

Each agent has its own interface. Its card is at `GET /api/lari/a2a/agents/{agentId}/.well-known/agent-card.json` and needs the
token too. `POST /api/lari/a2a/agents/{agentId}` takes JSON-RPC requests with the `A2A-Version: 1.0` header:

| Method | Behavior |
|---|---|
| `SendMessage` | Starts a run from the text parts. `configuration.returnImmediately` skips the wait. |
| `SendStreamingMessage` | The same, answered with server-sent events. |
| `GetTask` | The task (run) of the caller. |
| `ListTasks` | The caller's tasks of this agent, newest status first. Filters: `contextId`, `status`, `statusTimestampAfter`; `pageSize` (1 to 100, default 50) with `pageToken`; `includeArtifacts`. |
| `SubscribeToTask` | A stream of a task that has not ended. |
| `CancelTask` | Cancels it; a run being executed stops on its next check. |

**Contexts.** A message without `contextId` opens a new conversation, which also appears in the user's chat list; the task carries
its id. A later message with that `contextId` (and no `taskId`) starts a new task that reads the conversation so far. Only a
conversation that A2A opened, for the same tenant, user and agent, can be continued; any other id is refused. A context takes one
message at a time: while a task of it runs or waits for an approval, a new message gets `UNSUPPORTED_OPERATION`. A message with a
`taskId` is refused too, so a message never decides an approval.

**Streams.** The first event is the `task`, then `artifactUpdate` chunks of the answer and a `statusUpdate` on each state change.
When the task ends, a last `artifactUpdate` with `append: false` carries the whole answer. The stream stays open while a person
decides an approval, and closes when the task ends, after `StreamSeconds`, or when the server stops. The token is checked when the
stream opens. A proxy in front must not buffer `text/event-stream`.

**Listing limit.** `ListTasks` reads the 1,000 most recently created runs of the agent; `totalSize` counts within them. No task
`history` is returned.

Task states: submitted, working, completed, failed, canceled, input required, and `TASK_STATE_AUTH_REQUIRED` while a person has to
approve a call. Not supported: push notifications, further messages to a task and non-text parts.
