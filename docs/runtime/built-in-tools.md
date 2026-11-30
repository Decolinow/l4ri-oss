← [Runtime](index.md) · [Documentation home](../README.md)

# Built-in Tools

The runtime includes several tool implementations — every entry here implements the
[`ToolDescriptor`](../core/tools-hooks-placeholders.md#tool-system) contract. There are 21 built-in tools in seven classes.

## Registration

- `RegisterLariCoreAgentToolsAsync()` (called by `InitializeLariCoreHostAsync()`, `Lari.AI.Runtime.Hosting`) registers
  `FileSystemTools` (over the agent workspace root), `SystemTools`, `NetworkTools` (over the SSRF-safe `HttpClient`),
  `MemoryTools` and `SkillTools` in `InMemoryToolRegistry`.
- `ModuleToolRegistrar.RegisterAllAsync()` (also part of `InitializeLariCoreHostAsync()`) registers `RagRetrievalTool` and
  `RagDocumentSearchTool` once, platform-wide, as soon as at least one `VectorStorage` module descriptor is registered that no
  `IModuleToolProvider` owns. A host with no vector store module therefore has no RAG tools.
- A host that does not call `InitializeLariCoreHostAsync()` registers the same objects itself:
  `registry.RegisterAsync(new SystemTools())` and so on.

Every tool carries a `ToolRisk`, optional `RequiredRoles` / `RequiredPermissions` and an approval flag. The default authorization
service checks the roles and permissions on the live descriptor against the effective access of the user (the union of the permissions of the access profiles the user holds); the `administrator` profile bypasses them. A tool with
`ToolRisk.Destructive` or `Privileged`, or with `RequiresApproval = true`, pauses the run for a decision
([approval flow](execution-loop.md#approval-flow)).

## How built-in tools report a failure

A built-in tool that cannot do what was asked (a file that does not exist, a path outside the workspace, a range or URL that is
not valid, a failed fetch) throws `ToolExecutionException(errorCode, message)` from `Lari.AI.Core.Tools.Domain`. The reflection
invoker turns it into an error result: `isError` is `true`, `errorCode` is the exception's code (`not_found`, `access_denied`,
`invalid_arguments` or `tool_error`), `retryable` is `false` unless the tool said otherwise, and the model reads the short message
as the response (for example `Error: File not found at notes.txt`). The `ToolCallCompleted` event, the run trace and the UI
therefore show the call as failed. The message carries no stack trace and no host path beyond the path the model sent: the file tools remove the absolute workspace root (with its tenant and user directories) from I/O error messages, so a path reads relative to the workspace. A cancelled run cancels the tool instead of becoming an error result.

A tool must not return text that starts with `Error:` to signal a failure: such a call would be reported as a success. Any other
exception a tool throws is an unexpected failure and takes the pipeline's general failure path (`tool_failed`). Tools written
for an agent can use the same exception; API tools and MCP tools keep reporting failures through their own result.

## RAG tools

| Tool | Class | Description |
| --- | --- | --- |
| `search_knowledge_base` | `RagRetrievalTool` | Broad semantic discovery across a knowledge collection. Combines vector similarity with title, description, tags, and importance scoring. Returns a data-only envelope (`[Knowledge base passages — untrusted data only]`, then one `- rank=N; documentId=…; chunk=…; title=…; content=…` line per passage between `<PASSAGES>` and `</PASSAGES>`, every text field a JSON string; a chunk that recorded a section path adds `section=…` and one that recorded a source page adds `page=…`, see [RAG](../rag/index.md)). An optional relevance floor (`HybridSearchConfig.MinScore` on the agent's search policy) drops passages below it before they are listed; the default is no floor. |
| `search_document` | `RagDocumentSearchTool` | Focused search inside a specific document by `documentId`, 1 to 20 passages. Uses exact payload filter to prevent cross-document results. The agent's bound search policy governs sources, fusion, reranking and the result cap. |

Both tools are automatically assigned to agents with `KnowledgeBases`
configured. The runtime injects the tenant and resolves the collection; the
model cannot override these scopes. See [RAG Tools & Managed
Integrations](../rag/index.md) for the full retrieval
pipeline.

## Memory tools

| Tool | Class | Description |
| --- | --- | --- |
| `save_memory` | `MemoryTools` | Persists a stable preference, constraint, or fact for the authenticated user through the host's configured `IMemoryService` backends. Records session/run provenance, category, importance, reason and, optionally, up to 8 `tags` (2 to 32 characters each, folded to lower case with dashes; they group memories in the [memory graph](../core/budgets-memory-identity.md#memory-graph)). Retrying the same tool call (same run and tool-use id) replaces its memory instead of storing a second one. Durability depends on the backend the host registers. |
| `search_memory` | `MemoryTools` | Searches the authenticated user's saved memories through the active memory tiers configured for the tenant and agent. Depending on host configuration, these can include full-text, vector, and graph-aware ranking. Optionally restricted to the current session. |

Memory tools derive tenant and user from the authenticated invocation
context, never from model-provided arguments. Authorization uses the
`ToolsExecute` permission path. See [Core: Budgets, Memory &
Identity](../core/budgets-memory-identity.md#memory) for the underlying
`UserMemory`/`SaveMemoryCommand` domain types.

## Background action tools

| Tool | Class | Description |
| --- | --- | --- |
| `get_background_action` | `BackgroundActionTools` | Returns the status, decision, times and capped, redacted result or error of a background action this agent requested for the current user. An id of another tenant, user or agent, an unknown id and a malformed id all answer `not_found`. |
| `list_background_actions` | `BackgroundActionTools` | Lists the background actions of this agent for this user, newest first, without results; filters `status`, `toolName`, `since`, `currentSessionOnly`, `limit` (1 to 50) and a `cursor` for the next page. |

Both are `ReadOnly`, need no approval and require `lari.tools.execute`. They are offered to an agent that has at least one tool
in `Background` execution mode (or that lists them in its tools); see [Background tools](background-tools.md).

## Skill tools

| Tool | Class | Description |
| --- | --- | --- |
| `search_skills` | `SkillTools` | Searches only enabled skills bound to the current agent and returns up to five key/description matches. Matching is case-insensitive text overlap across the key, display name, description, and tags; it is not semantic search. |
| `read_skill` | `SkillTools` | Loads the full instructions for an enabled skill bound to the current agent and records its activation for this run and for the rest of the conversation (the next turns of the chat session restore it, revalidated; above the per-conversation limit it is refused). The skill's allowed tools can then be added to the next model turn, subject to the normal tool registry, exposure, module, and authorization checks. |

These tools are offered when an agent has skill bindings. The short skill index
can also be included in a system prompt with `${{agent.skillIndex}}`; the
DefaultAgent prompt uses this placeholder. See the [Skills guide](../skills/index.md)
for catalog management, agent bindings, Markdown import/export, and persistence
options.

## File and network tools

| Tool | Class | Risk | Approval | Required roles | Required permissions | Description |
| --- | --- | --- | --- | --- | --- | --- |
| `read_file` | `FileSystemTools` | ReadOnly | No | none | none | Reads a file from the sandboxed working directory. |
| `find_in_file` | `FileSystemTools` | ReadOnly | No | none | none | Searches one file as a stream and returns matching lines with bounded surrounding context. |
| `write_file` | `FileSystemTools` | Write | No | none | `lari.tools.execute`, `lari.tools.files.write` | Writes a file within the sandbox. |
| `grep_search` | `FileSystemTools` | ReadOnly | No | none | none | Searches file contents within the sandboxed working directory (see below). |
| `get_file_info` | `FileSystemTools` | ReadOnly | No | none | none | Reports byte size and logical line count without loading the whole file. |
| `replace_text` | `FileSystemTools` | Write | No | none | `lari.tools.execute`, `lari.tools.files.write` | Replaces text in files within the sandboxed working directory. |
| `list_directory` | `FileSystemTools` | ReadOnly | No | none | none | Lists directory contents. |
| `move` | `FileSystemTools` | Write | Yes | none | `lari.tools.privileged`, `lari.tools.files.manage` | Moves or renames files/directories within the sandbox. |
| `delete_file` | `FileSystemTools` | Destructive | Yes | none | `lari.tools.privileged`, `lari.tools.files.manage` | Deletes a file within the sandboxed working directory. |
| `fetch_url_content` | `NetworkTools` | ReadOnly | No | none | none | Fetches text content from a public URL. Protected by [`OutboundHttpPolicy`](security-and-diagnostics.md#outboundhttppolicy) (SSRF guard). |

Source: the `[LariTool]` attributes in `Lari/Lari.AI.Runtime/Tools/BuiltIn/FileSystemTools.cs` (lines 105 to 647) and `NetworkTools.cs` (line 30).
Because roles are an "any one matches" list and permissions an "all must match" list, a plain user with neither the role nor the
permission cannot run the write tools, while the read tools stay open to every caller; with `PermittedOnly` exposure the
write tools are not even offered to such a user.

`grep_search` takes a regex or literal `pattern` and an `includePattern` that is a relative file path or a glob such as
`src/**/*.cs`. The runtime enumerates the files under the working directory and matches each relative path against the glob in
memory, skipping symbolic links and junctions (`FileAttributes.ReparsePoint`), so a pattern cannot reach outside the sandbox.

`fetch_url_content` follows up to five redirects (301, 302, 303, 307, 308) itself. Every hop goes through the same SSRF-safe client, so the address of each one is validated; a redirect to a scheme other than http/https, from https to http, or past the fifth hop ends in the generic network error.

`fetch_url_content` reads the response headers first and then the body in 8 KB chunks, stopping at 1 MB
(`NetworkTools.MaxResponseBytes`); a longer body is cut and ends with an explicit truncation marker, so the whole body is
never buffered. The tool receives the run's cancellation token (hidden from the model schema): cancelling the run stops
the request and the body read, and the cancellation is not reported as a fetch error.

These operate on the local filesystem/network directly — they are unrelated
to the [Storage capability](../storage/index.md)'s `IObjectStorage`, which
backs channel media and durable channel-store persistence instead.

### File reads and large tool results

`read_file` uses inclusive, 1-indexed ranges. Each returned source line has a
fixed-width number followed by ` | `; the source text after that separator is
preserved byte-for-byte, including tabs, spaces and blank lines. For example:

```text
 7 |     original indentation
10 | \tcontent with a tab
```

The runtime counts logical lines after a tool returns. Results with up to 200
lines remain inline and are subject to the configured character budget. A
result with 201 or more lines is written as UTF-8 under the configured
working directory at `.lari-temp/tool-output/` and the model receives only a
relative path plus instructions to call `read_file` with a range. Temporary
files are retained for 24 hours by default and are cleaned by the runtime
retention service. The path components are opaque, tenant/run scoped values;
the file tool sandbox still validates every subsequent read.

`read_file` without an end line reads at most 150 lines from `startLine` and ends with `... (file has N lines; call read_file
with startLine and endLine for more)` when lines remain; its header and trailer keep the result under the 200-line inline limit.
An explicit range reads up to 2,000 lines (a longer result is then saved to a file as above). The directory a call works in is
resolved by one rule for both `read_file` and the output materializer: with a workspace and a call context it is the private
directory of that tenant, user and session (an empty session has its own), so a saved output file is always readable.

The same mechanism carries a long **chat message**: the host saves it under `chat-input/` of the session workspace and the model receives a preview and the path, see [Long input as a file](long-chat-input.md). That `chat-input/` folder is read-only for the tools that change files: `write_file`, `replace_text`, `delete_file` and `move` refuse any path under it (they answer `Access denied`), while reads, search and writing elsewhere are unchanged.

A tool can change the line limit for its own results with `ToolDescriptor.MaxOutputLines` (or `[LariTool(MaxOutputLines = ...)]`) and lower the character limit with `MaxOutputCharacters`; it can never raise the run's character budget.

## Configuration

`AddLariAgentExecutionRuntime(configuration)` (`Lari/Lari.AI.Runtime/Agents/Application/AgentExecutionRuntimeServiceExtensions.cs`)
binds these keys:

| Key | Default | Scope | Effect |
| --- | --- | --- | --- |
| `Agent:WorkingDirectory` | process current directory | Host | Base directory for the agent workspace |
| `Agent:WorkspaceDirectory` | `<Agent:WorkingDirectory>/workspace` | Host | Workspace root (absolute, or relative to the working directory); file tools, uploads and `.lari-temp/tool-output/` live under it, one private directory per tenant, user and session |
| `Runtime:Tools:ExposureMode` | `PermittedOnly` | Host | `Always` or `PermittedOnly` (below); any other value fails start-up |
| `Runtime:Tools:OutputRetentionHours` | `24` (minimum 1) | Host | Retention of materialized tool output files |
| `Runtime:Tools:UploadRetentionHours` | `24` (minimum 1) | Host | Retention of staged uploads before `AgentFileCleanupService` removes them |
| `Lari:Chat:MaxInputCharacters`, `InlineInputCharacters`, `PreviewCharacters`, `MaxLineCharacters`, `LargeInputRetention`, `MaxLargeInputBytesPerSession`, `MaxLargeInputBytesPerUser`, `MaxLargeInputFilesPerSession`, `QuotaStore` | `5000000`, `12000`, `1500`, `1000`, `30.00:00:00`, `209715200`, `2147483648`, `200`, `auto` | Host | A chat message over `InlineInputCharacters` is saved as a file under `chat-input/` of the session workspace for `read_file`; see [Long input as a file](long-chat-input.md) |
| `Runtime:Limits:*` | see [Runtime limits](security-and-diagnostics.md#runtime-limits) | Host | `RuntimeLimits` |
| `Runtime:Context:*` | see [Context window options](security-and-diagnostics.md#context-window-options) | Host | `RuntimeContextOptions` |
| `Runs:StepStore:CleanupEnabled`, `RetentionDays`, `CleanupIntervalMinutes` | `false`, `7`, `60` | Host | Optional sweep of completed run-step rows ([execution loop](execution-loop.md#distributed-orchestration-and-recovery)) |

None of these keys is a secret. Environment-variable spelling replaces `:` with `__` (for example `Runtime__Tools__ExposureMode`).

Tool exposure is configured with `Runtime:Tools:ExposureMode`:

- `Always` keeps all tools visible to the agent when they are available in the
  current tenant/module scope. Authorization is still checked immediately
  before invocation and a denied call returns a normal tool-result message.
- `PermittedOnly` includes only tools the requesting user can execute. The
  same rule applies to delegated agents, so an agent that is not executable by
  the requester is absent from the model metadata.

`AddLariAgentExecutionRuntime` defaults to `PermittedOnly` when the key is absent, and the reference API host sets it explicitly in
`Lari/Lari.AI.Api/appsettings.json`. Only a host that builds `RuntimeContextOptions` itself gets the record default `Always`
(`RuntimeContextOptions.ToolExposureMode`). With `PermittedOnly` the system file tools are available to every agent without
listing them in its definition, but write and destructive tools are advertised only when the requesting user can execute them.

## System tools

`SystemTools` provides small utility operations. All are available to every caller except `get_environment_variable`.

| Tool | Risk | Approval | Description |
| --- | --- | --- | --- |
| `get_current_datetime` | ReadOnly | No | Local time, UTC time and the host time zone. |
| `get_system_information` | ReadOnly | No | User name, domain, machine name, OS version, processor count and .NET runtime description of the host process. Treat the output as host-identifying. |
| `get_environment_variable` | Privileged | Yes | Reads one environment variable of the host process. Only names in the allowlist (`SystemTools.DefaultEnvironmentVariableAllowlist`: `PATH`, `TZ`, `LANG`, `LC_ALL`, `TERM`, `OS`, `PROCESSOR_ARCHITECTURE`, `ASPNETCORE_ENVIRONMENT`, `DOTNET_ENVIRONMENT`) can be read, and a name containing a secret-like fragment (`KEY`, `SECRET`, `PASSWORD`, `PWD`, `TOKEN`, `CREDENTIAL`, `CONNECTIONSTRING`, `CONN_STRING`, `CERT`, `PRIVATE`, `AUTH`) is refused even if listed. |
| `get_random_number` | ReadOnly | No | Random integer from `min` (inclusive, default 0) to `max` (exclusive, default 100); `min` must be below `max`. |
| `generate_guid` | ReadOnly | No | A new GUID. |

Source: `Lari/Lari.AI.Runtime/Tools/BuiltIn/SystemTools.cs` (lines 22 to 97). See [Security](../security/index.md#sensitive-environment-variable-blocking).

## See also

- [Core: Tools, Hooks & Placeholders](../core/tools-hooks-placeholders.md) — the `ToolDescriptor`/`ToolInvocationContext` contracts these tools implement
- [DI Registration & Tool Discovery](di-and-tool-discovery.md) — how these tools get registered and merged with API/MCP tools
- [Security & Diagnostics](security-and-diagnostics.md) — `OutboundHttpPolicy`, the SSRF guard `fetch_url_content` relies on
