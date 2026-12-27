← [Core](index.md) · [Documentation home](../README.md)

# Budgets, Memory & Identity

![Memory policies tab with the tenant memory policy](../screenshots/ui/33-memory-governance.png)

*The memory policy screen. See the [screenshot gallery](../frontend/screenshots.md#33-memory-governance).*

Financial-control types, the durable memory domain, identity/authentication
types, tenant settings, and the stable error-category contract. Pricing, the
usage ledger, budget evaluation and the analytics report have their own page:
[Billing and pricing](billing-and-pricing.md).

## Budget and financial

### `LariBudget`

```csharp
public sealed record LariBudget(
    Guid Id, string? TenantId = null, string? UserId = null,
    BudgetLimitType LimitType = BudgetLimitType.Currency,
    decimal Limit = 0, BudgetPeriod Period = BudgetPeriod.Monthly,
    decimal AlertThreshold = 0.8m, bool IsActive = true,
    string Currency = "USD", string? AgentId = null,
    int? MaxTokensPerConversation = null, int? MaxTokensPerEmbedding = null,
    int? MaxTokensTotal = null, bool IsUnlimited = false)
{
    public decimal EffectiveTotalLimit =>
        LimitType == BudgetLimitType.Tokens ? (MaxTokensTotal ?? Limit) : Limit;
    public bool IsLimitExceeded(decimal usage) => !IsUnlimited && usage >= EffectiveTotalLimit;
}
```

`AgentId` adds an optional agent scope. A zero `Limit` is a zero cap, not an
unlimited sentinel; only `IsUnlimited = true` means no cap. The admin routes
follow this: they accept `limit` 0 only for a token budget that sets
`maxTokensPerConversation` or `maxTokensPerEmbedding` (and no `maxTokensTotal`),
and store it with `IsUnlimited = true`, so the budget has no aggregate cap and
only the per-conversation and per-embedding limits apply; every other budget
needs a `limit` above zero. For token budgets,
`MaxTokensTotal` overrides the legacy `Limit`. Conversation and single-embedding
limits are separate optional fields. The refusal messages of the per-conversation and per-embedding limits end with `Scope: Tenant`, `Scope: User` or `Scope: Agent`, taken from the budget that refused (an agent-scoped budget says `Agent` even when a user runs the agent), like the pre-flight message. `MaxTokensPerEmbedding` applies to **one embedding provider call**, which is a batch: RAG ingestion embeds up to 64 chunks per call, so the limit is a cap on the tokens of a batch, not of a chunk. The limit is checked after the call (the tokens are only known then), so the usage row is written first. An ingestion that hits the per-embedding limit leaves the document `Failed` and is not retried (a spent budget repeats until the budget changes); the RAG routes that ingest answer `402 Payment Required` with a fixed problem `detail` ("The budget for this request is exhausted.") and `code` `budget_exceeded` (no stack, no provider text, no limits or usage); the specific message is in the host log.

### `BudgetStatus`

```csharp
public sealed record BudgetStatus(
    LariBudget Budget, decimal CurrentUsage, bool IsExceeded)
{
    public decimal Remaining => Math.Max(0, Budget.EffectiveTotalLimit - CurrentUsage);
    public decimal UsagePercentage => Budget.EffectiveTotalLimit > 0
        ? CurrentUsage / Budget.EffectiveTotalLimit : 0;
    public bool IsAlert => !IsExceeded
        && Budget.AlertThreshold is > 0 and < 1
        && UsagePercentage >= Budget.AlertThreshold;
}
```

### Pre-flight check and progress

Before each model call the runtime calls `IBudgetService.ReserveTokensAsync` with what the call can cost (the messages, the tool schemas and the output the call may produce: the agent's `MaxOutputTokens`, or the host's reserved output as an estimate when the agent sets none, because such a call sends no cap) and refuses the call
(run state `BudgetExceeded`, no model request) when `used + held + estimate` would cross a token budget, so a budget can block
while `IsExceeded` is still false. The refusal message states `Limit`, `Used`, `Held`, `Estimated call size` and `Remaining`. A priced call is also held against `Currency` budgets with its estimated cost. Cost is recorded in the currency of the pricing catalog (USD), so the administration API accepts money budgets in USD only; a budget in another currency would never count any usage (`BudgetCurrencyPolicy`).
`BudgetProgress` (`GET /api/admin/budgets/progress`) reports `Scope` (`Tenant`, `User` or `Agent`), `ScopeTarget`,
`EstimatedNextCallTokens` (computed from the definitions of the agents in scope by `IPreflightEstimator`, with no shared state), `LargestAgentEstimateTokens`, `AgentsInScope`,
`AgentsBlockedCount`, `EstimatedNextCallUsd`, `HeldTokens` (from `IBudgetService.GetHeldTokensAsync`, the holds of every replica), `WouldBlockNextCall` and `BlockingReason`. Details and limits:
[Billing and pricing](billing-and-pricing.md#pre-flight-check-and-holds-a-budget-can-block-before-it-is-breached).

### `BudgetLimitType` and `BudgetPeriod`

```csharp
public enum BudgetLimitType { Currency, Tokens }
public enum BudgetPeriod { Daily, Weekly, Monthly, Lifetime }
```

### Generation spend

Generation spend is summed in the usage store (`IGenerationUsageStore.SumAsync`, grouped by user, agent and currency),
with no row limit, so a budget sees every row of the period however many there are. A host that registers its own
`IGenerationUsageStore` must implement `SumAsync`.

A caller that pays for a generation reserves the projected cost before the provider call with
`IBudgetService.ReserveGenerationCostAsync(tenantId, userId, agentId, projectedCost, currency)`, records the usage in the
generation usage store, and then releases the hold with `ReleaseGenerationReservationAsync`. The reservation checks
every active `Currency` budget in that currency that applies to the caller (a more restrictive `Tokens` budget does not
mask it) against committed spend plus outstanding holds. The check and the hold are one atomic operation of the shared hold store (`IBudgetReservationStore`: in memory for one process,
MongoDB or PostgreSQL for a replicated host, optionally behind a Redis layer), so concurrent reservations on any replica cannot
exceed the limit together. Committed usage is read from the ledger, held amounts from the store; when the shared store does not
answer, the host takes the hold in the process and counts it (`lari.budget.holds.fallback`). `ReserveUsdUpToAsync` holds the
largest amount up to a request that fits (a CLI attempt's USD allowance). See [Billing and pricing](billing-and-pricing.md#pre-flight-check-and-holds-a-budget-can-block-before-it-is-breached). `ValidateGenerationUsageAsync` checks without a hold; because its contract has no currency
argument, it checks each active currency budget that applies to the caller. Use the currency-specific reservation for
generation admission. `Tokens` budgets do not limit generation spend.

### Token usage and cost

**What a token budget counts.** A token budget (and the per-conversation limit) counts input, output and cache-write tokens in full and cache-read tokens at a reduced weight, `TokenUsage.TotalProcessedTokens`. The weight is per model: the cache-read price of the model that served the call divided by its input price, from the price catalog or an operator price (capped at 1). A model whose prices have no cache-read figure, or that is unpriced, uses the fallback weight, 0.1 by default, set by `Lari:Billing:CacheReadTokenWeight` (0 to 1). A conversation's total applies each model's weight to the cache reads that model served (from the per-model breakdown of the session); a CLI attempt is weighted by the price of the model it ran, and the usage a CLI reports mid-attempt for its own allowance uses the fallback. `TotalTokens` keeps meaning input plus output. The sum a budget reads from the ledger (and from the rollups) adds the cache-write tokens in full and the cache-read tokens at the fallback weight (`Lari:Billing:CacheReadTokenWeight`), because the stored totals do not carry the model of each call; the per-conversation limit keeps the per-model weight.

```csharp
public sealed record TokenUsage(
    int InputTokens, int OutputTokens,
    int? CacheReadTokens = null, int? CacheWriteTokens = null,
    int? ReasoningTokens = null)
{
    public int TotalTokens => InputTokens + OutputTokens;
    // Supports operator+ for aggregation
}

public sealed record LariUsageRecorded(
    TokenUsage Tokens, decimal? EstimatedCost = null,
    string? Currency = "USD", decimal? CacheReadWeight = null,
    int? BudgetTokens = null);

public sealed record ModelPricing(
    string ModelName, decimal PricePer1MInput, decimal PricePer1MOutput,
    decimal? PricePer1MCacheRead = null, decimal? PricePer1MCacheWrite = null,
    string Currency = "USD", IReadOnlyList<ModelPricingTier>? Tiers = null);
```

`ModelPricingTier(MinimumPromptTokens, PricePer1MInput, PricePer1MOutput, PricePer1MCacheRead, PricePer1MCacheWrite)` lets a
provider publish a higher or lower rate above a prompt size; `DefaultCostCalculator` picks the tier with the largest
`MinimumPromptTokens` that the call's prompt (input plus cache tokens) reaches. `ReasoningTokens` is a breakdown of the output
and is not priced twice. See [Billing and pricing](billing-and-pricing.md#model-pricing).

`CacheReadWeight` is the weight the call's cache reads count with against a token budget (the model's cache-read price over its input
price, the configured `Lari:Billing:CacheReadTokenWeight` when the price list has no such figure) and `BudgetTokens` is the number of
tokens the call counts for at that weight; both are `null` for a call that read nothing from the cache (`BudgetTokens` is then the plain total).

Usage ledger rows carry a purpose. The embeddings of a memory save are recorded as `MemoryWrite` and those of a memory search as `MemorySearch` (the vector memory backend asks the RAG service factory for a service with `EmbeddingUsagePurposes.Memory`); RAG collections keep `RagIngest` and `RagSearch`. Besides `ChatCompletion` and the embedding purposes, the supporting model calls are
recorded as `QueryExpansion`, `Reranking`, `EntityExtraction` and `ContextSummarization` (the model call of a summarising
context compactor, billed to the run's user, session and agent). A `ContextSummarization` row counts once in budgets,
beside the session totals.

Creative generation spend is a separate ledger row, `GenerationUsageRecord(Id, TenantId, LineItem, UserId, SessionId,
Timestamp, AgentId, ModelId, RunId, IdempotencyKey)`. `AgentId` is optional: an agent-scoped currency budget counts only the
generations recorded with that agent id, and a row without one counts only against tenant and user budgets. A store may ignore
a second record with the same tenant and `IdempotencyKey`, so a retried job is billed once.

`IBudgetService`/`IPricingService`/`ICostCalculator` (see [Ports & Store
Interfaces](ports-and-interfaces.md)) consume these types during [quota
validation and cost calculation](../runtime/execution-loop.md#execution-loop).

## Memory

```csharp
public sealed record SaveMemoryCommand(
    string Content, string SessionId, string RunId,
    string Category, int Importance, string Reason);

public sealed record UserMemory(
    string Id, string Content, string TenantId, string UserId,
    string SessionId, string RunId, string Category,
    int Importance, string Reason, DateTimeOffset CreatedAt);

public sealed record MemorySearchResult(
    string Id, string Content, double Score, string SessionId,
    string Category, int Importance, string Reason,
    DateTimeOffset? CreatedAt);
```

`SaveMemoryCommand.IdempotencyKey` (optional, init-only) makes a save repeatable. When it is not blank, the memory id is the
first 16 bytes of SHA-256 over `"{tenant}\n{user}\n{key}"` as a GUID, so saving again with the same key replaces the memory
instead of adding a second one, while the same key for another user or tenant yields another id. Without a key every save
gets a new `Guid.CreateVersion7()` id. The `save_memory` tool passes `"{RunId}:{ToolUseId}"`, so a retried tool call stores one
memory. The audit store still records two `Write` entries for a retry. When a save fails after some backends were written,
the service compensates only what the failing attempt created: for a keyed save it asks each backend, before writing, whether it
already holds the id (`IMemoryBackend.ExistsAsync`), and deletes the id afterwards only from the backends that answered "no". A backend
that already held the memory, that cannot tell (the default answer `null`) or whose probe fails keeps it, so a failed retry never removes
the memory an earlier successful attempt stored. A save without a key has a fresh id, so every backend it wrote is compensated.

Saving the same content again for the same user is also a no-op. Before writing, `CompositeMemoryService` asks the active
backends that need no module (the full-text tier, so no embedding cost) for up to 5 candidates, querying with the content cut
to 1,000 characters, and compares them after trimming, collapsing whitespace and lower-casing. On a match it returns that
memory without writing or auditing; the tool output is unchanged (`saved = true` with the existing id). The match is per
user across sessions, so the returned memory can carry another session id. Only exact content matches: similar meaning is not
merged. A failed lookup is logged and the memory is saved normally, and a host with no full-text tier skips the lookup.

A save honours the active tiers of the resolved policy: the full-text tier is always written; the vector and graph tiers only when the policy lists them and their module is enabled for the tenant. The vector tier is the one tier whose failure does not fail the save: when the embedding provider errors, a budget blocks the embedding call or the vector store is unavailable, the memory is stored in full text and the vector write is queued (see [Embeddings and the vector tier](#embeddings-and-the-vector-tier)).

`MemoryMetadataKeys` defines the vector payload keys: `memory_id`, `tenant_id`, `user_id`, `session_id`, `run_id`, `category`, `importance`, `reason`, `created_at`, `source`, `references`.

### Memory recall

Automatic injection is described under [Automatic recall](#automatic-recall). `search_memory` takes a query of at most 4,000 characters (longer is a
validation error) and a limit of 1 to 20.

#### Search pipeline

`CompositeMemoryService.SearchAsync` runs one search in these steps:

1. **Tiers.** The active tiers (`FullText`, `Vector`, `Graph`) are queried concurrently, each for at most `TopKPerBackend` candidates (1 to 50, default 20). A tier that throws is skipped and logged as a warning, and counted in `lari_memory_tier_errors_total`, so a failing vector tier does not hide what the full-text tier found; the same holds for the audit write at the end of a search.
2. **Floor.** `MinScore` (0 to 1, inclusive, `null` keeps everything) is a floor on the best raw score a tier gave each memory. It is applied before the ranking, so a rank-fusion score (which is small by construction), a reranker (which only orders) or a recency or importance boost never decides whether a memory is relevant enough.
3. **Ranking.** The strategy of the policy orders the whole pool (see [Ranking strategies](#ranking-strategies)). Ties are broken the same way on every call: higher score first, then the newer memory (`CreatedAt`), then the memory id.
4. **Graph recall.** When `Memory:Graph:Recall:Enabled` is on, the recall adds its boost and the memories it finds (see [Memory graph](#memory-graph)). It runs under every strategy, after the floor, so a memory it adds can have a score below `MinScore`.
5. **Rerank.** When the policy asks for it, a model reorders the best candidates (see [Rerank with a model](#rerank-with-a-model)).
6. **Cut.** The result is cut to `FinalTopK` (1 to 20, default 5), or to the limit of the call when that is smaller. Because the cut comes last, the graph recall and the rerank both see the whole pool.

A policy stored with a larger `TopKPerBackend` or `FinalTopK` than these limits is clamped when it is read.

**Search audit configuration.** `Memory:SearchAudit:Mode` is `Hash` (default: the entry keeps the hash and length of the query) or `Off` (a search writes no entry; writes and erasures are still audited); `Memory:SearchAudit:RetentionDays` (default 90, at least 1) is how long the retention sweep keeps a search entry. The sweep reads the expired write entries 500 at a time through `IMemoryAuditStore.ListExpiredWritesPageAsync` (keyset on time then id; the default member pages the whole list for a third-party store).

**Search audit entry.** When an audit store is registered, a search writes one `Search` entry with the query excerpt and, for the first returned memory (the best ranked one): `PerBackendScores` (the score each tier that found it gave it before any ranking, keyed by backend name: `fulltext`, `vector`, `graph`), `FusedScore` (the score of the ranking strategy for it, before the graph recall and the rerank; null when the first memory was added by the graph recall), and `FinalScore` (its score after graph recall and rerank, the relevance the caller sees). `ReturnedCount` is the number of memories returned (0 when none, and then the scores are null). The scores are in the admin audit response as `perBackendScores`, `fusedScore`, `finalScore` and `returnedCount`; an entry stored by an earlier build can lack the last two and may key `perBackendScores` by memory id, so a client treats the keys as labels.

Every `IMemoryBackend` returns scores in `[0, 1]`, higher is better. The scales of the tiers differ: PostgreSQL full-text returns the normalised `ts_rank` (a weak keyword hit stays low), a vector tier returns the similarity of its vector store, and a graph tier its own measure. `ScoreMerge` compares them as they are, which is fair only when one tier is active or the scores happen to be comparable; with two tiers active use `ReciprocalRankFusion` or `WeightedFusion`, which are designed for it.

#### Ranking strategies

![Tenant policy with reciprocal rank fusion chosen](../screenshots/ui/145-memory-policy-ranking.png)

*Tenant policy with reciprocal rank fusion chosen. See the [screenshot gallery](../frontend/screenshots.md#145-memory-policy-ranking-strategies).*

| Strategy | Score of a memory | Uses |
| --- | --- | --- |
| `ScoreMerge` (default) | The best raw score over the tiers that found it. | Nothing else: `TierWeights`, `RrfK`, `RecencyHalfLifeHours` and `ImportanceWeight` are ignored. |
| `RecencyImportance` | `ScoreMerge` score times `1 + boost`, clamped to 0 to 1. | `RecencyHalfLifeHours`, `ImportanceWeight`; ignores `TierWeights`. |
| `ReciprocalRankFusion` | The sum over the tiers that found the memory of `weight / (RrfK + rank)` (rank from 1 in that tier), divided by the best sum a memory could reach (first in every searched tier), so the result is between 0 and 1. | `RrfK` (1 to 1000, default 60) and `TierWeights` (default weight 1 for every tier). It uses positions, not scores, so tiers on different scales merge fairly. A tier that returned nothing adds nothing. |
| `WeightedFusion` | The weighted average of the raw tier scores (0 in a tier that did not find the memory). | `TierWeights`, default vector 0.6, full text 0.3, graph 0.1. The weights, not a rescaling of each tier, balance the tiers, so a tier whose best match is weak stays weak. A tier that returned nothing still counts with its weight in the average. |
| `GraphBoosted` | The `ScoreMerge` score, plus the memory graph recall step. | `Memory:Graph:Recall:Enabled`. |

`TierWeights` is a map with the keys `fulltext`, `vector` and `graph`, each 0 to 1; at least one active tier needs a weight above 0. `ScoreMerge` and `RecencyImportance` ignore it.

`GraphBoosted` makes no model call of its own: it needs the graph recall to be on (`Memory:Graph:Recall:Enabled`, which also needs the memory graph on). Without it the search runs as `ScoreMerge`, the audit entry of the search records `ScoreMerge` as the strategy that ran, and the counter `lari_memory_ranking_degraded_total` is incremented with the reason `graph_recall_disabled`. The cost of `GraphBoosted` is the cost of the graph recall: when the extraction is on, each saved memory costs the extraction calls described under [Memory graph](#memory-graph); the recall itself reads the graph store and adds no model call to a search. The recall runs whenever it is enabled, whatever the strategy; `GraphBoosted` is the strategy that states the intent and degrades visibly when the recall is off. A strategy whose ranker is not registered on the host degrades along the order `GraphBoosted`, `ReciprocalRankFusion`, `WeightedFusion`, `RecencyImportance`, `ScoreMerge` and is counted with the reason `ranker_not_registered`.

The importance of a memory is on the scale 1 to 5 and is normalised as `(importance - 1) / 4` (0 for 1, 1 for 5). It only enters the score through `RecencyImportance` (see below); the vector tier's own score does not include importance. `ImportanceWeight` (0 to 1) is the share of the boost that comes from importance; the rest comes from recency.

### Memory governance

```csharp
public sealed record MemoryGovernancePolicy(
    string TenantId,
    AgentId? AgentId,
    bool IsEnabled,
    TimeSpan? RetentionPeriod,
    DateTimeOffset UpdatedAt,
    string UpdatedBy)
{
    public MemoryScope Scope { get; init; }   // Shared (default) or Agent
}
```

**Memory scope.** With `Scope = Agent` a memory is private to the agent that saves it: no other agent gets it from a search, from the
automatic recall, from the memory tools or from the history of a session that changes agent, on any tier. The scope is stamped on the
memory when it is saved (`UserMemory.AgentScope`), so memories saved before stay shared, and going back to `Shared` does not open the
private ones. The user and an administrator still list and delete them. A save that names no agent is shared. The scope covers memories
only: what an agent wrote in the conversation itself stays in the session transcript. A custom `IMemoryBackend` receives private
memories only when `SupportsAgentScope` is true and it implements `SearchVisibleAsync`.

Policies may be tenant-wide (`AgentId = null`) or scoped to a specific agent.
When no agent-specific policy exists, the tenant policy applies as fallback.
A `RetentionPeriod` of `null` means memories never expire automatically.
The retention sweep enforces agent-scoped retention with inheritance from the
tenant policy: a memory is governed by the policy of the agent that wrote it, and
an agent-scoped policy replaces the tenant policy for that agent's memories,
including when its `RetentionPeriod` is `null` (an explicit "never expire"). A
memory whose writer is unknown (no agent recorded, or written before the audit
entry carried the agent) follows the tenant policy. The writer comes from the
`AgentId` of the memory's write audit entry, which `SaveAsync` records from its
`agentId` argument; `IMemoryPolicyStore.ListWithRetentionAsync` lists tenant-wide
and agent-scoped policies that have a retention value, and the sweep resolves the
governing policy per entry with `GetAsync(tenantId, agentId)`, always inside the
entry's own tenant, so an agent policy of one tenant never affects another.
`save_memory`/`search_memory` — the runtime tools that use `IMemoryService` —
are documented under [built-in tools](../runtime/built-in-tools.md#memory-tools).
A memory is written the moment the tool runs: `save_memory` asks for no approval unless the tool is configured to, and a run that
fails or is cancelled afterwards does not undo it. The user removes it with `delete_memory` or the memory screen.

### Memory graph

![Memory Graph tab in the memory map mode](../screenshots/ui/139-memory-graph.png)

*Memory Graph tab in the memory map mode. See the [screenshot gallery](../frontend/screenshots.md#139-memory-graph-tab-memory-map).*

![Memory Graph tab with the entities and relations of the memories](../screenshots/ui/140-memory-graph-entities.png)

*Memory Graph tab with the entities and relations of the memories. See the [screenshot gallery](../frontend/screenshots.md#140-memory-graph-tab-entities-and-relations).*

The memory graph shows what the install remembers about a user as a picture, and can also store the entities and relations in the memories. It has two modes that work independently.

- **Memory map.** Drawn from the memory audit store: the user, their live memories, and the categories, tags and agents that group them. It costs nothing, needs no model call and no graph storage module, and works with the extraction off.
- **Entities and relations.** A chat model reads each saved memory and proposes entities (person, organization, place, product, technology, project, event) and relations between them from a closed vocabulary (for example `lives_in`, `works_at`, `prefers`). The code, not the model, decides what is kept: every item must carry a quote that the code finds verbatim in the memory text (the offsets the model reports are never trusted), the relation's types must fit its entities (a domain and range table), items below `Memory:Graph:Extraction:MinConfidence` are dropped, a second model call checks the relations and can only remove them (`Memory:Graph:Verification:Mode`), and hypothetical or planned statements are dropped. The code also looks at the sentence around each quote: text that gives the extractor an instruction (for example a line that tells it to ignore its rules, a forged role line, delimiter or answer), a question, a statement after an "if", "maybe" or "next year", a labelled joke ("Piada do dia: ...") or hearsay ("disseram que ...", "I heard that ..."), and a first-person relation whose sentence is about another named person are not kept as facts of the user; an entity that only such a sentence names, and that no kept relation uses, is not kept either. When the quote of a relation leaves out one of its two names ("e usa Kafka") but the name stands in the same sentence, the stored evidence is widened to the stretch of that sentence that holds both (at most 240 characters, and not when a second entity of the same type stands in it); an entity may be quoted by a two-letter name on its own (`PG`, `BH`) when it is a whole word of the memory. A statement the memory denies is kept with negative polarity and shown in a distinct style. Names are merged only when the folded name and type are equal; look-alike names are shown as a dotted "possibly the same" hint, never merged.

**Off by default.** `Memory:Graph:Enabled` is false: no save hook, no worker and no extraction call exist, a save costs nothing extra, and the entities mode is empty. Turned on, each memory saved afterwards queues one job and the worker adds one chat call (plus one for the relation check), billed to the tenant under the usage purposes `MemoryGraphExtraction` and `MemoryGraphVerification` (see [billing and pricing](billing-and-pricing.md#usage-ledger)) and gated by the budgets. **Nothing is backfilled**: memories saved before it was turned on have no entities, by design (there is no re-extraction route either). The extraction runs after the save, so a slow or failing model never delays or fails a save. Jobs are durable in the memory governance store (MongoDB or PostgreSQL; an in-process queue otherwise), leased so several replicas can share them, retried after 1, 5, 30 and 120 minutes, and then kept as `Dead` for `Memory:Graph:Retention:FailedJobDays` (default 7) before they are purged. A used-up budget parks the job as `SkippedBudget` instead of retrying into it.

**Tier or graph?** The `Graph` memory tier (`MemoryTierKind.Graph`, the Neo4j memory backend) is a **retrieval** tier: it stores a copy of each memory and a session chain so searches can use it. The memory graph is not a tier: it is a derived, asynchronous projection with its own job state and its own labels (`Mg*`), written by the worker after the save. The two do not depend on each other, but both live in the same graph storage module when one is active (capability `memory-graph`), resolved per tenant. The graph storage module must be active for the entities mode; without one the jobs end as `SkippedDisabled` and only the map is available.

**Privacy.** Each user sees their own graph. Another user's graph, memories and export need `lari.memories.read_all` and are audited. The graph is isolated per user (tenant and user are on every query and every node key). The evidence quote is stored per relation (200 to 240 characters, the same class of data as the memory excerpt in the audit store) and is removed with its memory: deleting a memory removes its nodes, edges, quotes and job; deleting all of a user's memories removes the whole graph of the user. A delete that cannot reach the graph store fails with `memory-graph` named among the failed tiers and is retried; an hourly reconciliation also removes the graph data of memories that no longer exist (for example one removed by retention). The user's export (`GET /api/lari/memories/export`) includes the graph. Logs and metrics never contain memory text, quotes, entity names or model answers.

**Tags.** A memory can carry up to 8 optional tags (2 to 32 characters, folded to lower case with dashes); the `save_memory` tool has a `tags` parameter. Tags group memories in the memory map and filter both modes.

**Recall.** `Memory:Graph:Recall:Enabled` (default **false**) lets a memory search also use the graph: results linked to an entity the query names get a small bounded boost (`Memory:Graph:Recall:Boost`, default 0.1) and at most `Memory:Graph:Recall:MaxAdded` (default 2) memories the text search missed are added. The reason for a switch rather than a default: the extracted graph is only as complete as the memories saved since the extraction was turned on, a wrong entity link would add an unrelated memory to a prompt, and the effect on answer quality depends on the model and the data, so an install should turn it on after looking at the graph of a few users. With the switch off (or the graph off) the search runs without the graph step; tests assert both. The recall reads the graph store and makes no model call during a search; the extraction calls are made when a memory is saved. The `GraphBoosted` ranking strategy depends on this switch (see [Ranking strategies](#ranking-strategies)): without it that strategy runs as `ScoreMerge`.

**Provider and model per tenant.** The memory policy of the tenant (`MemoryGovernancePolicy.GraphExtraction`, tenant-wide row only; an agent-scoped policy never carries it) can choose which provider and model extract and which verify. The host settings are only the default.

| Policy field | Meaning |
| --- | --- |
| `enabled` | `inherit` (follow the host), `on` or `off`. The host switch `Memory:Graph:Enabled` is the master switch: a tenant can turn the extraction off for itself, but cannot turn it on when the host has it off, because with the host switch off no save hook, worker or extraction call exists. `on` only states that the tenant wants it; it takes effect when the host has it on. |
| `provider`, `model` | The chat provider module and the model for the extraction. A model belongs to its provider: a model without a provider is refused. An empty provider follows the host; an empty model uses the default model of the provider. |
| `verificationProvider`, `verificationModel` | The same for the relation check. Empty means the extraction provider and model. |
| `verificationMode` | `Off`, `Relations` or `All`; empty follows `Memory:Graph:Verification:Mode`. |
| `minConfidence` | 0 to 1; empty follows `Memory:Graph:Extraction:MinConfidence`. |

The provider is resolved in this order: the memory policy of the tenant, then `Memory:Graph:Extraction:ChatClient` (or `Memory:Graph:Verification:ChatClient` for the check), then the default chat provider of the tenant. The model is chosen the same way (`Memory:Graph:Extraction:Model`, `Memory:Graph:Verification:Model`) and is sent with each call as the per-call model of the request, the same mechanism an agent run uses; a model is never combined with a provider that a different level chose. The verification pass inherits the extraction provider and model unless the host or the policy names its own.

A selection is validated when the policy is saved and the save is refused with `400` and a `code` when it is wrong: the provider must be a registered model provider module, enabled for the tenant, with a client that resolves; the model must be one the provider module lists (its live catalog or its price list; when neither can be read, any model name is accepted). See the [API reference](../api/index.md#get-apiadminmemory-policy) for the codes. At run time a selection that stops working never fails the save of a memory: a provider that cannot be resolved is logged as a warning and the host default is used, and a provider error on the selected target is retried once on the host default for that memory.

The calls are billed to the provider and model that served them, under the same usage purposes as before (`MemoryGraphExtraction`, `MemoryGraphVerification`); the model recorded is the one the provider reports, or else the one that was requested. A model without a price is recorded without a cost like any other unpriced model. Changing the section is written to the security audit trail as `MemoryGraphPolicyChanged` (the previous and the new values, no memory text). The extractor version hash covers the host settings only: the tenant overrides of the verification mode and the minimum confidence are not part of it.

The prompt catalog keys `core.memory-graph-extraction` and `core.memory-graph-verification` replace, for a tenant, the rules of what is extracted and of what the check accepts. The guard against instructions inside the memory, the entity and relation types, the examples and the answer format are always added. An override does not change the extractor version: memories already extracted are read again only by a rebuild.

| Key | Default | Meaning |
| --- | --- | --- |
| `Memory:Graph:Enabled` | `false` | Queue and run the extraction. |
| `Memory:Graph:Extraction:ChatClient` | empty | Default chat module for the extraction, used when the tenant memory policy names none; empty uses the default chat provider of the tenant. A smaller, cheaper model is enough. The provider key comes from the provider module of the tenant, never from this setting. |
| `Memory:Graph:Extraction:MinConfidence` | `0.6` | Items below it are dropped (0 to 1). |
| `Memory:Graph:Extraction:Model`, `Memory:Graph:Verification:Model` | empty | Model sent with the extraction and the check calls; empty uses the default model of the provider. Only a default: the tenant memory policy overrides it. |
| `Memory:Graph:Extraction:MaxEntities`, `MaxRelations` | `12`, `12` | Items in one model answer (1 to 12). A memory of more than 480 characters is read in parts of whole sentences (about 320 characters each, at most six) from the start; a shorter one whose answer is longer than a cap, or fills it exactly, is read again in parts. Each part has the caps and the answers are joined (the relation cap then grows with the number of parts). A memory of one sentence is cut to the caps, never refused. |
| `Memory:Graph:Extraction:ResponseFormat` | `Json` | `Json`, `JsonSchema` or `Text`. With `Json`, a provider that has no plain JSON mode (the Anthropic Messages API) is asked again as text; the strict parser and the closed vocabulary check the answer the same way. |
| `Memory:Graph:Extraction:Temperature` | unset | Sent only when set; some providers refuse it. |
| `Memory:Graph:Extraction:Vocabulary:*` | built-in | Extra entity types and relation types (id, subjects, objects, symmetric, user subject allowed); validated at start. |
| `Memory:Graph:Verification:Mode`, `ChatClient` | `Relations`, empty | `Off`, `Relations` or `All`; the checker model defaults to the extraction client. |
| `Memory:Graph:Worker:MaxConcurrency`, `MaxAttempts`, `PollSeconds`, `RetryDelayMinutes`, `LeaseMinutes` | `2`, `5`, `10`, `[1,5,30,120]`, `5` | Worker pacing. |
| `Memory:Graph:Recall:Enabled`, `Boost`, `MaxAdded` | `false`, `0.1`, `2` | Graph-assisted recall. |
| `Memory:Graph:Retention:FailedJobDays` | `7` | Days failed and dead jobs are kept (1 to 365). |

A value outside its range stops the host at start with a message that names the key. The Helm and Compose keys are in the [chart README](../../helm/l4ri-app/README.md). The routes are in the [API reference](../api/index.md#admin--memory-graph-apiadminmemorygraph).

### Search configuration

Memory search configuration has two additional, distinct policy types:

```csharp
public sealed record MemoryPolicy
{
    public required Guid Id { get; init; }
    public required string TenantId { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;
    public MemoryConfig Config { get; init; } = MemoryConfig.CreateDefault();
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public string UpdatedBy { get; init; } = "system";
}

public sealed record MemoryConfig
{
    public IReadOnlyList<MemoryTierKind> ActiveTiers { get; init; } = [MemoryTierKind.FullText];
    public MemoryRankingStrategyKind Strategy { get; init; } = MemoryRankingStrategyKind.ScoreMerge;
    public int TopKPerBackend { get; init; } = 20;
    public int FinalTopK { get; init; } = 5;
    public double? MinScore { get; init; }
    public double RecencyHalfLifeHours { get; init; }
    public double ImportanceWeight { get; init; }
    public IReadOnlyDictionary<string, double>? TierWeights { get; init; }
    public int? RrfK { get; init; }
    public bool EnableCrossEncoderRerank { get; init; }   // "Rerank with a model"; the name is kept
    public string? RerankModelId { get; init; }           // the name of a registered chat client
    public int? RerankCandidates { get; init; }
    public bool AutoInjectIntoContext { get; init; }
    public int? AutoInjectTokenBudget { get; init; }
    public bool AutoInjectUsePreviousMessage { get; init; } = true;
    public double? AutoInjectMinScore { get; init; }
}
```

| Field | Range and default |
| --- | --- |
| `ActiveTiers` | `FullText`, `Vector`, `Graph`; default `FullText`. A template must list at least one. |
| `TopKPerBackend` | 1 to 50, default 20. |
| `FinalTopK` | 1 to 20, default 5. |
| `MinScore` | 0 to 1 or `null` (no floor). |
| `RecencyHalfLifeHours`, `ImportanceWeight` | At least 0; 0 to 1. Used by `RecencyImportance`. |
| `TierWeights` | Keys `fulltext`, `vector`, `graph`, each 0 to 1; empty uses the defaults of the strategy. |
| `RrfK` | 1 to 1000, default 60. |
| `RerankModelId`, `RerankCandidates` | A registered chat client name (empty is the tenant's default chat client); 1 to 50, default 20. |
| `AutoInjectTokenBudget` | 1 to 4000 tokens, default 2000. |
| `AutoInjectUsePreviousMessage` | Default `true`. |
| `AutoInjectMinScore` | 0 to 1 or `null` (no floor). Only the automatic recall: a memory whose search score is below it is not injected. Rank fusion scores are small. |

The same validation (`MemoryConfigValidation`) runs for a template and for the tenant and agent ranking policy, so both refuse the same values with the same message. The property names `EnableCrossEncoderRerank` and `RerankModelId` keep their names in the API and in stored policies; the feature is called "Rerank with a model".

`MemoryPolicy` is a tenant-owned named template. An agent can bind one with
`AgentDefinition.MemoryPolicyId`. When that id resolves in the same tenant,
the runtime uses the template's `MemoryConfig`; otherwise it derives available
tiers from registered/enabled modules and applies the tenant/agent
`MemoryRankingPolicy`. Module enablement still gates a backend even when a
template lists its tier.

`MemoryRankingPolicy` is the older tenant/agent-scoped search policy exposed
at `/api/admin/memory/ranking-policy`. The template CRUD routes are under
`/api/admin/memory/policies`. Both template and ranking-policy stores default
to the in-memory implementations registered by `AddLariInMemoryMemoryDefaults()`,
whose changes are lost on process restart and are not shared between replicas.
For MongoDB, `AddLariMongoMemoryPolicyStores()`
(`Lari.AI.Persistence.MongoDB.Integrations`, after `AddLariMongoPersistence`)
registers `MongoMemoryPolicyTemplateStore` (collection `memory_policy_templates`)
and `MongoMemoryRankingPolicyStore` (collection `memory_ranking_policies`); they
win over the in-memory defaults in either registration order. For PostgreSQL,
`AddLariPostgresMemoryPolicyStores()` (`Lari.AI.Persistence.PostgreSql`, opt-in,
after `AddLariPostgresPersistence`) registers `PostgresMemoryPolicyTemplateStore`
(table `lari_memory_policy_templates`) and `PostgresMemoryRankingPolicyStore`
(table `lari_memory_ranking_policies`, created on first use) with the same
behavior. Tenant ids are
case-insensitive and trimmed, the same policy id can exist under two tenants, and
an agent without a ranking override receives the tenant policy (a tenant without
one receives the default, which is not written on read). There is no Redis
adapter for either store.
`RerankModelId` names the chat client that reranks (see [Rerank with a model](#rerank-with-a-model)).

The `RecencyImportance` strategy multiplies a result's score by `1 + boost` and clamps it to 0 to 1, where
`boost = importance * ImportanceWeight + recency * (1 - ImportanceWeight)`. The recency part is
`0.5 ^ (age / RecencyHalfLifeHours)`: 1 for a new memory, 0.5 after one half-life, 0.25 after two; a creation date in the future counts as
new. The importance part is `(importance - 1) / 4` (importance is on the scale 1 to 5). `ImportanceWeight` (0 to 1) is therefore the share of the boost
that comes from importance: 0 means recency only, 1 means importance only. With both `RecencyHalfLifeHours` and `ImportanceWeight` at 0 the score
is unchanged. The fusion rankers and the graph-boosted ranker are registered with the other rankers by `AddLariMemoryRanking()`.

### Rerank with a model

![Rerank and auto-injection fields of the memory policy](../screenshots/ui/146-memory-policy-retrieval.png)

*Rerank and auto-injection fields of the memory policy. See the [screenshot gallery](../frontend/screenshots.md#146-memory-policy-results-rerank-and-auto-injection).*

When `EnableCrossEncoderRerank` is on, a chat model reorders the best candidates of a search before the final cut. The field names `enableCrossEncoderRerank` and `rerankModelId` keep the names they had when the feature was described as a cross-encoder; the model is a chat model asked to rank the candidates.

- **Model.** `RerankModelId` is the name of a registered chat client, resolved for the tenant (its provider module must be enabled for the tenant, and the client uses its configured model). An empty value is the default chat client of the tenant. A name that does not resolve for the tenant is never replaced by another client: the search keeps its order and a warning is logged once per tenant and name. A host with no chat client provider uses a lexical heuristic reranker, which makes no model call. A policy that names a client that is not registered is refused when it is saved.
- **Window.** `RerankCandidates` (1 to 50, default 20) is how many of the best-ranked candidates the model sees; the window is never smaller than `FinalTopK`.
- **Order only.** The model decides the order. Every memory keeps its retrieval score, its metadata and its referenced chunks, and the memories beyond the window follow in their ranked order.
- **Fail-safe.** If the model errors, is unavailable or is blocked by a budget, the search keeps the original order and still returns results.
- **Cost.** One model call per search with at least two candidates, billed to the tenant under the usage purpose `Reranking` and gated by the budgets; a used-up budget blocks the call and the search keeps its order.
- **Metric.** `lari_memory_rerank_total` counts searches by `outcome`: `applied`, `failed`, `unavailable` (no usable client), `blocked` (budget) and `skipped` (fewer than two candidates). On the last four the order is unchanged. A search with the rerank off records nothing.

### Automatic recall

When `AutoInjectIntoContext` is on, the runtime searches memory at the start of a run and adds the recalled records to the model input as one block marked
`<DURABLE_MEMORY_CONTEXT>`, sent with the user role because the records are untrusted data. It is **off by default**.

- **Budget.** `AutoInjectTokenBudget` limits the size of the block in tokens: default 2,000, at most 4,000. The estimate is characters divided by four, rounded up (an estimate, not a tokenizer count). Records are added in rank order while they fit: a record that does not fit is shortened (its text ends with a note that says to call `search_memory`) when at least 200 characters of it stay, otherwise it is skipped and the smaller records after it are still tried, and the block says how many recalled memories it left out. The block always ends with its closing `</MEMORIES>` and `</DURABLE_MEMORY_CONTEXT>` tags. The memory id, the session id, the category and the content of each record are written as JSON strings with the angle brackets escaped, so none of them (the model chooses the category) can close the block early. When not even one record fits, no block is added. If the context budget is still too small, the block is removed whole, never cut.
- **Query.** The search uses the user message; a message over 4,000 characters is searched by its beginning and its end. A short follow-up (the current message is under 60 characters) is searched with the previous user message of the session followed by the current one on a second line, so "and the second one?" still finds the memory the conversation is about. The combined query is also capped at 4,000 characters: the current message is kept whole and the oldest part of the previous one is dropped. `AutoInjectUsePreviousMessage` (default `true`) turns this off.
- **Failure.** A search that fails is skipped with a warning that names the tenant but not the text; a run never fails because recall did.
- **Model-facing text.** Memory text reaches the model as JSON that keeps accented letters as they are, so Portuguese text stays readable. The angle brackets stay escaped (`<`, `>`), so a memory that contains a closing tag cannot forge the end of the block.
- **Metrics.** `lari_memory_autoinject_total` counts recalls by `outcome` (`injected`, `empty`, `skipped`, `no_terms` for a turn of function words only, `error`) and `lari_memory_autoinject_tokens` records the estimated size of the injected block.

### Searching before answering "I don't know"

With automatic recall off, a memory reaches the model only when it calls `search_memory`. A model with a knowledge base can search only the knowledge base and answer that it does not know a fact that is in memory, so the runtime adds one sentence to the system prompt: search memory with `search_memory` before answering that you do not know something, even when another search found nothing.

- The sentence is added when `search_memory` is offered to the model in the run (the user is allowed to use it) and the agent declares it in its tools or a pre-activated skill grants it. It is part of no stored agent definition.
- A `search_memory` that a skill adds during a conversation does not change the system prompt, which would lose the provider's cached prefix. The instructions of the built-in `core.user-memory` skill say the same.
- CLI agents (Claude Code, Codex, OpenCode) get it under the same rule, appended to the system prompt of the attempt when the bridge offers them `search_memory`.

`IMemoryService` has `SaveAsync`, `SearchAsync`, `DeleteAsync`, `ListByUserAsync` and `DeleteAllForUserAsync`. The last two enumerate a
user's memories from the audit store (they throw without one): `ListByUserAsync` returns the live write entries (memory id and an excerpt, not the
content), `DeleteAllForUserAsync` deletes each of them through `DeleteAsync` and returns the count. It finds the memories with the keyset query of the live
write entries (`QueryLiveWritesAsync`), page after page, and repeats until a pass finds none it has not attempted: searches and deletes in the audit trail, or more memories than one window, never hide a memory from the erasure. After every memory of the user was deleted (also when
there were none) it redacts the user's search excerpts, as described below. Every memory is attempted in every tier even when one fails; if any
memory did not erase completely, nothing is redacted, the failed memories stay live and a `MemoryEraseIncompleteException` names the failed tiers, so the erasure is retried as a whole.

Deletion ignores tier enablement: `DeleteAsync` asks every registered backend, also one whose module is disabled for the tenant. It works in this
order: the queued vector writes of the memory, then every tier (full text, vector, graph), then the memory graph (see [Memory graph](#memory-graph)); the vector tier removes the point from the
current generation, from the target generation of a re-embedding that is not finished (also a failed one) and from every generation still waiting to be dropped (see
[Re-embedding and backfill](#embeddings-and-the-vector-tier)). It deletes through the vector store itself, without an embedding service, so an embedding module that was disabled later never blocks an erasure. A failing tier does not stop the others. Only when every tier confirmed
does `IMemoryAuditStore.MarkDeletedAsync` mark the audit entry deleted. When any tier did not confirm, the audit entry stays live, so the memory is still listed, and a
`MemoryEraseIncompleteException` (an `InvalidOperationException`) names the failed tiers: `fulltext`, `vector`, `graph`, `vector-jobs` and `memory-graph`; it never carries memory text. A retry is idempotent
(a tier that no longer holds the memory confirms), and the retention sweep tries again on its next pass.
`IMemoryAuditStore.MarkDeletedAsync` sets `DeletedAt` and replaces the `Detail` excerpt of the write entry with `[deleted]`. Search entries keep up to
200 characters of the query, which is personal data, so it follows the user's erasure and the tenant's retention window:
`IMemoryAuditStore.RedactSearchDetailsAsync(tenantId, userId, olderThan, redactedAt)` replaces the `Detail` of the tenant's search entries (of one user
and older than a cutoff, when given) that are not yet redacted with `[redacted]` and sets `DeletedAt`, returns how many entries changed (a second call
returns 0), and keeps the rest of the entry (who, when, session, resolved strategy, per-backend, fused and final scores, returned count) for traceability. The in-memory, MongoDB
and Redis audit stores implement it, and it never touches another tenant, even for the same user id. `ListByUserAsync` is unaffected (it shows live write
entries only). The retention sweep calls it for each tenant that has a tenant-wide `RetentionPeriod`, with the cutoff `now - RetentionPeriod`;
agent-scoped periods do not apply because search entries carry no agent, and a tenant without a tenant-wide retention never ages out search excerpts.
The retention sweep logs a failing delete and continues with the next entry.

The retention sweep reads expiry from the backend when it can (`IExpirableMemoryBackend`, implemented by the PostgreSQL full-text backend) and from the
audit trail otherwise. For each tenant with at least one retention value it lists the write entries older than the shortest retention and deletes
those older than the retention that governs them (see "Memory governance"). It then asks each such backend for memories created before each
distinct retention of the tenant, 500 at a time; because the backend cannot name the writer, each reference is attributed through
`IMemoryAuditStore.GetWriteEntryAsync(tenantId, memoryId)` (an entry that is missing falls under the tenant policy) and deleted through `DeleteAsync` only
when its governing retention is that short or shorter, so memories written before a restart expire even when the audit store is the in-memory one and starts
empty. The lookup is made for every backend reference, because an agent policy without a retention period is not listed. A page in
which nothing could be removed ends the pass for that backend; the next sweep retries it. The retention **policy** is a separate store:
on a PostgreSQL host without a durable `IMemoryPolicyStore` it comes from the in-memory policy store and is lost on restart unless the host applies it
again at startup or registers a durable store.

### Embeddings and the vector tier

![The refusal that asks for a re-embedding when the embedding of the tenant changes](../screenshots/ui/147-memory-policy-embedding.png)

*The refusal that asks for a re-embedding when the embedding of the tenant changes. See the [screenshot gallery](../frontend/screenshots.md#147-memory-policy-embedding-change-needs-a-re-embedding).*

The vector tier embeds each memory with an embedding model. Which model is a choice of the tenant, recorded with the vectors so that two models are never mixed.

**Policy and host defaults.** The tenant memory policy (`/api/admin/memory-policy`, tenant-wide row only; an agent-scoped policy never carries it) has an `embedding` section `{ module, model, dimensions }`. An empty field follows the host default: `Rag:DefaultEmbeddingModule` for the module, the module's own model for the model, and `Memory:EmbeddingDimensions` for the length of the vectors (1 to 8192; it falls back to `Rag:EmbeddingDimensions`, default 1536). The `module` is a model provider module that offers embeddings and is enabled for the tenant.

**Recorded profile and generations.** The first vector write of a tenant records its embedding profile (module, model, dimensions) as generation 0. From then on the recorded profile wins over the policy and the host default: a policy value that differs waits for a re-embedding. The vectors of a tenant live in the collection `lari_memory_t_<hash>` for generation 0 and `lari_memory_t_<hash>_g<N>` for generation N, so the vectors of two models never share a collection; each point names its owner and every read and delete is restricted to that owner. The collections that earlier versions kept per user (`lari_memory_<hash>`) are no longer written; they are still searched (a second embedding of the query for a user who has one) and erased, and a re-embedding moves their memories into the tenant collection. The state is durable (MongoDB, PostgreSQL or in memory, with the memory governance stores), and each instance caches the resolved profile of a tenant for 30 seconds. A host upgraded from a version that kept no embedding state has vectors in generation 0 and no recorded profile; when the embedding policy is read or changed, a tenant with no recorded profile whose live memories reached the vector tier gets the profile in force (the saved policy, else the host default) recorded at once as generation 0, so a policy changed before the first write after the upgrade is refused until a re-embedding instead of reading the old collection with another model.

**Guard.** A save of the embedding section that would change a tenant's recorded embedding is refused with `409`, so existing vectors are never mixed with vectors of another model or length:

| Code | Meaning |
| --- | --- |
| `memory_embedding_change_requires_reindex` | The tenant holds vectors made with another embedding. Start a re-embedding first. The body names the current and the requested profile. |
| `memory_embedding_reindex_in_progress` | A re-embedding or backfill is running. Wait for it or cancel it. |

A tenant that has written no vector yet may change the embedding freely. A save that sets the same choice as the stored one always passes. A selection is validated before anything is stored (`400` with a `code`): `invalid_embedding` (a name longer than 200 characters), `invalid_dimensions`, `unknown_embedding_module` (not a model provider module with embeddings on this host), `embedding_module_not_enabled` (not enabled for the tenant) and `embedding_tenant_only` (a section sent with an `agentId`). The routes are in the [API reference](../api/index.md#admin--memory-embedding-apiadminmemoryembedding).

**Re-embedding and backfill.** An administrator with `lari.knowledge.manage` starts a run; it executes in the background, one run per tenant at a time:

1. *Enumeration.* The live memories of the tenant are read page by page (`Memory:EmbeddingReindex:PageSize`) and one idempotent vector job is queued per memory. A re-embedding queues into a target generation; the tenant keeps searching with the old vectors meanwhile. A backfill queues, into the active generation, the memories whose write did not reach the vector tier (for example because the provider was down).
2. *Catch-up.* A re-embedding repeats the enumeration once, after a delay longer than the profile cache, for memories saved while the run started, so none is missed.
3. *Drain.* The vector job worker embeds the jobs. A re-embedding completes when no job of the target generation is pending, running or failed.
4. *Atomic switch.* One conditional write makes the target profile the active one; searches use the target generation from then on.
5. *Cleanup.* The same write that switches records the old generation in the durable embedding state as a generation to drop, due after a grace period (`Memory:EmbeddingReindex:OldGenerationGrace`). The re-embedding service drops its collections (the tenant collection and the former ones of users with a live memory) on a pass after that, and a failed drop stays in the state and is retried every `Memory:EmbeddingReindex:PurgeRetryInterval`, so neither a restart nor a refused drop leaves the old collections behind. Erasing a memory removes its point from such a generation too, also for a user who has no live memory left.

A run whose jobs ended dead stops as `Failed` with the error code `jobs_dead`; the active profile is unchanged and searches keep working. Requeueing the dead jobs resumes the run. A run can be cancelled at any time, a `Failed` one included: its jobs are removed and its target generation is recorded as a generation to drop, which the service does after the grace period and repeats until it succeeds (a worker that was still embedding when the run was cancelled may recreate the collection), and the tenant keeps the embedding it has. Starting a new re-embedding over a `Failed` one abandons it in the same way. When the host default changes under a recorded profile, the status shows `hostDefaultChanged` with a warning and the recorded embedding stays in use until a re-embedding adopts the changed default.

**The vector queue (outbox).** A save whose vector write fails (provider error, used-up budget, unavailable vector store) is not lost: the memory is saved in full text, a job is queued and the vector job worker retries it with a doubling delay up to a limit. A configuration error that a retry cannot fix, a dimension mismatch between the model and the collection or a module that is not enabled, makes the job dead at once. While a re-embedding runs, each save also queues the write into the target generation. A vector write that succeeds later (the retry, a backfill or a re-embedding) adds the vector tier to the memory's audit entry, which is what the memory map and its tier filter show (`IMemoryAuditStore.MarkTierWrittenAsync`; a custom audit store that does not implement it keeps the tiers of the first save). Dead jobs are kept for 7 days and done jobs for 1 day (the progress counts of a run); jobs never store the memory content, they re-read the memory when they run. Erasing a memory or all memories of a user removes their queued jobs and their points in every generation. Embedding calls of the worker and of a run are attributed to the tenant, user, session, run and agent of the memory (module `memory`), and a used-up budget defers the write instead of dropping it.

| Key | Default | Meaning |
| --- | --- | --- |
| `Memory:VectorJobs:Enabled` | `true` | Run the vector job worker. When false, queued writes wait (a save still succeeds). |
| `Memory:VectorJobs:PollInterval` | `00:00:05` | Sleep when no job is due. |
| `Memory:VectorJobs:BatchSize`, `MaxConcurrency` | `16`, `4` | Jobs claimed per pass (1 to 500) and jobs embedded at the same time (1 to 64). |
| `Memory:VectorJobs:LeaseDuration` | `00:05:00` | How long a claimed job is owned before another instance may claim it. |
| `Memory:VectorJobs:MaxAttempts`, `BudgetMaxAttempts` | `8`, `100` | Attempts before a job is dead (1 to 50); the same for a job that keeps meeting a used-up budget (1 to 1000). |
| `Memory:VectorJobs:RetryBaseDelay`, `RetryMaxDelay` | `00:00:30`, `01:00:00` | First retry delay, doubled for every further attempt, and its cap. |
| `Memory:VectorJobs:DeadRetention`, `DoneRetention` | `7.00:00:00`, `1.00:00:00` | How long dead jobs (at least 1 hour) and done jobs (at least 1 minute) are kept. |
| `Memory:VectorJobs:PurgeInterval` | `00:10:00` | How often finished jobs past their retention are purged. |
| `Memory:EmbeddingReindex:Enabled` | `true` | Run the re-embedding and backfill service. When false, a started run waits. |
| `Memory:EmbeddingReindex:PollInterval` | `00:00:05` | Sleep when no run is due. |
| `Memory:EmbeddingReindex:PageSize` | `100` | Memories read and queued per page (1 to 300). |
| `Memory:EmbeddingReindex:MaxEnqueuePerSecond` | `200` | Most jobs queued per second (0 is unbounded, at most 100000). |
| `Memory:EmbeddingReindex:LeaseDuration` | `00:02:00` | How long one instance owns a run while it enumerates. |
| `Memory:EmbeddingReindex:DrainCheckInterval` | `00:00:10` | Pause between two looks at the progress of the jobs. |
| `Memory:EmbeddingReindex:CatchUpDelay`, `CatchUpMargin` | `00:00:45`, `00:02:00` | Delay before the catch-up pass (longer than the 30 second profile cache) and how far before the start it looks. |
| `Memory:EmbeddingReindex:OldGenerationGrace` | `00:00:45` | How long the old generation (after the switch) or the target of a cancelled run is kept before its collections are dropped. |
| `Memory:EmbeddingReindex:PurgeRetryInterval` | `00:05:00` | How long a generation whose drop failed waits before the next attempt. |

A value outside its range stops the host at start with a message that names the key. The jobs and the embedding state are durable in the memory governance stores (MongoDB or PostgreSQL; in memory otherwise).

### Full-text language

`Memory:FullText:Language` (`simple`, `english` or `portuguese`; default `simple`) sets how the full-text tier analyses text. It is a host setting: a per-policy language is not available. A wrong value stops the host at start with a message that names the accepted values.

| Backend | `simple` | `english`, `portuguese` |
| --- | --- | --- |
| In-memory | Words as written. | Lower-cased, accents removed, common stop words dropped and plurals folded, so `acao` and `ação` are one term. A light folding, not a stemmer. |
| PostgreSQL | The built-in `simple` text search configuration: no stemming, no stop words, no accent folding. | The text search configurations `lari_en` and `lari_pt`: copies of the built-in `english` and `portuguese` configurations whose word mappings run through `unaccent` first. The `unaccent` extension is required; if the database refuses `CREATE EXTENSION unaccent` saving and searching fail with a message that says what to run (`CREATE EXTENSION unaccent;` as a database administrator) or to set the language to `simple`. Deleting, reading by id and the retention listing never wait for that setup, so a refused extension cannot block the erasure of a memory. |
| MongoDB | `default_language: none` (no stemming or stop words). | `default_language` `english` or `portuguese`; MongoDB text search already ignores case and diacritics. |

When the setting changes, the index is rebuilt once at start (PostgreSQL drops and recreates the GIN index, which locks the table against writes meanwhile; MongoDB drops and recreates the text index, because it cannot change its language in place; a second replica that starts at the same moment meets the index of the first one, waits a moment and looks again instead of failing). `simple` on MongoDB means `none`, so an install that created the index before this setting existed is rebuilt once on upgrade. Memories are not rewritten. Known limitation on PostgreSQL: the accents are removed before the stop word list is applied, so a stop word that carries an accent in the language's own list is not recognised as one; it is searched as a normal word.

### Erasing a data subject

`IDataSubjectEraser` (`Lari.AI.Core`, registered with agent execution) erases, for one user of one tenant, every memory, every conversation (with its messages, runs, saved long messages and CLI sessions), the user's own sign-ins to per-user MCP servers (revoked at the authorization server, best effort) and the knowledge base documents named in the request; `IncludeUploadedDocuments` also erases those the user last uploaded or updated, which are otherwise only listed in the result. A store that fails is named in `Failures` without its message and does not stop the others, and repeating the request retries it. `NotReached` says what is not covered, such as runs outside a conversation, the usage ledger and the security audit. The port neither authorizes the caller nor writes an audit entry: the host does both, and there is no HTTP route for it.

### Durable audit and erasure

The audit store is the index that listing, export and erasure of a user's memories work from. A host with a durable memory component and an in-process audit store would lose that index on restart and could no longer list or erase the memories the durable components hold. Every adapter that keeps memory data outside the process (the MongoDB and PostgreSQL full-text backends, a vector store such as Qdrant and the factory that builds one, the Neo4j graph) implements `IDurableMemoryComponent`. At start the host refuses that combination:

> The memory audit store is the in-memory one, but this host has durable memory components: ... Select a durable store for the audit (`Lari:Persistence:Provider=mongodb` or `postgresql`, or register a durable `IMemoryAuditStore`), or, only on a development or test host, set `Memory:Audit:RequireDurable=false` to start with a warning instead.

The three ways out are therefore a durable persistence provider, a custom durable `IMemoryAuditStore`, or `Memory:Audit:RequireDurable=false`. The setting defaults to `true`; use `false` only on a development or test host, because after a restart the memories held by the durable components can no longer be listed or erased. The Compose no-persistence overlay and the Helm chart with the `memory` persistence provider set it to `false`, because the bundled Qdrant and Neo4j are durable while the audit store is not.

Erasure follows the order described under [Memory recall](#memory-recall) and in the deletion notes above: every tier first, the audit mark only when all confirmed.

## Identity, authentication, and authorization

### Roles and permissions

```csharp
public static class LariRoles
{
    public const string Administrator = "Administrator";
    public const string Developer = "Developer";
    public const string Operator = "Operator";
    public const string Viewer = "Viewer";
}
// A role is only the name of a built-in access profile the user holds; custom profiles emit no role.

public static class LariPermissions
{
    public const string RunsExecute = "lari.runs.execute";
    public const string ToolsExecute = "lari.tools.execute";
    public const string RunsReadAll = "lari.runs.read_all";   // tenant-level: GET /api/admin/runs
    public const string ToolsPrivileged = "lari.tools.privileged";
    public const string ProfilesManage = "lari.profiles.manage";
    public const string AgentsManage = "lari.agents.manage";
    public const string SystemConfigure = "lari.system.configure";
    public const string TenantsManage = "lari.tenants.manage";
    public const string PlatformView = "lari.platform.view"; // host-level: the host section of GET /api/admin/system/status
    // plus, per area: RunsManageAll, MemoriesManageAll, MemoriesReadAll, ToolsFilesWrite, ToolsFilesManage, KnowledgeManage, IntegrationsManage,
    // AuditRead, BillingManage, UsageRead, SecretsManage, StatusView (20 ids in all; LariPermissionCatalog lists them)
}
```

### Access profiles and effective access

Access is granted by access profiles; see [Administration](../administration/index.md#access-profiles) for the model and the [API](../api/index.md#admin--access-profiles-apiadminaccess-profiles) for the routes.

```csharp
public sealed record AccessProfile(string TenantId, string Id, string Name, string Description, IReadOnlyList<string> Permissions,
    bool BuiltIn, long Version, ...);   // Built-in: BuiltInAccessProfiles.All, code, version 0, TenantId empty. Custom: "apf_" + 26 characters.

public interface IAccessProfileStore        // custom profiles of a tenant: List, Get, Create, Replace (expected Version), Delete, Count
public interface IEffectiveAccessResolver   // ResolveAsync(tenantId, userId) -> EffectiveAccess? (roles, profile ids, permissions); null when no access
public interface IAccessInvalidator         // InvalidateTenantAsync(tenantId, reason): the hook every write calls; a no-op without a cache, the epoch bump with the Redis cache (InvalidateAfterWriteAsync is the post-write bump)
public interface IPermissionCatalog         // the catalogue the console builds profiles from (core ids plus IPermissionCatalogContributor)
```

`TenantMembership.ProfileIds` is the source of truth for what a user holds in a tenant; `TenantMembership.Permissions` keeps only the two host-level ids. `StoreEffectiveAccessResolver` resolves the access from the stores on every request: the union of the permissions of the profiles plus the host-level grants, and the roles are the names of the built-in profiles held. An id that does not resolve contributes nothing (counter `lari.access.unknown_profile`). `AddLariAccessProfiles` registers the service, the resolver, the catalogue and the no-op invalidator. Controllers authorize with one policy per permission (named after its id) and inline checks use `LariAuthorization.Has(user, permission)`.

### Access profile

```csharp
public sealed record UserAccessProfile(
    string UserId, string TenantId, string Email, string DisplayName,
    IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions,
    bool IsActive, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public string UserName { get; init; } = string.Empty;
    public IReadOnlyList<string> ProfileIds { get; init; } = [];
    public IReadOnlyList<AccessProfileReference> Profiles { get; init; } = [];   // { Id, Name, BuiltIn }
    public IReadOnlyList<string> AuthenticationProviders { get; init; } = [];
    public bool IsServiceAccount { get; init; }   // listed by the host operator; never stored
    public string? Locale { get; init; }
    public string? Currency { get; init; }
    public string? TimeZone { get; init; }
}
```

`Locale`, `Currency`, and `TimeZone` are effective tenant presentation
settings filled into the profile returned to a signed-in client; they are not
stored on the account profile itself. `Roles`, `Permissions`, `ProfileIds` and `Profiles` are the effective values in the tenant, derived from the access profiles the user holds (read-only: the account persists them empty). Access is tenant-scoped
through `TenantMembership`, so one global user can have different access in
different tenants.

### Other identity types

- `UserAccessAccount` — profile, password hash/salt/iterations, external logins, and encrypted MFA state/recovery-code hashes
- `TenantMembership` — tenant-specific access profile ids, the host-level permissions, active state, and timestamps for a global user
- `ExternalLogin` — provider, subject, linked date
- `AuthenticationSession` — token hash, user, tenant, expiry
- `RegisterUserCommand` — tenant, email, display name, password, roles, permissions
- `ExternalAuthenticationCommand` — provider OAuth result for account linking
- `AuthenticationResult` — access token, expiry, profile
- `LariSystemSettings` — tenant registration/provider configuration, defaults, context settings, and presentation locale/currency/time zone (see [Tenant settings](#tenant-settings))
- `GlobalSystemSettings` — host-wide tenant mode and first-tenant id (see [Tenant settings](#tenant-settings))
- `Tenant`, `TenantStatus` (`Active`, `Suspended`, `Deleted`), `TenantMode` (`SingleTenant`, `MultiTenant`) — the tenant catalog
- `LoginOutcome(Session, MfaChallengeCode)` — a login returns either a session or an MFA challenge code; `LoginAttemptState` — the lockout counter kept by `ILoginAttemptStore`
- `MfaEnrollmentResult`, `MfaEnrollmentConfirmation` — TOTP enrollment payloads (secret and `otpauth://` URI; recovery codes)
- `SecurityAuditEntry`, `SecurityAuditAction` — the security audit trail
- `LariModuleAccessPolicy.HasPermission(user, permission)` — true for an administrator or a user with the permission claim; modules use it for their own permission checks. `LariModuleAccessPolicy.HasExplicitPermission(user, permission)` is true only for the permission claim (no administrator shortcut): use it for a permission the module declares grant-restricted through `PermissionContribution.RestrictedGrant`
- `ExternalSignInCode` — temporary OAuth handoff code
- `ToolAuthorizationDecision` — allowed/denied with reason

Full auth/session/lockout behavior (login attempt lockout, MFA, external
providers) is documented in [Security](../security/index.md) and
[Authentication & Administration](../administration/index.md).

### Tenant settings

Two records hold settings above the account level:

```csharp
public sealed record LariSystemSettings(
    string TenantId,
    bool SelfRegistrationEnabled, bool PasswordRegistrationEnabled,
    bool GoogleAuthenticationEnabled, bool GitHubAuthenticationEnabled,
    Guid? DefaultAgentId, DateTimeOffset UpdatedAt, string UpdatedBy)
{
    public DefaultAgentContextSettings DefaultAgentContext { get; init; } = new();
    public TenantPresentationSettings Presentation { get; init; } = new();
    public IReadOnlyList<string> DefaultProfileIds { get; init; } = ["viewer"];
}

public sealed record GlobalSystemSettings(
    TenantMode TenantMode, string FirstTenantId, long Version,
    DateTimeOffset UpdatedAt, string UpdatedBy);
```

`LariSystemSettings.CreateDefault(tenantId)` enables self and password registration, disables Google and GitHub sign-in, and
sets `DefaultProfileIds = ["viewer"]` and no default agent. It is stored per tenant in
`ISystemSettingsStore`. `GlobalSystemSettings` is host-wide, stored in `IGlobalSystemSettingsStore`: `CreateDefault` gives
`SingleTenant` and first tenant `default` with `Version = 0`, which means the first tenant has not been persisted yet (the
bootstrap flow initializes it exactly once; later writes pass the expected `Version`).

`DefaultAgentContextSettings` (all `true` by default: `Enabled`, `IncludeRoutingCatalog`, `IncludeRagCollections`,
`IncludeWorkspaceInventory`, `IncludeRetrievalGuidance`) switches the blocks of dynamic context the built-in DefaultAgent
assembles ([DefaultAgent orchestration](../runtime/default-agent-orchestration.md#routing-and-prompt-context)).

`TenantPresentationSettings` carries the formatting preferences clients apply:

| Property | Format | Default |
| --- | --- | --- |
| `Locale` | BCP-47 tag (`^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$`), normalized (`pt-br` becomes `pt-BR`) and checked against the platform's predefined cultures | `en-US` (`DefaultLocale`) |
| `Currency` | ISO 4217 code from a built-in list, stored upper-case; blank means none | `null` |
| `TimeZone` | IANA id (letters, digits, `/`, `_`, `-`, `+`; no `..`) known to `TimeZoneInfo` | `UTC` (`DefaultTimeZone`) |

`TenantPresentationSettings.TryCreate(locale, currency, timeZone, out settings, out error)` validates and normalizes (a `null`
locale or a blank time zone takes the default); `Create` throws `ArgumentException` with the same message. The values are copied
onto `UserAccessProfile` for signed-in clients and edited through `/api/admin/presentation-settings` ([Administration](../administration/index.md#tenant-locale-currency-and-time-zone)).

## Error handling

```csharp
public sealed class LariException : Exception
{
    public LariErrorCategory Category { get; }
    // Two constructors: message, and message + inner exception
}
```

`LariErrorCategory` is defined alongside the [run
model](agents-and-runs.md#enums). `IsRetryable` is true only for `RateLimited` and `ModelUnavailable`; `ProviderQuotaExceeded` (provider spend cap or billing problem) is deliberately not retryable. A provider adapter may attach sanitized, bounded diagnostics (HTTP status, request id, error type and code) in `Exception.Data`, never in `Message` ([Security and diagnostics](../runtime/security-and-diagnostics.md#diagnostics-and-observability)).

## See also

- [Ports & Store Interfaces](ports-and-interfaces.md) — `IBudgetService`, `IMemoryService`, `ILariAuthenticationService`, `ILariAuthorizationService`, and every `I*Store` these types flow through
- [Storage](../storage/index.md) — object storage is a separate capability from the persistence stores referenced here (`IBudgetStore`, `IMemoryPolicyStore`, etc. live in `Lari.AI.Core`/persistence adapters, not `Lari.AI.Storage`)
- [Security](../security/index.md) — SSRF guard, zip bomb guard, login lockout, header masking
