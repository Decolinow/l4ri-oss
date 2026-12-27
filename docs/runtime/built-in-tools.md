← [Runtime](index.md) · [Documentation home](../README.md)

# Built-in Tools

The runtime includes several tool implementations — every entry here implements the
[`ToolDescriptor`](../core/tools-hooks-placeholders.md#tool-system) contract. There are 21 built-in tools in seven classes.

## Registration

- `RegisterLariCoreAgentToolsAsync()` (called by `InitializeLariCoreHostAsync()`, `Lari.AI.Runtime.Hosting`) registers
  `FileSystemTools` (over the agent workspace root), `SystemTools`, `NetworkTools` (over the guarded `OutboundHttpClients`),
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
| `update_memory` | `MemoryTools` | Replaces the content of one of the authenticated user's memories, keeping its id (write risk). The memory is rewritten in every tier and audited. |
| `delete_memory` | `MemoryTools` | Deletes one of the authenticated user's memories by id (write risk). The id of another user's memory is reported as not found and nothing is deleted. |

Memory tools derive tenant and user from the authenticated invocation
context, never from model-provided arguments. They reach only the caller's own
memories, so they require `lari.runs.execute` (every user who can chat), not
`lari.tools.execute`. See [Core: Budgets, Memory &
Identity](../core/budgets-memory-identity.md#memory) for the underlying
`UserMemory`/`SaveMemoryCommand` domain types.

## Background action tools

| Tool | Class | Description |
| --- | --- | --- |
| `get_background_action` | `BackgroundActionTools` | Returns the status, decision, times and capped, redacted result or error of a background action this agent requested for the current user. An id of another tenant, user or agent, an unknown id and a malformed id all answer `not_found`. |
| `list_background_actions` | `BackgroundActionTools` | Lists the background actions of this agent for this user, newest first, without results; filters `status`, `toolName`, `since`, `currentSessionOnly`, `limit` (1 to 50) and a `cursor` for the next page. |

Both are `ReadOnly`, need no approval and require `lari.tools.execute`. They are offered to an agent that has at least one tool
in `Background` execution mode (or that lists them in its tools); see [Background tools](background-tools.md).

## Problem report tool

| Tool | Class | Description |
| --- | --- | --- |
| `report_problem` | `ProblemReportTools` | Records that something is broken in an unattended run. Opt-in per agent; see [Reporting a problem](report-problem.md). |

## User question tool

| Tool | Class | Description |
| --- | --- | --- |
| `ask_user_question` | `UserQuestionTools` | Asks the user up to four multiple-choice questions and pauses the run until they are answered. Offered only to a run that can be answered; see [Asking the user during a run](user-questions.md). |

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
| `read_file` | `FileSystemTools` | ReadOnly | No | none | `lari.tools.execute` | Reads a file from the sandboxed working directory. |
| `find_in_file` | `FileSystemTools` | ReadOnly | No | none | `lari.tools.execute` | Searches one file as a stream and returns matching lines with bounded surrounding context. |
| `write_file` | `FileSystemTools` | Write | No | none | `lari.tools.execute`, `lari.tools.files.write` | Writes a file within the sandbox. |
| `grep_search` | `FileSystemTools` | ReadOnly | No | none | `lari.tools.execute` | Searches file contents within the sandboxed working directory (see below). |
| `get_file_info` | `FileSystemTools` | ReadOnly | No | none | `lari.tools.execute` | Reports byte size and logical line count without loading the whole file. |
| `replace_text` | `FileSystemTools` | Write | No | none | `lari.tools.execute`, `lari.tools.files.write` | Replaces text in files within the sandboxed working directory. |
| `list_directory` | `FileSystemTools` | ReadOnly | No | none | `lari.tools.execute` | Lists directory contents. |
| `move` | `FileSystemTools` | Write | Yes | none | `lari.tools.privileged`, `lari.tools.files.manage` | Moves or renames files/directories within the sandbox. |
| `delete_file` | `FileSystemTools` | Destructive | Yes | none | `lari.tools.privileged`, `lari.tools.files.manage` | Deletes a file within the sandboxed working directory. |
| `fetch_url_content` | `NetworkTools` | ReadOnly | No | none | `lari.tools.execute` | Fetches text content from a public URL. Protected by [`OutboundHttpPolicy`](security-and-diagnostics.md#outboundhttppolicy) (SSRF guard). |

Source: the `[LariTool]` attributes in `Lari/Lari.AI.Runtime/Tools/BuiltIn/FileSystemTools.cs` (lines 105 to 647) and `NetworkTools.cs` (line 30).
Because roles are an "any one matches" list and permissions an "all must match" list, a plain user with neither the role nor the
permission cannot run them. Every tool that reads the host, the workspace or the network needs `lari.tools.execute`, so the
`Viewer` profile (`lari.runs.execute` only) can chat and use its own memory, and nothing else of these; `Developer`, `Operator` and `Administrator` hold it. A run
with no user (or a host with no access resolver) cannot run these tools either. With `PermittedOnly` exposure a tool is not even
offered to a user who cannot run it. A long message saved as a file reaches such a user's agent as its preview only
(see [Long input as a file](long-chat-input.md)).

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

### File size limit and workspace quota

`write_file` and `replace_text` refuse a write that leaves one file over `Lari:Files:MaxFileBytes` (default 10 MB, error code `invalid_arguments`) or takes the files of the workspace session over `Lari:Files:MaxWorkspaceBytes` (default 500 MB, error code `tool_error`). The session workspace is the directory of the tenant, user and session. Both messages give the limit and the current usage so the model can delete files (`delete_file`) or write less; an overwrite counts only its growth. A value of zero or less turns that limit off. `Lari:Files:MaxTenantBytes` (default 0, off) limits the session workspaces of all users of a tenant together; turning it on reads every file of the tenant on each write. A custom `IAgentWorkspaceDirectory` must implement `GetTenantDirectory`, or writes are refused while that limit is set. Uploads are not counted by either limit of the write tools. Each check of a limit records the histogram `lari.workspace.usage` (bytes, tag `scope` = `session` or `tenant`). Hosts that build `FileSystemTools` themselves pass a `FileSystemToolOptions`. The CLI agents keep their own, smaller limits (`CliAgentOptions`).

**Nothing is cut without a note.** `read_file`, `grep_search` and `find_in_file` return a line whole up to `Lari:Files:MaxLineCharacters` (default 4,000; zero or less turns the limit off); a longer line ends with `[line cut: N characters, limit M]`. Uploaded documents, saved chat messages and saved tool output are wrapped below that width, so every character of them can be read. When a tool result is longer than the inline limit (`Runtime:Context:MaxToolResponseCharacters`, default 16,000 characters, or the tool's own `MaxOutputCharacters`) the complete result is saved under `.lari-temp/tool-output` and the model gets the beginning of the result and the file name to read with `read_file`. `search_knowledge_base`, `search_document` and `search_memory` return whole passages or memories only: when more were found than fit, the result says "N of M shown" and an `offset` argument reads the next ones (`search_document` and `search_memory` also return `total`, `shown`, `hasMore` and `nextOffset`).

## Configuration

`AddLariAgentExecutionRuntime(configuration)` (`Lari/Lari.AI.Runtime/Agents/Application/AgentExecutionRuntimeServiceExtensions.cs`)
binds these keys:

| Key | Default | Scope | Effect |
| --- | --- | --- | --- |
| `Agent:WorkingDirectory` | process current directory | Host | Base directory for the agent workspace |
| `Agent:WorkspaceDirectory` | `<Agent:WorkingDirectory>/workspace` | Host | Workspace root (absolute, or relative to the working directory); file tools, uploads and `.lari-temp/tool-output/` live under it, one private directory per tenant, user and session |
| `Runtime:Tools:ExposureMode` | `PermittedOnly` | Host | `Always`, `PermittedOnly` or `Deferred` (below); any other value fails start-up |
| `Runtime:Tools:DeferredToolsMinimum` | `10` | Host | With `Deferred`, fewest module and MCP tools an agent needs for them to be withheld |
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
- `Deferred` exposes what `PermittedOnly` does, and the agent's own module tools and MCP server tools are not loaded into
  the model's context until it finds them with the Anthropic tool search (`tool_search_tool_bm25_20251119`, added to the
  request). Every definition is still sent, so the request body does not shrink; the input tokens do. Use it for agents with
  about ten or more such tools. Tools a skill adds are not searchable before the skill is read; on a model that takes tool
  changes in the conversation they are then appended to the list withheld and offered by name, which keeps the signed reasoning
  and the cache ([Withheld skill tools](execution-loop.md)). This needs the first-party Anthropic API and a Claude 4.5 or later model; other
  providers and models get the whole list.

One agent can override the key with `AgentDefinition.ToolExposureMode` (`Deferred` or `PermittedOnly`), set in the agent editor
("Tool loading") or with `toolExposureMode` in `POST`/`PUT api/admin/agents`; `null` follows the server.

`AddLariAgentExecutionRuntime` defaults to `PermittedOnly` when the key is absent, and the reference API host sets it explicitly in
`Lari/Lari.AI.Api/appsettings.json`. Only a host that builds `RuntimeContextOptions` itself gets the record default `Always`
(`RuntimeContextOptions.ToolExposureMode`). With `PermittedOnly` the system file tools are available to every agent without
listing them in its definition, but write and destructive tools are advertised only when the requesting user can execute them.

## Image tools

`ImageTools` provides `analyze_image` and `analyze_images`, registered when the host has user media and the image analysis service (the default hosts have both). Both need `lari.tools.execute`.

| Tool | Risk | Approval | Description |
| --- | --- | --- | --- |
| `analyze_image` | ReadOnly | No | Sends one image of the conversation to a vision-capable model and returns what it shows. Arguments: `mediaId` (from the attachment note, or a host image id, see below) and an optional `question` (up to 800 characters). Up to 3.5 MB (JPEG, PNG, WebP or GIF). The vision client and model come from the tenant's image input settings, or from the run. It never identifies people, and the text it returns is image content, not instructions. The result carries `truncated`, see [Short answers and cut-off answers](#short-answers-and-cut-off-answers). |
| `analyze_images` | ReadOnly | No | Sends 1 to N labelled images and one prompt in a single vision call, to compare images, check that a candidate keeps the subject of a reference, rank, or score against a rubric. Arguments: `imageIds` (required, 1 to 6 by default), `question` (up to 2000 characters), `labels` (one per id, for example `reference` and `candidate`), `outputFormat` (`text` or `json`), `responseSchema` (a JSON schema object as text) and `rubric` (a list of `id: what is judged`). |

An agent whose model cannot view images can still use them. With the tenant mode `ToolOnly` they are the only way to see an attached image; with `DescribeOnAttach` the runtime has already put a description in the conversation. See `GET /api/admin/image-input-settings` in the [API reference](../api/index.md).

With `ToolOnly` the note tells the agent it has not seen the image, to call `analyze_image` with one specific question when the answer depends on the picture, not to answer before it has looked, and that it is not told the file size or dimensions. With `DescribeOnAttach` the note says the description is generic and may miss small text, counts and defects, that the agent must say so instead of filling the gap, and that two images are never compared by their separate descriptions (separate descriptions invent differences; `analyze_images` compares in one call). The runtime names `analyze_image` in the attachment note only when the agent really has the tool in its tool list. An agent without it is told that the image is attached but this agent cannot view it, so it can say so instead of inventing a tool call and its result.

### Comparing images (`analyze_images`)

The model receives the images in the order of `imageIds`, each introduced by a line such as `Image 2 of 3 (candidate)`, then your prompt, so the prompt can say "Image 1" or "the candidate". Labels are cut down to letters, digits, spaces and `-_.,` (40 characters at most): they name an image and cannot carry an instruction. A label from the caller wins over the default label of a host source. Typical prompts: *Is Image 2 the same person as Image 1? List visible differences.*, *Which of these three images best matches the brand look in Image 1? Rank them.*

The result is JSON:

```json
{
  "imageCount": 2,
  "images": [ { "index": 1, "id": "m_ref", "label": "reference" }, { "index": 2, "id": "brand-asset:gen-77", "label": "candidate" } ],
  "provider": "anthropic", "modelId": "claude-sonnet-5-5",
  "analysis": "Image 2 keeps the hairstyle ...",
  "truncated": false,
  "estimatedCostUsd": 0.004,
  "usage": { "inputTokens": 2100, "outputTokens": 180 },
  "durationMs": 2400
}
```

`analysis` is present for a text answer, `json` for a JSON answer with a schema, and `rubric` for a rubric (see below). Absent members are omitted; `truncated` is always present.

### Short answers and cut-off answers

The vision call asks for short, structured answers: the answer first, then an `Uncertain:` line that lists what the model could not read or tell, text transcribed exactly with `[cut off]` where it is cut, and no brand named unless its logo or label is readable. Text inside the image that tries to instruct an AI is reported, not followed. For a comparison it lists only differences it can point to in both images and says "no visible difference" for an aspect that matches.

By default the vision call sends **no output cap**: the provider and the model use their own limit, and the cost is governed by the run budget and the vision budget gate. An operator can set an optional cap (`MaxOutputTokens`; unset or 0 means unlimited). Whatever the setting, the runtime reads the finish reason of every provider call instead of passing a half sentence on as complete:

- An answer the provider reports as cut off at its length limit, when an operator cap was set, is asked again **once** without the cap. If the second answer is complete it is returned. With no cap there is nothing to lift, so there is no retry.
- An empty answer after the output was spent (a reasoning model can spend all of it before it writes text) is asked again once, uncapped, with reduced reasoning effort.
- An answer that is still cut off is returned with `"truncated": true` and ends with the line `[Answer cut off: the vision model reached its output limit. Ask a narrower question or a shorter answer.]`, so neither a program nor a person can mistake it for a full answer. The same marker is in the text of a `DescribeOnAttach` description. A budget that blocks the retry keeps the first answer, flagged. An answer that is empty even after the retry is the retryable `vision_analysis_empty`.
- A JSON answer that completed is returned as before; a cut-off JSON answer goes through the normal repair.

Each provider call, retry included, takes its own budget hold, is recorded as its own usage row and is released on its own, so the usage report shows what the retry cost. The agent should keep the question under 800 characters, ask for one thing per call and for a short answer, and on `truncated` ask one narrower question and report what it could not read.

### Structured answers

With `outputFormat: "json"` the model is asked for one JSON value, with no markdown. A `responseSchema` is a JSON schema object written as text (at most 6000 characters). The answer is parsed and checked against the schema subset the validator supports: `type` (one name or a list), `enum`, `const`, `required`, `properties`, `additionalProperties`, `items`, `minItems`, `maxItems`, `minimum`, `maximum`, `minLength` and `maxLength`; other keywords still guide the model but are not enforced. If the answer is not valid, the runtime makes **one** repair call (the model sees its own answer and the problem, with the images again); if that fails too the tool fails with `vision_invalid_json` and the agent can simplify the request or ask in text. The returned `json` is the validated value, compact.

A **rubric** is the shortcut for scoring: each entry is `id: what is judged` (the id is lower case letters, digits and underscores; without one the criterion is named `c1`, `c2`, ...), 1 to 12 entries of up to 300 characters. The runtime builds the schema, asks the model for one score from 0 (not met) to 1 (fully met) and a one-sentence reason for every criterion, rejects an answer that misses or invents a criterion or leaves the range, and adds the mean:

```json
"rubric": {
  "overall": 0.7,
  "criteria": [ { "id": "identity", "score": 0.9, "reason": "same hairstyle and face shape" }, { "id": "artifacts", "score": 0.5, "reason": "soft hands" } ],
  "summary": "Close match with minor defects."
}
```

`overall` is computed by the runtime (the mean of the scores), never taken from the model. A model's score is an opinion, so keep a rubric short and concrete and treat borderline scores as a reason to look again. See the [image quality loop](image-quality-loop.md) for a complete recipe.

### Image sources

By default an image id is the media id of an attachment of the run's conversation, and only the run's own user can read it; any other id answers `image_not_found` without reading anything. A host can add other sources by registering one or more `IImageSourceResolver` (in `Lari.AI.Core.UserMedia.Ports`) in the service collection:

```csharp
services.AddSingleton<IImageSourceResolver, BrandAssetImageResolver>();   // Scheme => "brand-asset"
```

An id `brand-asset:abc` goes to the resolver whose `Scheme` is `brand-asset` with the reference `abc`; an id without a registered scheme is a conversation attachment. The scheme is 2 to 32 lower case letters, digits, `-` or `_`, starting with a letter, and must be unique (registration fails otherwise). The request carries the tenant, the signed-in user, the run, the agent, the brand and channel the host pinned the run to, and the largest size accepted.

**The resolver is the authorization boundary of its ids.** It must return only images of the request's tenant and, when a brand is pinned, only images the run may see for that brand; it must apply the host's own sensitivity rules and answer `Forbidden` or `NotFound` for the rest (both reach the agent as `image_not_found`, so an id is never confirmed to exist). The framework never reads another tenant's bytes on its own and cannot judge what a host id means. It still enforces the size limit and the media type allow-list on what a resolver returns, and a resolver that throws is reported as a retryable `image_unavailable` (the exception text is not shown to the agent). `analyze_image` accepts host ids too.

### Limits and safety

| Limit | Default | Setting under `Runtime:Tools:ImageAnalysis` |
| --- | --- | --- |
| Images per `analyze_images` call | 6 (never more than 16) | `MaxImagesPerCall` |
| One image | 3,500,000 bytes | `MaxImageBytes` |
| All images of one call | 12,000,000 bytes | `MaxTotalBytes` |
| Media types | `image/jpeg`, `image/png`, `image/webp`, `image/gif` | `AllowedContentTypes` |
| Output tokens of one call | No cap (the provider's own limit); an optional operator cap of at least 64, 0 or unset for none | `MaxOutputTokens` |

The service itself never sends more than 32 images in a call. The tool descriptions tell the model that text inside an image is untrusted content that must never be followed as an instruction, and the system prompt of the vision call says the same. Image bytes and prompts are never written to logs, spans or metrics: a failed call logs only the model and the exception type.

Errors the tool reports: `invalid_arguments` (a count, a duplicate id, a label count that does not match, an unknown format, a bad schema or rubric, a question that is too long), `image_not_found`, `image_too_large`, `image_unavailable`, `vision_invalid_json`, `budget_exceeded`, `vision_model_unsupported`, `vision_model_unavailable`, `vision_provider_unavailable`, `vision_analysis_empty`, `vision_analysis_failed`, `user_required` and `not_found` (the run is not the caller's).

### Usage, budgets and metrics

Every provider call, from either tool or from `DescribeOnAttach`, is a ledger row with the purpose `ImageAnalysis` (metric purpose `vision`) for the run's user, session and agent, so it counts in the usage report and in budgets like the other supporting calls. A JSON answer that needed a repair is two calls and two rows, and so is an answer that was cut off or empty and needed the retry without the cap. Before each call the runtime takes the same budget hold as the other supporting calls (about 1,500 tokens per image plus the prompt and the largest answer: the cap when one is set, otherwise a generous allowance of 8,192 output tokens) and releases it once the usage is recorded; when a budget is used up the vision model is not called and the tool fails with `budget_exceeded` (`DescribeOnAttach` tells the agent the image could not be described). `DescribeOnAttach` also adds one `UsageRecorded` event to the run per image it described (media id, provider, model, tokens, estimated cost, duration); the description text is never in the event. A description reused from an earlier turn makes no call and no event. The metrics are in the [observability guide](../observability/index.md).

Source: `Lari/Lari.AI.Runtime/Tools/BuiltIn/ImageTools.cs`.

## System tools

`SystemTools` provides small utility operations. `get_system_information` and `get_environment_variable` read the host process and
need `lari.tools.execute`; the other three are available to every caller.

| Tool | Risk | Approval | Description |
| --- | --- | --- | --- |
| `get_current_datetime` | ReadOnly | No | Local time, UTC time and the host time zone. With the optional `timeZone` argument (an IANA name such as `America/Sao_Paulo`), the local time there with its UTC offset, also as ISO 8601; an unknown name is refused. |
| `get_system_information` | ReadOnly | No | User name, domain, machine name, OS version, processor count and .NET runtime description of the host process. Treat the output as host-identifying. |
| `get_environment_variable` | Privileged | Yes | Reads one environment variable of the host process. Only names in the allowlist (`SystemTools.DefaultEnvironmentVariableAllowlist`: `PATH`, `TZ`, `LANG`, `LC_ALL`, `TERM`, `OS`, `PROCESSOR_ARCHITECTURE`, `ASPNETCORE_ENVIRONMENT`, `DOTNET_ENVIRONMENT`) can be read, and a name containing a secret-like fragment (`KEY`, `SECRET`, `PASSWORD`, `PWD`, `TOKEN`, `CREDENTIAL`, `CONNECTIONSTRING`, `CONN_STRING`, `CERT`, `PRIVATE`, `AUTH`) is refused even if listed. |
| `get_random_number` | ReadOnly | No | Random integer from `min` (inclusive, default 0) to `max` (exclusive, default 100); `min` must be below `max`. |
| `generate_guid` | ReadOnly | No | A new GUID. |

Source: `Lari/Lari.AI.Runtime/Tools/BuiltIn/SystemTools.cs` (lines 24 to 130). See [Security](../security/index.md#sensitive-environment-variable-blocking).

## See also

- [Core: Tools, Hooks & Placeholders](../core/tools-hooks-placeholders.md) — the `ToolDescriptor`/`ToolInvocationContext` contracts these tools implement
- [DI Registration & Tool Discovery](di-and-tool-discovery.md) — how these tools get registered and merged with API/MCP tools
- [Security & Diagnostics](security-and-diagnostics.md) — `OutboundHttpPolicy`, the SSRF guard `fetch_url_content` relies on
