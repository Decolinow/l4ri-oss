← [Documentation home](README.md)

# Upgrade notes

What to check when you move to a newer version. The [changelog](../CHANGELOG.md) lists every change of a release.

## Before the first retention sweep

Conversations, finished runs and run events older than 180 days are removed by default (pinned conversations are kept). Before the upgrade, count what the first sweep would remove on MongoDB. The script only reads and returns counts per tenant and totals, never content. Run it from the repository root against the application database:

```bash
kubectl -n default exec lari-mongodb-0 -c mongodb -- mongosh --quiet lari --eval "$(cat scripts/retention-preview.js)"
```

Adjust the namespace, pod and database name to your install; a MongoDB with authentication also needs its connection options. The script assumes no `Runs:Retention:Tenants` overrides; set `DAYS` in it if you use another `RetentionDays`. To keep the data, set `Runs:Retention:Enabled` to `false`, or a longer `RetentionDays`, before the new version starts. See [persistence](persistence/index.md).

## From 0.1.0-beta-02 to 0.1.0-beta-03

### Defaults

| Change | What to do |
| --- | --- |
| A run stops at 5 US dollars of cost, and a failed model call is repeated once. | Set `Runtime:Limits:MaxRunCostUsd` (`none` for no ceiling) and `Runtime:Limits:ModelCallRetries`. See [runtime limits](runtime/security-and-diagnostics.md#runtime-limits). |
| Tenant modules `amazon` without credentials, `google` and `google-media` no longer use the credentials of the host. | Give Bedrock tenants their own keys, or set `AllowHostCredentials`. See [host credentials and tenants](providers/index.md#host-credentials-and-tenants). |

### Permissions

The built-in `Developer`, `Operator` and `Administrator` profiles hold `lari.tools.execute`; `Viewer` does not. A run without a user holds no permission.

| Change | What to do |
| --- | --- |
| The built-in tools `read_file`, `grep_search`, `find_in_file`, `get_file_info`, `list_directory`, `fetch_url_content`, `get_system_information` and `get_environment_variable` require `lari.tools.execute`. | Give users who need them a profile with the permission. Runs started without a user can no longer call them. See [built-in tools](runtime/built-in-tools.md). |
| A managed API tool or MCP tool saved without `requiredPermissions` requires `lari.tools.execute`, including tools already stored with an empty list. | To leave a tool open to everyone who may run the agent, save it with `"requiredPermissions": []`. |
| The workspace tools of a CLI agent require `lari.tools.execute`; `workspace_write_file` and `workspace_run_command` also require `lari.tools.files.write`, which the built-in `Operator` profile does not hold. | Grant the permissions (running an allowlisted command needs both, whatever the command does). A custom tool gateway that wraps the runtime's gateway must forward `ICliWorkspaceAccess`, or the workspace tools are refused. See [typed workspace operations](runtime/cli-agents.md#typed-workspace-operations). |

### Identity and host composition

| Change | What to do |
| --- | --- |
| Self-registration is off for a new tenant, and for a further tenant that never saved settings. Tenants with saved settings keep them. | Turn registration on in the tenant settings where it was in use, or set `Authentication:SelfRegistrationByDefault=true` for the tenant created at bootstrap. |
| `AddLariWebApi` includes the personal access token and webhook controllers. | A host that composes it also calls `AddLariPersonalAccessTokens()` and `AddLariWebhooks(configuration)`, or it does not start when services are validated. |

### Runs, providers and distribution

| Change | What to do |
| --- | --- |
| `Runtime:Limits:MaxExecutionDuration` counts the time a run was active before each pause instead of starting again after each approval or answer. | Raise the limit when long runs with several approvals must keep completing. |
| An agent without `MaxOutputTokens` sends no output cap, and the Anthropic adapter without a configured `MaxOutputTokens` sends the model's maximum output. | Set `MaxOutputTokens` on the agent to keep a cap; answers and the worst-case cost can be larger. |
| The Amazon Bedrock `ProfileName` parameter can only be set in host configuration (`Modules:amazon:ProfileName`). A tenant value is ignored, and saving one answers `409`. | Have the operator set it, or give the tenant its own access key or Bedrock API key. |
| The MuseTalk client accepts frame rates from 15 to 30 only. | Set `FramesPerSecond` inside that range. |
| A tenant whose chosen vector store has no registered factory or lacks settings is no longer served by the host default store; searches and ingestions fail with `provider_not_configured`. | Register the store and complete its module settings. |
| A remote retrieval worker refuses collections that do not belong to the tenant of the request, and `RetrievalInvocationHandler` takes new dependencies. | Register `RetrievalControlPlaneQueryHandler` on the control plane, update the [worker setup](distribution/index.md#worker-setup), and upgrade the control plane and workers together. |

### Outbound HTTP

| Change | What to do |
| --- | --- |
| API tools and `fetch_url_content` refuse private and internal addresses also in a host that registered its own `HttpClient` first, where the check used to be bypassed. | List the internal hosts your API tools call in `Lari:Runtime:OutboundHttp:AllowedPrivateHosts`. See [internal targets of API tools](security/index.md#internal-targets-of-api-tools). |
| `NetworkTools` and `ManagedToolInvoker` take `OutboundHttpClients` instead of `HttpClient`, and `AddLariCoreToolingServices` no longer registers `HttpClient`. | Change code that constructs these types, and register your own `HttpClient` if you resolved the one the framework added. |

### Conversation context and prompt cache

| Change | What to do |
| --- | --- |
| `Runtime:Context:MaxInputTokens` defaults to `0` (the context length of the run's model, was 12,000), and `MaxHistoryTokens` and `MaxHistoryMessages` default to `0` (no cap, were 6,000 and 50). Runs send more history, so they can cost more. | Set the three keys to keep a smaller context. See [context window options](runtime/security-and-diagnostics.md#context-window-options). |
| Older turns of a long conversation are summarized by a model call that is billed and checked by budgets. | Set `Runtime:Context:SummarizeHistory` to `false` to turn it off. See [long conversations](runtime/execution-loop.md#long-conversations). |
| Anthropic prompt caching is on by default. A cache write costs more than regular input. | Set the module parameter `PromptCaching` to `false` to turn it off. See [prompt caching](providers/index.md#prompt-caching). |
| Attached images are sent to a model that can view them. | See [chat image attachments](runtime/chat-image-attachments.md) for the limits. |

### Retrieval

| Change | What to do |
| --- | --- |
| The built-in `DefaultAgent` no longer searches every collection of the tenant. It uses only the collections assigned to it, like every other agent, and it starts with none, also in an existing installation. | **Assign collections to `DefaultAgent`** in each tenant that should answer from them: Administration, Agents, `DefaultAgent`, Knowledge and memory, or `knowledgeBases` in `PUT /api/admin/agents/{agentId}`. Until then it finds nothing in the knowledge base; specialists it delegates to are not affected. See [knowledge-base enforcement](runtime/default-agent-orchestration.md#knowledge-base-enforcement). |
| A tenant with both `qdrant` and `in-memory-vector` enabled and no chosen vector store now uses Qdrant (it used the in-memory store when that module was registered first). | Re-index the documents that were indexed while the in-memory store served the tenant. To keep the in-memory store, choose it as the active vector store. |
| The `embeddingModel` stored on a collection is sent to the provider for ingestion and search. It used to be informational. | A collection whose value differs from the module's model must be re-indexed into a new collection. |
| Document ingestion and search tell embedding models whether a text is a document or a query (`EmbeddingTask`), the embedded text of a chunk carries its section path, and a split Markdown table repeats its header row in each chunk. | Re-ingest Gemini collections into a new collection once, so documents and queries are embedded the same way; see [reindexing](rag/index.md#reindexing-after-the-embedded-text-changed). |
| `IRagDocumentPreviewService.ConsumePreviewAsync` returns a `RagPreviewContent` (text and page spans) instead of a string, and `RagDocumentPreviewCacheEntry` gains an optional `PageSpans`. | Update a custom preview service or cache; an upload after a preview now keeps its page numbers and is indexed whole. |

### Source downloads

| Change | What to do |
| --- | --- |
| The upload and import routes now keep the original file of each document in the `rag-sources` storage usage. | Plan for the storage: one object per file, up to 25 MB per upload and the tenant's `maxFileSizeMb` per imported file. Bind the usage to another provider with `Modules:storage:Bindings:rag-sources` when the default should not hold it, and include it in backups. With more than one replica, the provider (or the local folder) must be shared by all of them. A host that calls `AddLariStorage()` and a storage provider needs no code change. |
| Documents ingested before this version have no stored file and cannot be downloaded. | Upload a document again to make it downloadable (an upload of the same content asks to replace it). |
| Downloads are off for every tenant, and every existing document follows the tenant. | To allow them, turn on **Allow downloading source documents** in the RAG screen, after marking the documents that must stay reference only. |
| New persistence: MongoDB collections `rag_source_settings` and `rag_reference_only_documents`, PostgreSQL tables `lari_rag_source_settings` and `lari_rag_reference_only_documents`. | Nothing: they are created on first use. The database user needs the right to create them. |
| `RagSource`, the type of `ChatMessage.ragSources` in `@lari/web`, is now `{ documentId, title }`. | Change code that reads `fileName`, `score` or `contentSnippet`; the server never filled them. |

See [downloading source documents](rag/index.md#downloading-source-documents).

### Behavior that clients and operators may notice

- `POST /api/lari/runs` on a conversation that is still answering (or waiting for an approval) answers `409` with the code `conversation_busy` and the `runId`. A client that sends a second message without waiting must handle it.
- Saving a `stdio` MCP server whose command is not in `Integrations:Mcp:AllowedCommands` answers `400`.
- A native agent run publishes `CitationsRecorded` after a knowledge base search, as an external CLI attempt already did. Code that switches over run event types sees it in more runs.
- A currency budget also refuses a model call whose estimated cost (the input plus the whole output cap) does not fit what is left. See [pre-flight check and holds](core/billing-and-pricing.md#pre-flight-check-and-holds-a-budget-can-block-before-it-is-breached).
- A run can wait in the new state `WaitingForInput` and publish `UserQuestionAsked` and `UserQuestionAnswered`, when the client sets `allowsUserQuestions` and the agent has `ask_user_question` (the default agent lists it). Code that switches over run states or event types must accept the new values. See [asking the user](runtime/user-questions.md).
- Rejecting the approval of a delegated specialist completes the root run with a message that says so, and the approval routes accept the root run id.
- A provider's request that is longer than the context window is reported as `ContextLimitExceeded`; rate limits and quotas that mention tokens are no longer treated as an overflow.
- A model that reaches its output limit before writing any text fails the run with `output_limit_reached`.
- `POST /api/lari/runs` refuses a `fileId` already used in another conversation with the code `file_not_available`.
- A custom `IRunStore` or store decorator that records approvals with statements should override or forward `TryRecordToolCallDecisionAsync`. See [approval statements](runtime/tool-approval-attestation.md#custom-stores).
