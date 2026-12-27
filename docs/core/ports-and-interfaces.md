← [Core](index.md) · [Documentation home](../README.md)

# Ports & Store Interfaces

Core ports define the contracts adapters implement and the runtime consumes.
This guide summarizes the principal contracts by capability; the interface
source is authoritative for the complete, current signatures. See each linked
page for the domain types these interfaces operate on.

## Execution

### `IAgentRuntime`

The main entry point for executing agents. Implemented by
[`InMemoryAgentRuntime`](../runtime/execution-loop.md).

```csharp
public interface IAgentRuntime
{
    IAsyncEnumerable<AgentRunEvent> RunAsync(
        AgentRunRequest request,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<AgentRunEvent> ResumeAsync(
        AgentRunId runId,
        string tenantId,
        CancellationToken cancellationToken = default);

    Task ApproveToolAsync(AgentRunId runId, string tenantId,
        string toolCallId, string? decidedBy = null,
        CancellationToken cancellationToken = default);

    Task RejectToolAsync(AgentRunId runId, string tenantId, string toolCallId,
        string? reason = null, string? decidedBy = null,
        CancellationToken cancellationToken = default);

    // Answering ask_user_question; the defaults throw NotSupportedException
    // (Supersede returns false).
    Task AnswerUserQuestionAsync(AgentRunId runId, string tenantId, string toolCallId,
        IReadOnlyList<UserQuestionAnswer> answers,
        CancellationToken cancellationToken = default);
    Task DismissUserQuestionAsync(AgentRunId runId, string tenantId, string toolCallId,
        CancellationToken cancellationToken = default);
    Task ExpireUserQuestionAsync(AgentRunId runId, string tenantId, string toolCallId,
        CancellationToken cancellationToken = default);
    Task<bool> SupersedeUserQuestionAsync(AgentRunId runId, string tenantId,
        CancellationToken cancellationToken = default);

    Task CancelWaitingRunAsync(AgentRunId runId, string tenantId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            "This agent runtime cannot cancel a run that is waiting for approval.");
}
```

### `IAgentRegistry` / `IMutableAgentRegistry`

```csharp
public interface IAgentRegistry
{
    ValueTask<AgentDefinition?> GetAsync(AgentId agentId, string tenantId,
        AgentVersionId? versionId = null,
        CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<AgentDefinition>> ListAsync(string tenantId,
        CancellationToken cancellationToken = default);
}

public interface IMutableAgentRegistry : IAgentRegistry
{
    ValueTask RegisterAsync(AgentDefinition agent, CancellationToken ct = default);
    ValueTask<bool> DeleteAsync(AgentId agentId, string tenantId,
        CancellationToken ct = default);
}
```

### `IAgentOverrideStore`

Per-tenant customizations of host-defined (system-shared) agents, one `AgentOverride` per tenant and agent: a field-level patch (field name to the JSON of the changed value), a revision, who saved it and when. Every call is tenant-scoped. `AgentOverlayRegistry` merges it into the registry at read time; see [host-defined agents and tenant overrides](agents-and-runs.md#host-defined-agents-and-tenant-overrides). Adapters: in memory (`InMemoryAgentOverrideStore`), MongoDB (collection `agent_overrides`, unique index on the normalized tenant and the agent) and PostgreSQL (`lari_agent_overrides`, keyed by the normalized tenant and the agent id). The shared contract suite is `AgentOverrideStoreContractTests`.

### `IToolRegistry` / `IToolInvoker`

```csharp
public interface IToolRegistry
{
    ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(
        ToolQuery query, CancellationToken ct = default);
    ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(
        ToolQuery query, string tenantId, CancellationToken ct = default);
    ValueTask<ToolDescriptor?> GetDescriptorAsync(string name,
        CancellationToken ct = default);
    ValueTask<ToolDescriptor?> GetDescriptorAsync(
        string name, string tenantId, CancellationToken ct = default);
}

public interface IToolInvoker
{
    ValueTask<ToolInvocationResult> InvokeAsync(
        ToolInvocationContext context, CancellationToken ct = default);
}
```

Implemented by the [composite tool pipeline](../runtime/di-and-tool-discovery.md#composite-tool-pipeline).

`ToolDescriptor.Annotation` optionally supplies a plain-language activity label for chat clients. It is separate from the model-facing `Description` and supports `${parameterName}` placeholders, such as `Reading file ${filePath}`. Reflection tools can declare the same value with `[LariTool(Annotation = "Reading file ${filePath}")]`; the runtime attaches it to tool-call events.

Every kind of tool can carry one:

- **Built-in and reflection tools:** `[LariTool(Annotation = ...)]`. Every `[LariTool]` method in `Lari.AI.Runtime` must declare one; a test in `Lari.AI.Runtime.Tests` fails when a new built-in tool does not.
- **Managed API tools and managed MCP tools:** the optional `Annotation` of `ApiToolRecord` and `ManagedMcpTool` (admin field "Activity label"), copied into the descriptor by `ManagedToolRegistry.ToDescriptor`. It is `null` unless an administrator sets it (no text is invented), and a stored record without it loads as `null`. An MCP tool keeps its label when the server is discovered again. See [Tools, hooks and placeholders](tools-hooks-placeholders.md#activity-annotation).
- **CLI workspace tools** (`read_file`, `list_dir`, `write_file`, `run_command` through the workspace gateway) and the **delegation tool** (`Delegating to ${agent}`) set it in code.

When a tool has none, or the template renders to nothing, the chat shows `Using <humanized tool name>`.

### `IChatSessionStore` / `IChatMessageStore`

```csharp
public interface IChatSessionStore
{
    ValueTask<ChatSession?> GetAsync(Guid sessionId, string tenantId,
        CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<ChatSession>> ListAsync(string tenantId,
        string? userId = null, DateTimeOffset? since = null,
        DateTimeOffset? until = null, int limit = 100, int offset = 0,
        CancellationToken cancellationToken = default);
    ValueTask UpsertAsync(ChatSession session,
        CancellationToken cancellationToken = default);
    ValueTask DeleteAsync(Guid sessionId, string tenantId,
        CancellationToken cancellationToken = default);
    ValueTask<ChatSession?> IncrementUsageAsync(Guid sessionId, string tenantId,
        string provider, string modelId, TokenUsage usageDelta, decimal costDelta,
        string? currency, CancellationToken cancellationToken = default);
}

public interface IChatMessageStore
{
    ValueTask<IReadOnlyList<ChatMessageRecord>> GetHistoryAsync(
        Guid sessionId, string tenantId, int limit = 50, CancellationToken ct = default);
    ValueTask AddAsync(ChatMessageRecord message, CancellationToken ct = default);
}
```

### `IRunStore`

```csharp
public interface IRunStore
{
    ValueTask CreateAsync(AgentRun run, CancellationToken ct = default);
    ValueTask<AgentRun?> GetAsync(AgentRunId runId, string tenantId,
        CancellationToken ct = default);
    ValueTask<RunSearchPage> SearchAsync(RunSearchQuery query,
        CancellationToken ct = default);
    ValueTask<RunFilterChoices> GetFilterChoicesAsync(RunFilterChoicesQuery query,
        CancellationToken ct = default);
    ValueTask<IReadOnlyDictionary<Guid, int>> CountChildRunsAsync(string tenantId,
        IReadOnlyCollection<AgentRunId> parentRunIds, CancellationToken ct = default);
    ValueTask AppendStepAsync(RunStep step, CancellationToken ct = default);
    ValueTask CompleteAsync(RunCompletion completion, CancellationToken ct = default);
    ValueTask UpdateStateAsync(AgentRunId runId, AgentRunState state,
        CancellationToken ct = default, AgentRunState? expectedFrom = null);
    ValueTask SetExecutionConfigurationAsync(AgentRunId runId,
        AgentRunExecutionMode executionMode, string? resolvedChatClientName,
        string? resolvedModelId, CancellationToken ct = default);
    ValueTask SetToolCallCheckpointAsync(AgentRunId runId,
        ToolCallCheckpoint? checkpoint, CancellationToken ct = default);
    ValueTask RecordHeartbeatAsync(AgentRunId runId,
        DateTimeOffset heartbeatAt, CancellationToken ct = default);
    ValueTask<bool> TryDecideToolCallAsync(AgentRunId runId, string tenantId,
        string toolCallId, bool approved, string? reason = null,
        CancellationToken ct = default);
    ValueTask<IReadOnlyList<AgentRun>> ListStaleByStateAsync(
        AgentRunState state, DateTimeOffset heartbeatBefore,
        AgentRunId? afterRunId, int limit, CancellationToken ct = default);

    // Run fencing (default interface members: record or complete unconditionally, return true).
    ValueTask<bool> TryRecordHeartbeatAsync(AgentRunId runId,
        DateTimeOffset heartbeatAt, long fencingToken, CancellationToken ct = default);
    ValueTask<bool> TryCompleteAsync(RunCompletion completion, CancellationToken ct = default);
}
```

`TryRecordHeartbeatAsync` records the heartbeat and raises `AgentRun.FencingToken` to the worker's token, and
`TryCompleteAsync` ends the run with `RunCompletion.FencingToken`; both return `false` and change nothing when the store
already holds a higher token (the worker was replaced). Token `0` is never refused. A decorator must override both and
forward them. See [Run fencing](../runtime/execution-loop.md#run-fencing).

`ListStaleByStateAsync` is an internal reconciliation query across tenants. It
requires a heartbeat cutoff and bounded cursor page; it is not a tenant-scoped
run-list endpoint.

`SearchAsync` is the user-facing and administrator history query (it replaced `ListByOwnerAsync`): a
tenant-scoped `RunSearchQuery` with optional AND-combined filters (owner, agent id, stored agent name,
states, period, text over the 200-character `InputPreview`, session, provider, model, delegated children
included by default), three sorts and keyset paging. `GetFilterChoicesAsync` groups the agents and
owners of a window for the filter controls and `CountChildRunsAsync` counts the direct children of a
page of runs in one query. All three are required members. See
[Run history search](../persistence/index.md#run-history-search-irunstoresearchasync).

### `IRunEventBus`

```csharp
public interface IRunEventBus
{
    ValueTask PublishAsync(AgentRunEvent runEvent, CancellationToken ct = default);
    IAsyncEnumerable<AgentRunEvent> SubscribeAsync(
        AgentRunId runId, long? afterSequence = null,
        CancellationToken ct = default);
    ValueTask<long> GetLastSequenceAsync(
        AgentRunId runId, CancellationToken ct = default);

    // Run fencing (default interface members: publish unconditionally, return true).
    ValueTask<bool> TryPublishAsync(AgentRunEvent runEvent, long fencingToken,
        CancellationToken ct = default);
    ValueTask<bool> TryFenceAsync(AgentRunId runId, long fencingToken,
        CancellationToken ct = default);
}
```

`TryPublishAsync` publishes on behalf of the worker that holds the run's lease under `fencingToken` and returns
`false`, publishing nothing, when the bus has already accepted a higher token for the run; `TryFenceAsync` records the
token without publishing. Token `0` is unfenced and never refused. See [Run fencing](../runtime/execution-loop.md#run-fencing).
A decorator must override both and forward them.

### `IAgentRunEventStore`

```csharp
public interface IAgentRunEventStore
{
    ValueTask AppendAsync(AgentRunEvent runEvent,
        CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<AgentRunEvent>> GetByRunAsync(
        AgentRunId rootRunId, long afterSequence = 0,
        CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<AgentRunEvent>> GetBySessionAsync(
        string sessionId, int limit = 5_000,
        CancellationToken cancellationToken = default);
}
```

The block shows the core members. `AppendBatchAsync` writes several events in one round trip (the default appends one by
one; the shipped stores override it); the interface also has defaulted members for the newest events of a session, the last
sequence of a run and for deletion.

The event store is the durable archive for historical trace and session reload.
`IRunEventBus` is the bounded live/tail transport; it is not a substitute for
the archive after its retention window evicts events.

Reads carry the tenant: `GetByRunAsync(tenantId, runId, afterSequence)` here and `IRunCheckpointStore.GetAsync(tenantId, runId)` return nothing of another tenant, nor anything stored without a tenant (a run resumed after an upgrade still keeps the sequence of its old checkpoint). Both are default members that filter the unscoped read; the PostgreSQL and MongoDB stores filter in the query.

### `IRunCheckpointStore` / `IRunStepIdempotencyStore` / `IRunCancellationStore`

```csharp
public interface IRunCheckpointStore
{
    ValueTask UpsertAsync(AgentRunCheckpoint checkpoint, CancellationToken ct = default);
    ValueTask<AgentRunCheckpoint?> GetAsync(AgentRunId runId, CancellationToken ct = default);

    // Run fencing (default interface member: write unconditionally, return true).
    ValueTask<bool> TryUpsertAsync(AgentRunCheckpoint checkpoint, CancellationToken ct = default);
}

public interface IRunStepIdempotencyStore
{
    ValueTask<bool> TryBeginAsync(AgentRunId runId, string stepType, string stepKey, CancellationToken ct = default);
    ValueTask CompleteAsync(AgentRunId runId, string stepType, string stepKey, string response, bool isError, CancellationToken ct = default);
    ValueTask<int> RemoveExpiredAsync(DateTimeOffset completedBefore, CancellationToken ct = default);
    ValueTask<RunStepIdempotencyRecord?> GetAsync(AgentRunId runId, string stepType, string stepKey, CancellationToken ct = default);
}

public interface IRunCancellationStore
{
    ValueTask RequestCancellationAsync(AgentRunId runId, CancellationToken ct = default);
    ValueTask<bool> IsCancellationRequestedAsync(AgentRunId runId, CancellationToken ct = default);
    ValueTask ClearAsync(AgentRunId runId, CancellationToken ct = default);
}
```

Completing a step that was never begun is a no-op in every store (nothing is created, and a later `TryBeginAsync` still wins). `CompleteAsync` receives the bounded result text (the pipeline stores what the first caller saw, never the raw output), so a
row stays small. Rows are kept until `RemoveExpiredAsync(completedBefore)` deletes completed rows older than the cutoff; a
begun, uncompleted row is never deleted, because that would let a running step start twice. The optional `RunStepStoreCleanupService` calls
`RemoveExpiredAsync` on a schedule: set `Runs:StepStore:CleanupEnabled=true` (off by default), with `Runs:StepStore:RetentionDays`
(default 7) and `Runs:StepStore:CleanupIntervalMinutes` (default 60). A host that prefers its own job keeps calling it itself.

The cancellation store decouples the client's cancel request from the
in-process `CancellationToken` because the API instance receiving the
request may differ from the instance processing the run — see [run
cancellation](../runtime/execution-loop.md#run-cancellation).

### `IRunArtifactStore`

```csharp
public interface IRunArtifactStore
{
    ValueTask AddRangeAsync(IReadOnlyList<RunArtifactRecord> records, CancellationToken ct = default);
    ValueTask<IReadOnlyList<RunArtifactRecord>> ListByRunAsync(string tenantId, AgentRunId runId, CancellationToken ct = default);
    ValueTask<RunArtifactRecord?> GetAsync(string tenantId, AgentRunId runId, string fileId, CancellationToken ct = default);
    ValueTask<int> RemoveCreatedBeforeAsync(DateTimeOffset createdBefore, CancellationToken ct = default);
}
```

A `RunArtifactRecord` is the metadata and access record of one file a CLI run kept as an artifact: tenant, run, file id, name, workspace path, size, SHA-256, owner user, session and creation time. The runtime writes it when an attempt completes successfully, and the artifact routes read the file back only through a record of the requested run, so a file id that was not recorded for the run is unknown. Every read is scoped by tenant; adding a record that already exists is harmless. The port holds no content and no storage provider reference: the bytes live in the host's file store. The in-memory implementation is the default; MongoDB (`run_artifacts`) and PostgreSQL (`lari_run_artifacts`) have durable ones, and there is no Redis adapter. See [CLI agents, Artifacts](../runtime/cli-agents.md#artifacts).

## Budgets, pricing, and memory

### `IBudgetService` / `IPricingService`

```csharp
public interface IBudgetService
{
    Task<BudgetStatus> GetStatusAsync(string tenantId,
        string? userId = null, string? agentId = null, CancellationToken ct = default);
    Task<IReadOnlyList<BudgetStatus>> GetStatusesAsync(string tenantId, CancellationToken ct = default);
    // Default interface member: lowest remaining token and USD room for the caller (CLI CapFromBudget).
    ValueTask<BudgetHeadroom> GetHeadroomAsync(string tenantId, string? userId, string? agentId,
        CancellationToken ct = default);
    Task ValidateAccessAsync(string tenantId,
        string? userId = null, string? agentId = null, CancellationToken ct = default);
    ValueTask ValidateConversationUsageAsync(string tenantId, string? userId, string? agentId,
        int conversationTokens, CancellationToken ct = default);
    ValueTask ValidateEmbeddingUsageAsync(string tenantId, string? userId, string? agentId,
        int embeddingTokens, CancellationToken ct = default);
    ValueTask<BudgetReservation> ReserveTokensAsync(string tenantId, string? userId, string? agentId,
        long estimatedTokens, CancellationToken ct = default);
    ValueTask ReleaseReservationAsync(BudgetReservation reservation, CancellationToken ct = default);
    ValueTask<GenerationBudgetReservation> ReserveGenerationCostAsync(string tenantId, string? userId,
        string? agentId, decimal projectedCost, string currency, CancellationToken ct = default);
    ValueTask ReleaseGenerationReservationAsync(GenerationBudgetReservation reservation,
        CancellationToken ct = default);
    ValueTask ValidateGenerationUsageAsync(string tenantId, string? userId, string? agentId,
        decimal projectedCost, CancellationToken ct = default);
}

public interface IPricingService
{
    Task<ModelPricing?> GetPricingAsync(string provider, string modelId,
        CancellationToken ct = default);
}
```

The behavior of each method, the other billing ports (`IBudgetProgressService`, `IGenerationUsageStore`,
`IEmbeddingUsageStore`, `IEmbeddingPricingService`, ...) and their default implementations are in
[Billing and pricing](billing-and-pricing.md).

### `ICostCalculator`

```csharp
public interface ICostCalculator
{
    decimal Calculate(TokenUsage usage, ModelPricing pricing);
}
```

### `IMemoryService`

```csharp
public interface IMemoryService
{
    Task<UserMemory> SaveAsync(string tenantId, string userId,
        SaveMemoryCommand command, CancellationToken ct = default);
    Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        string tenantId, string userId, string query,
        string? sessionId = null, int limit = 5, CancellationToken ct = default);
    Task<bool> DeleteAsync(
        string tenantId, string userId, string memoryId,
        CancellationToken ct = default);
    Task<IReadOnlyList<MemoryAuditEntry>> ListByUserAsync(
        string tenantId, string userId, int limit = 200,
        CancellationToken ct = default);
    Task<int> DeleteAllForUserAsync(
        string tenantId, string userId, CancellationToken ct = default);
}
```

`SaveAsync` and `SearchAsync` also take an optional `AgentId? agentId` before the cancellation token (the agent whose
memory policy applies). `ListByUserAsync` and `DeleteAllForUserAsync` serve the `/api/lari/memories` routes.

See [Budgets, Memory & Identity](budgets-memory-identity.md) for the domain
types these operate on.

## RAG and vector storage

### `IRagService`

```csharp
public interface IRagService
{
    Task IngestAsync(string collectionName, IEnumerable<RagDocument> documents,
        CancellationToken ct = default);
    Task<IReadOnlyList<RagQueryResult>> SearchAsync(string collectionName,
        string query, int limit = 5, CancellationToken ct = default);
    Task<IReadOnlyList<RagQueryResult>> SearchAsync(string collectionName,
        string query, IDictionary<string, object> filter,
        int limit = 5, CancellationToken ct = default);
}
```

### `IVectorStore`

```csharp
public interface IVectorStore
{
    Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records,
        CancellationToken ct = default);
    Task<IReadOnlyList<VectorSearchResult>> SearchAsync(string collectionName,
        VectorSearchParams searchParams, CancellationToken ct = default);
    Task DeleteAsync(string collectionName, string id,
        CancellationToken ct = default);
    Task DeleteByFilterAsync(string collectionName,
        IDictionary<string, object> filter, CancellationToken ct = default);
    Task CreateCollectionAsync(string collectionName, int dimensions,
        VectorDistance distance = VectorDistance.Cosine,
        CancellationToken ct = default);
    Task DeleteCollectionAsync(string collectionName,
        CancellationToken ct = default);
}
```

`DeleteByFilterAsync` deletes every point whose payload matches all conditions (AND); the RAG service uses it to remove all chunks of a
document with one call. An empty filter throws `ArgumentException` (it would empty the collection) and an unknown collection is a no-op.
Implementers outside this repository must add the method; there is no default body. `CreateCollectionAsync` is idempotent only for
identical dimension and distance.

### `IMemoryBackend.ExistsAsync`

```csharp
Task<bool?> ExistsAsync(string tenantId, string userId, string memoryId, CancellationToken ct = default)
    => Task.FromResult<bool?>(null);
```

Default member (additive, other implementers compile unchanged). `true` when the backend holds the memory for that owner, `false` when it does not,
`null` when it cannot tell. `CompositeMemoryService` calls it before writing a memory saved with an idempotency key, so that a failed retry
compensates only the backends where the attempt created the memory. All backends of this repository implement it (in-memory and PostgreSQL
full-text, MongoDB full-text, vector, Neo4j) and `MemoryBackendContractTests` pins it.

### `IExpirableMemoryBackend`

```csharp
public interface IExpirableMemoryBackend
{
    Task<IReadOnlyList<ExpiredMemoryRef>> ListExpiredAsync(string tenantId,
        DateTimeOffset olderThan, int limit, CancellationToken ct = default);
}

public sealed record ExpiredMemoryRef(string TenantId, string UserId, string MemoryId);
```

Optional port of an `IMemoryBackend` that can list its own memories created before a cutoff (oldest first). The retention sweep uses it besides the
audit trail. The PostgreSQL full-text backend implements it; `ExpiredMemoryRef` identifies the memory to delete through `IMemoryService.DeleteAsync`.

### `IKeywordRetrievalBackend`

```csharp
public interface IKeywordRetrievalBackend
{
    bool IsDurable => true;
    Task IndexAsync(string collectionName, string chunkId, string content,
        IDictionary<string, object>? metadata = null, CancellationToken ct = default);
    Task DeleteAsync(string collectionName, string chunkId, CancellationToken ct = default);
    Task<IReadOnlyList<RankedResult>> SearchAsync(string collectionName, string query,
        int limit, CancellationToken ct = default);
    Task<IReadOnlyList<RankedResult>> SearchAsync(string collectionName, string query,
        int limit, string? documentId, CancellationToken ct = default)
        => SearchAsync(collectionName, query, limit, ct);
}
```

The overload with `documentId` restricts the candidates to one document (the `documentId` metadata) before the top `limit` is taken, so a document
search is not starved by chunks of other documents that rank higher. The default body ignores the filter so existing implementers keep compiling; the
caller still filters the result. The in-memory and Neo4j backends implement it.

`IsDurable` is false when the index lives in this process only and is lost on restart or not shared between replicas (the in-memory
backend); the default is true so other implementers keep compiling and are assumed durable. Scores are positive and ordered best first,
but not bounded to [0, 1]; indexing a chunk id that already exists replaces it.

### RAG catalog types

```csharp
public sealed record RagCollectionRecord(Guid Id, string TenantId, string Name,
    string Description, string VectorStoreName, int EmbeddingDimensions,
    bool IsEnabled, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record RagDocumentRecord(Guid Id, string TenantId, Guid CollectionId,
    string Title, string Description, IReadOnlyList<string> Tags, int Importance,
    string FileName, string ContentType, string Content,
    RagDocumentStatus Status, IReadOnlyList<string> ChunkIds,
    string? Error, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
```

See [RAG Tools & Managed Integrations](../rag/index.md) for the full retrieval pipeline documentation.

## Authentication and authorization

```csharp
public interface ILariAuthenticationService
{
    ValueTask<bool> HasRegisteredUsersAsync(string tenantId, CancellationToken ct = default);
    ValueTask<UserAccessProfile> RegisterAsync(RegisterUserCommand command, CancellationToken ct = default);
    ValueTask<LoginOutcome?> AuthenticateAsync(string tenantId, string identifier, string password, CancellationToken ct = default);
    ValueTask<UserAccessProfile?> AuthenticateExternalAsync(ExternalAuthenticationCommand command, CancellationToken ct = default);
    ValueTask<AuthenticationResult?> IssueSessionAsync(string tenantId, string userId, CancellationToken ct = default);
    ValueTask<UserAccessProfile?> GetAccessProfileAsync(string accessToken, CancellationToken ct = default);
    ValueTask<IReadOnlyList<string>> GetRolesAsync(string tenantId, string userId, CancellationToken ct = default);
    ValueTask SignOutAsync(string accessToken, CancellationToken ct = default);
    ValueTask RevokeTenantSessionsAsync(string userId, string tenantId, CancellationToken ct = default);
    ValueTask<MfaEnrollmentResult> BeginMfaEnrollmentAsync(string tenantId, string userId, CancellationToken ct = default);
    ValueTask<MfaEnrollmentConfirmation?> ConfirmMfaEnrollmentAsync(string tenantId, string userId, string code, CancellationToken ct = default);
    ValueTask<bool> DisableMfaAsync(string tenantId, string userId, string code, CancellationToken ct = default);
    ValueTask<AuthenticationResult?> VerifyMfaChallengeAsync(string mfaChallengeCode, string code, CancellationToken ct = default);
}

public interface ILariAuthorizationService
{
    ValueTask<bool> IsAuthorizedAsync(string action, AgentDefinition agent, CancellationToken ct = default);
    ValueTask<ToolAuthorizationDecision> AuthorizeToolAsync(ToolDescriptor tool, ToolInvocationContext context, CancellationToken ct = default);
}
```

## Integration and document processing

```csharp
public sealed record ApiToolRecord(Guid Id, string TenantId, string Name,
    string ExposedName, string Description, string HttpMethod,
    string EndpointTemplate, string? BodyTemplate, string ContentType,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyList<ApiToolParameter> Parameters, bool IsEnabled,
    ToolRisk Risk, bool RequiresApproval,
    IReadOnlyList<string> RequiredRoles, IReadOnlyList<string> RequiredPermissions,
    int TimeoutSeconds, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record McpServerRecord(Guid Id, string TenantId, string Name,
    string Command, string Arguments, string? WorkingDirectory,
    bool IsEnabled, IReadOnlyList<ManagedMcpTool> Tools,
    string Status, string? LastError, DateTimeOffset? LastDiscoveredAt,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public string Transport { get; init; }   // "stdio" (default), "http" or "sse"
    public string? Url { get; init; }        // http and sse only
    public ApiToolAuthentication? Authentication { get; init; } // http and sse: Bearer or ApiKey from a secret
    public IReadOnlyDictionary<string, string> EnvironmentVariables { get; init; }
    public IReadOnlyDictionary<string, string> SecretEnvironmentVariables { get; init; }
}
```

`IMcpClient` (`InitializeAsync`, `PingAsync`, `ListToolsAsync`, `CallToolAsync`, `ListResourcesAsync`, `ReadResourceAsync`, `Dispose`) is implemented by `StdioMcpClient` and, for the remote transports, `StreamableHttpMcpClient` and `SseMcpClient` (see [MCP servers](../runtime/mcp-servers.md)).

```csharp
public interface IDocumentParser
{
    bool CanParse(string extension);
    Task<DocumentContent> ParseAsync(Stream stream, string fileName,
        CancellationToken ct = default);
    Task<DocumentModel> ParseStructuredAsync(Stream stream, string fileName,
        CancellationToken ct = default);
}

public interface ITextChunker
{
    Task<IEnumerable<TextChunk>> ChunkAsync(string text,
        int maxTokensPerChunk, int overlapTokens = 0,
        CancellationToken ct = default);
}
```

`ParseStructuredAsync` has a compatibility fallback that wraps legacy
`DocumentContent` text in paragraph blocks. The built-in PDF, DOCX, Excel,
text, and Markdown parsers override it and return structured block models.
`MarkdownAwareChunker` is the default `ITextChunker` and the chunker behind every chunking strategy except
`SemanticSimilarity`; it propagates structural metadata (section path, block types). `RecursiveCharacterChunker` was removed:
the legacy `ChunkingStrategyKind.RecursiveCharacter` value still loads and selects `MarkdownAwareChunker`.
See [Documents and OCR](../documents/index.md#formats-and-extraction-paths) for the built-in format matrix, the separate
raw-text extractor used by web uploads, and the Tesseract dispatch boundary.

## Additional ports by area

These ports are not summarized elsewhere on this page. The linked guide or the interface source gives the full contract.

| Area | Interface | Purpose |
| --- | --- | --- |
| Identity | `IAccessProfileStore`, `IEffectiveAccessResolver`, `IAccessInvalidator`, `IPermissionCatalog`, `IPermissionCatalogContributor` | Custom access profiles per tenant (optimistic `Version`), the effective access of a user resolved from the stores (or from the access cache when Redis is configured: `IAccessCacheBackend` is the shared layer, `IAccessChangeNotifier` tells the hub when access changed), the invalidation hook every write calls (a no-op without a cache), and the permission catalogue; a module or tool contributes its own permission ids through `IPermissionCatalogContributor` (a `PermissionContribution` with `RestrictedGrant = true` is grantable only by a caller that holds it, an Administrator included; the default is `false`). `ITenantMembershipStore` also answers which memberships hold a profile (`ListByProfileAsync`, `CountByProfileAsync`). See [identity](budgets-memory-identity.md#access-profiles-and-effective-access) |
| Agents | `IAgentAccessPolicy` | `CanRunAsync(agent, tenantId, userId)`: whether a user may run an agent (default: enabled, same tenant, role/profile requirements against the effective access) |
| Agents | `IAgentTopologyResolver`, `IAgentKnowledgeBaseResolver` | Tenant-scoped delegation snapshot and knowledge-base access for the built-in DefaultAgent ([orchestration](../runtime/default-agent-orchestration.md)) |
| Agents | `ICliAttachmentPolicy` | Decides at run creation whether the attachments suit an external CLI agent, so the caller gets a clear `400` instead of a late failure |
| Tools | `IToolExposurePolicy` | Central permission check that decides whether a tool or delegated agent is offered to a model (`Always` or `PermittedOnly`) |
| Tools | `IToolOutputMaterializer` | Replaces an over-long tool result with a short message and a saved-file path (`MaterializeAsync(context, output, maxInlineCharacters[, maxInlineLines])`) |
| Tools | `IModuleToolProvider` | A module's `ModuleName` plus `GetTools(IServiceProvider)`: the objects whose `[LariTool]` methods the runtime registers when the module is enabled |
| Runs | `ITokenCounter`, `IContextLengthExceededDetector` | Prompt token counting (default: characters-per-token heuristic) and recognition of a provider's context-window rejection ([context compaction](../runtime/execution-loop.md#context-compaction)) |
| Placeholders | `IPlaceholderRegistry`, `IPlaceholderResolver`, `IPlaceholderTextSubstitutionService`, `IRuntimePlaceholderProvider` | Stored definitions, one resolver per `PlaceholderSourceKind`, the `${{...}}` expander, and read-only runtime names with descriptors ([Placeholders](../placeholders/index.md)) |
| Skills | `ISkillCatalog`, `ISkillActivationStore`, `ISkillMarkdownCodec` | Skill definitions, the per-run record of skills read with `read_skill` (the conversation-level record is `ChatSession.ActiveSkills`, written through `IChatSessionStore.ActivateSkillAsync` and `RemoveActiveSkillsAsync`), and the `SKILL.md` codec ([Skills](../skills/index.md)) |
| Modules | `IModuleRegistry`, `IModuleEnablementStore`, `IModuleConfigStore`, `ICapabilityBackendBindingStore`, `IStoragePreferenceStore` | Registered descriptors, per-tenant enablement, parameter values, and (category, capability) to module bindings |
| Modules | `IModuleActivationHandler` | Per-module setup or teardown when a tenant enables or disables it (for example seeding default agents), a call when a parameter of an enabled module is saved, and the module's default agents (synchronous or asynchronous); must match a registered `ModuleDescriptor.Name` |
| Modules | `IModuleCollectionProvisioner` | `ProvisionAsync(ModuleCollectionRequirement)`: creates the collections or indexes a module declares as requirements |
| Scheduling | `IScheduledTrigger` | Tenant-scoped work the runtime runs on a fixed interval while its owning module is enabled (no cron syntax). Tenants of a trigger run side by side (`ScheduledTriggerDispatchOptions.MaxParallelism`, 4 by default); a tenant whose previous run is still going is skipped, and the timer does not wait for a run to end. The error stored for a failed run has credentials redacted and at most 500 characters |
| Scheduling | `IDailyScheduledTrigger` | Work run once a day at `LocalTime` of the tenant's presentation time zone (UTC when unset or unresolvable), on the days of `Days` (all by default), while its module is enabled. A time skipped by daylight saving runs right after it, a repeated one runs once, a host that was down runs once when it returns on the same date and earlier dates are not replayed. Without a durable run store a time already passed at startup is not run. The dispatcher polls at least every minute; names are unique across both trigger ports; the run store claims the day with `TryClaimSinceAsync` |
| Scheduling | `IScheduledTriggerRunStore` | Last run of each trigger and tenant, read and written under the trigger lock so replicas run it once per interval; `TryClaimAsync` records a new run only when the last one is older than the interval; the in-memory default is per process, the MongoDB store (`AddLariMongoScheduledTriggerRunStore`, collection `scheduled_trigger_runs`) makes the claim atomic with a conditional upsert whose duplicate-key error means "already claimed", and a TTL index drops the rows of triggers that stopped running; the PostgreSQL store (`AddLariPostgresScheduledTriggerRunStore`, table `lari_scheduled_trigger_runs`) does the same with one `INSERT ... ON CONFLICT DO UPDATE ... WHERE`, and a claim deletes the rows that expired 30 days after the interval of their last claim (at most once an hour per process). With more than one replica register a shared lock service and a durable store |
| Providers | `IChatClientFactory`, `IEmbeddingGeneratorFactory`, `IEmbeddingGeneratorProvider`, `IPricingProvider`, `ILariModelProvider` | Per-module client factories, the tenant-aware embedding resolver, per-provider price tables and model catalogs ([Providers](../providers/index.md)) |
| Generation | `I*ClientFactory`, `I*ClientProvider`, `IAsyncGenerationClient<,>` | Image, video, speech, voice design, voice cloning and avatar clients ([Generation](generation.md)) |
| Billing | `IBudgetProgressService`, `IGenerationCostCalculator`, `IGenerationUsageStore`, `IEmbeddingPricingService`, `IEmbeddingPricingOverrideStore`, `IEmbeddingUsageStore`, `IEmbeddingUsageTracker`, `IModelCallUsageRecorder`, `IUsageLedgerWriter`, `IUsageRollupStore`, `IUsageRollupAdminService`, `IUsageAnalyticsService`, `IUsageExportStateStore`, `IUsageExportService` | Budget progress, generation and embedding pricing, the usage ledger and its durable writer, the daily rollups, the analytics report and the state and service of the Parquet usage export ([Billing and pricing](billing-and-pricing.md), [Parquet export](../operations/usage-export.md)) |
| Retrieval | `IVectorStoreFactory`, `IVectorStoreResolver`, `IActiveVectorStoreProvider`, `IRagServiceFactory` | Per-module vector store construction, the tenant's active store per capability (`retrieval`, `memory`) and the `IRagService` bound to it |
| Retrieval | `IGraphStoreFactory`, `IGraphStoreResolver`, `IActiveGraphStoreProvider`, `IGraphStoreHandle`, `IGraphDocumentStore`, `IGraphRetrievalBackend`, `IEntityExtractor` | The graph counterpart: document graph (`:Entity` nodes linked by `[:MENTIONS]`), graph retrieval and entity extraction |
| Retrieval | `IChunkerFactory`, `ITextChunker`, `IFusionStrategy`, `IReranker`, `IQueryExpander` | Chunking per `ChunkingStrategyKind`, fusion of ranked lists (`Name`, `Fuse`), reranking and HyDE query expansion |
| Retrieval | `IQueryLogStore`, `IMetadataSuggestionService`, `ILlmDescriptionSuggestionService`, `IRagDocumentPreviewService`, `IRagDocumentPreviewCache`, `IRagImportSettingsStore`, `IRagPolicyStore`, `IRagManagementService`, `IRagSourceSettingsStore`, `IRagSourceFileStore` | Search query log (best-effort), preview and description suggestion (deterministic metadata first, optional LLM), import limits, policy templates and collection management ([RAG](../rag/index.md)) |
| Memory | `IMemoryContextInjector`, `IMemoryResultRanker`, `IQueryAwareMemoryResultRanker`, `IMemoryBackend`, `IExpirableMemoryBackend` | Automatic memory injection, result ranking per `MemoryRankingStrategyKind`, backends and expiry |
| Documents | `IDocumentContentExtractor`, `IDocumentParser`, `IOcrService` | Raw-text extraction for uploads, structured parsers and OCR (`ExtractTextAsync(imageBytes, contentType)`) |
| Shared | `IDistributedLockService`, `IClaimReplayStore` | Distributed lease for run ownership; one-time registration of a (scope, nonce) pair so a signed tenant claim cannot be presented twice (`TryRegisterAsync` returns `true` for exactly one of any number of concurrent presentations; a shared implementation throws when its store is down and the caller rejects the claim). The in-process implementation is `InMemoryClaimReplayStore` (`Lari.AI.Distribution`), the shared one is `RedisClaimReplayStore` (`Lari.AI.Persistence.Redis`); see [Security](../security/index.md#distribution-claim-replay) |

## Store interface index

Every remaining store/service port, one line each — see the linked capability
page for the domain types each one moves.

| Interface | Purpose | See also |
| --- | --- | --- |
| `IUserAccessStore` | User accounts, profiles, tenant-scoped lookups | [Budgets, Memory & Identity](budgets-memory-identity.md) |
| `IAuthenticationSessionStore` | Session token persistence | [Security](../security/index.md) |
| `ISystemSettingsStore` | Tenant registration/provider settings | [Administration](../administration/index.md) |
| `IExternalSignInCodeStore` | Temporary OAuth handoff codes | [Security](../security/index.md) |
| `ILoginAttemptStore` | Failed login attempt tracking with lockout | [Security](../security/index.md#login-attempt-lockout) |
| `IBudgetStore` | Budget CRUD, tenant-scoped | [Budgets, Memory & Identity](budgets-memory-identity.md#budget-and-financial) |
| `IMemoryPolicyStore` | Tenant memory governance policy store | [Budgets, Memory & Identity](budgets-memory-identity.md#memory-governance) |
| `IMemoryPolicyTemplateStore` | Tenant-scoped, named agent-bound memory configuration templates | [Budgets, Memory & Identity](budgets-memory-identity.md#search-configuration) |
| `IMemoryRankingPolicyStore` | Tenant/agent-scoped legacy search ranking and auto-injection settings | [Budgets, Memory & Identity](budgets-memory-identity.md#search-configuration) |
| `IMemoryAuditStore` | Auditable memory operations store | [Administration](../administration/index.md) |
| `ISecretStore` | Tenant-scoped encrypted secret storage | [Security](../security/index.md) |
| `ISecretEncryptionService` | Secret encryption/decryption abstraction | [Security](../security/index.md) |
| `IRunStore` | Run state, steps, and completion | [above](#irunstore) |
| `IRunEventBus` | Run event publish/subscribe with sequence-based replay | [above](#iruneventbus) |
| `IRunCheckpointStore` | Durable run checkpoints for distributed recovery | [Execution loop](../runtime/execution-loop.md#distributed-orchestration-and-recovery) |
| `IRunStepIdempotencyStore` | Tool-call deduplication within a run | [Execution loop](../runtime/execution-loop.md#distributed-orchestration-and-recovery) |
| `IRunArtifactStore` | Metadata and access records of the files a CLI run produced (no file content; the bytes stay in the file store) | [CLI agents](../runtime/cli-agents.md#artifacts) |
| `ICliApprovalStore` | Durable approvals for operations requested by CLI agents (exactly-once consumption) | [CLI agents](../runtime/cli-agents.md#durable-approvals) |
| `ICliSessionStore` | External CLI session records with a resume lease | [CLI agents](../runtime/cli-agents.md#external-session-resume) |
| `IRunCancellationStore` | Cross-node run cancellation signal | [Execution loop](../runtime/execution-loop.md#run-cancellation) |
| `IDistributedLockService` | Distributed lease acquisition for run coordination | [Execution loop](../runtime/execution-loop.md#distributed-orchestration-and-recovery) |
| `IDistributedLockHandle` | Lease lifecycle (renew/release) and its `FencingToken`, an epoch that grows with every acquisition of the lease (`0` = the lock service issues none) | [Execution loop](../runtime/execution-loop.md#distributed-orchestration-and-recovery) |
| `IRagCatalogStore` | RAG collections and document catalog | [RAG Tools & Managed Integrations](../rag/index.md) |
| `IIntegrationCatalogStore` | API tool and MCP server records | [RAG Tools & Managed Integrations](../rag/index.md) |
| `IIntegrationManagementService` | Managed tool/MCP CRUD + discovery | [RAG Tools & Managed Integrations](../rag/index.md) |
| `IProviderStore` | Provider configuration CRUD | [Providers](../providers/index.md) |
| `IAgentExecutor` | Low-level agent execution interface | [Execution loop](../runtime/execution-loop.md) |
| `IChatClientProvider` | Named `IChatClient` resolution | [Providers](../providers/index.md) |
| `ILariModelProvider` | Model listing from a provider | [Providers](../providers/index.md) |
| `ILariExecutionIdentityAccessor` | Current tenant/user from execution context | [Budgets, Memory & Identity](budgets-memory-identity.md) |
| `ILariStatusService` | System health and feature status | [API Reference](../api/index.md) |
| `IHookService` / `IHookExecutor` | Event-driven hook matching and execution | [Hook engine](../runtime/hooks-and-placeholders.md) |
| `IStoragePreferenceStore` | Tenant storage-provider preference per usage (`Lari.AI.Core.Modules.Ports`; in-memory default in `Lari.AI.Storage`) | [Storage](../storage/admin-and-preferences.md#preference-store) |
| `IUserMediaRecordStore` | The index of the per-user media store: owner-scoped records, expiry lists and the sweeper lease (`Lari.AI.Core.UserMedia.Ports`; in-memory default in `Lari.AI.Storage`, MongoDB `AddLariMongoUserMediaRecordStore()`) | [User media store](../storage/user-media.md) |
| `IStorageUsageResolver` | Object storage provider resolution (host binding + tenant preference) | [Storage](../storage/index.md) |

## See also

- [Agents & Runs](agents-and-runs.md), [Tools, Hooks & Placeholders](tools-hooks-placeholders.md), [Budgets, Memory & Identity](budgets-memory-identity.md) — the domain types these interfaces operate on
- [Runtime](../runtime/index.md) — the default in-memory/distributed implementations of these ports
- [Persistence](../persistence/index.md) — which persistence adapter (MongoDB, PostgreSQL, Redis, Qdrant, Neo4j) implements which store interface
- [Storage](../storage/index.md) — `IObjectStorage`/`IStorageUsageResolver` live in `Lari.AI.Storage`, a sibling capability with its own minimal file port surface; `IStoragePreferenceStore` is a tenant-settings port in Core
